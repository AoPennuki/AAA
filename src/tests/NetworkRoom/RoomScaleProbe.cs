using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class RoomScaleProbe
{
    private const int Actors = 12, Observers = 4, Frames = 720, FrameMs = 50;
    private const long StallAtMs = 5000, BeforeRecoveryMs = 17000;
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private sealed record Source(MirrorActorProfile Profile, MirrorBoneSample[] Bones, long Revision);
    private sealed record Observation(int Actor, long SampleAt, double Delay);

    internal static async Task RunAsync(Uri relay, CancellationToken token)
    {
        if (!relay.IsLoopback) throw new ArgumentException("The room load probe uses an isolated loopback relay.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var host = await MirrorPublisher.ConnectRoomAsync(relay, token);
        var hostMember = host.RoomAccess!.Member;
        var invite = await hostMember.OpenNetworkRoomAsync(token);
        var publishers = new List<MirrorPublisher> { host };
        var subscriptions = new List<MirrorSubscriber>();
        var readers = new List<Task>();
        var watch = new Stopwatch();
        var replicas = Enumerable.Range(0, Observers).Select(_ => new MirrorReplica()).ToArray();
        var observed = Enumerable.Range(0, Observers).Select(_ => new List<Observation>()).ToArray();
        var receivedCues = new ConcurrentDictionary<(int Observer, long Revision), int>();
        var finalTime = new long[Actors];
        int acknowledged = 0;

        async Task<MirrorRoomMember> Member(string name)
        {
            var member = new MirrorRoomMember(relay, invite.RoomCode, name);
            if (!await member.EnterNetworkRoomAsync(invite, token)) throw new InvalidOperationException("Could not enter load room.");
            return member;
        }

        try
        {
            for (int i = 1; i < 4; i++) publishers.Add(await MirrorPublisher.ConnectMemberAsync(await Member($"Source {i}"), token));
            var sources = new Source[Actors];
            for (int i = 0; i < Actors; i++)
            {
                var bones = i % 3 == 0 ? [] : Enumerable.Range(0, BonePacketFormat.MaxBones)
                    .Select(id => new MirrorBoneSample((ushort)id, new(id / 37f, -.5f, .125f),
                        Quaternion.CreateFromAxisAngle(Vector3.UnitY, id / 512f), Vector3.One)).ToArray();
                var profile = new MirrorActorProfile(Guid.NewGuid(), "room-scale.lvb", "room-scale-rig",
                    bones.Select(b => new MirrorBoneId($"j_{b.BoneIndex}", 0, MirrorBoneSlot.Character)).ToArray(), Empty);
                var receipt = await publishers[i / 3].PublishActorProfileAsync(profile, token);
                Check(receipt.Accepted, "register an independently owned actor", print: false);
                sources[i] = new(profile, bones, receipt.Revision);
            }
            Guid[] roles = sources.Select(source => source.Profile.RoleId).ToArray();
            string[] roleKeys = roles.Select(role => role.ToString("N")).ToArray();
            var index = roles.Select((role, i) => (role, i)).ToDictionary(pair => pair.role, pair => pair.i);
            for (int i = 0; i < Observers; i++)
            {
                var member = await Member($"Observer {i}");
                await member.ReadRosterAsync(token);
                var subscription = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replicas[i], roles, token);
                subscriptions.Add(subscription);
                readers.Add(Collect(subscription, i));
            }
            var slow = await Member("Slow receiver");
            await slow.ReadRosterAsync(token);
            var slowReplica = new MirrorReplica();
            var endpoint = RelayConnection.Endpoint(relay, publish: false);
            OpenSession Observer(Guid reader) => new(TransportSocket.Version, slow.RoomCode, ActorRoles: roleKeys,
                MemberId: slow.Id, MemberToken: slow.Credential, ActorTracks: true, LargeTimelineTracks: true,
                CueReaderId: reader, ExtendedDutyActors: true);
            using var restrictedHttp = new HttpMessageInvoker(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (context, cancellation) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    {
                        ReceiveBufferSize = 4096,
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(context.DnsEndPoint, cancellation);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            });
            using var blackhole = new ClientWebSocket();
            await blackhole.ConnectAsync(endpoint, restrictedHttp, token);
            await TransportSocket.SendAsync(blackhole, Observer(slowReplica.CueReaderId), token);
            var opened = await TransportSocket.ReceiveAsync<SessionOpened>(blackhole, token);
            Check(opened is { Type: "opened", AppliedCueAcks: true }, "fifth subscriber uses cue receipts and a restricted TCP receive buffer");
            while (await TransportSocket.ReceiveAsync<Delivery>(blackhole, token) is { } item && item.Type != "snapshot_end") { }
            Check(!await TryNewReader(), "room capacity is occupied before inducing backpressure");

            watch.Start();
            var senders = publishers.Select((publisher, i) => Publish(publisher, i)).ToArray();
            var slowReading = DrainUntilStall();
            await Task.Delay(TimeSpan.FromMilliseconds(StallAtMs + 100), token);
            await slowReading;
            var cue = new MirrorActorCue(roles[0], sources[0].Revision, "slow-window", MirrorActorCueKind.AnimationStart, Empty);
            var cueReceipt = await host.PublishEventAsync(MirrorActorPlayback.CueKey, MirrorActorPackets.Cue(cue), 30_000, token);
            Check(cueReceipt.Accepted, "action cue commits while one TCP subscriber is not reading");
            long freedAt = 0;
            while (watch.ElapsedMilliseconds < BeforeRecoveryMs)
            {
                await Task.Delay(350, token);
                if (!await TryNewReader()) continue;
                freedAt = watch.ElapsedMilliseconds;
                break;
            }
            Check(freedAt != 0, "relay releases the stalled subscriber slot without a client-side close");
            await using (var resumed = await ResumeAfterCapacityProbe())
            {
                using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
                recovery.CancelAfter(TimeSpan.FromSeconds(8));
                bool gotCue = false;
                while (await resumed.ReadNextAsync(recovery.Token) is { } update)
                {
                    if (update.Events.SingleOrDefault(e => e.Revision == cueReceipt.Revision) is { RequiresApplicationAck: true } replay)
                    {
                        gotCue = true;
                        await resumed.AcknowledgeCueAsync(replay.Revision, true, recovery.Token);
                    }
                    if (gotCue && update.View.Actors.Values.Count(a => a.State != null) == Actors &&
                        update.View.Actors.Values.All(a => a.State!.Data.GetProperty("sampleTimeMs").GetInt64() >= StallAtMs))
                        break;
                }
                Check(gotCue && slowReplica.Current.Actors.Values.Count(a => a.State != null) == Actors,
                    "resuming the same reader recovers all actor states and the unacknowledged action cue");
            }
            await Task.WhenAll(senders);
            long elapsed = watch.ElapsedMilliseconds;
            using var catchup = CancellationTokenSource.CreateLinkedTokenSource(token);
            catchup.CancelAfter(TimeSpan.FromSeconds(10));
            while (!replicas.All(replica => roles.Select((role, i) => (role, i)).All(item =>
                replica.Current.Actors.GetValueOrDefault(item.role)?.State?.Data.GetProperty("sampleTimeMs").GetInt64() == finalTime[item.i])))
                await Task.Delay(20, catchup.Token);
            Check(acknowledged == Actors * Frames, "all expected states were acknowledged by the four independent publishers");
            Check(receivedCues.Count == Observers && receivedCues.Values.All(count => count == 1),
                "every healthy observer receives the action cue exactly once");
            foreach (var replica in replicas)
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                var expected = BuildFrame(source, i, Frames - 1, finalTime[i]);
                var actual = MirrorActorPackets.ReadFrame(replica.Current.Actors[roles[i]].State!.Data, source.Profile);
                Check(actual.Root == expected.Root && actual.Bones.SequenceEqual(expected.Bones),
                    "final actor position and full bone precision", print: false);
            }
            Check(true, "all observers reconstruct exact final roots and complete bone poses");
            stop.Cancel();
            await Task.WhenAll(readers);
            Check(observed.All(rows => rows.Count >= Actors * Frames * .90 &&
                rows.GroupBy(row => row.Actor).Count() == Actors), "healthy subscribers deliver at least 90 percent of snapshots across all actors");
            var baseline = observed.SelectMany(rows => rows.Where(row => row.SampleAt < StallAtMs)).ToArray();
            var stalled = observed.SelectMany(rows => rows.Where(row => row.SampleAt >= StallAtMs && row.SampleAt <= freedAt)).ToArray();
            var after = observed.SelectMany(rows => rows.Where(row => row.SampleAt > freedAt)).ToArray();
            Check(stalled.Length > 0 && Percentile(stalled) < 500 && after.Length > 0,
                "healthy observers stay below 500 ms P95 while another subscriber is stalled");
            var traffic = publishers.Select(publisher => publisher.Traffic.Read()).ToArray();
            Console.WriteLine(FormattableString.Invariant($"LOAD actors={Actors} publishers={publishers.Count} observers={Observers} acknowledged={acknowledged} elapsed_ms={elapsed} slow_window_ms={freedAt - StallAtMs}"));
            Console.WriteLine(FormattableString.Invariant($"LOAD phase=baseline frames={baseline.Length} p95_ms={Percentile(baseline):F2}"));
            Console.WriteLine(FormattableString.Invariant($"LOAD phase=stalled frames={stalled.Length} p95_ms={Percentile(stalled):F2}"));
            Console.WriteLine(FormattableString.Invariant($"LOAD phase=recovered frames={after.Length} p95_ms={Percentile(after):F2}"));
            Console.WriteLine(FormattableString.Invariant($"LOAD upstream_bytes={traffic.Sum(t => t.SentBytes)} upstream_messages={traffic.Sum(t => t.Sent)} publisher_serialize_ms={traffic.Sum(t => t.SerializeMilliseconds):F2}"));
            foreach (var (replica, i) in replicas.Select((replica, i) => (replica, i)))
            {
                var wire = replica.Traffic.Read();
                Console.WriteLine(FormattableString.Invariant($"LOAD observer={i + 1} snapshots={observed[i].Count} downstream_bytes={wire.ReceivedBytes} downstream_messages={wire.Received} parse_ms={wire.ParseMilliseconds:F2}"));
            }

            async Task<bool> TryNewReader()
            {
                try
                {
                    var (socket, _) = await RelayConnection.OpenAsync(endpoint, Observer(Guid.NewGuid()), token);
                    using (socket) socket.Abort();
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }

            async Task<MirrorSubscriber> ResumeAfterCapacityProbe()
            {
                // The capacity probe's socket can finish detaching just after its local abort.
                for (int attempt = 0; ; attempt++)
                {
                    try { return await MirrorSubscriber.ConnectRoomWithCueAcksAsync(slow, slowReplica, roles, token); }
                    catch (InvalidOperationException) when (attempt < 10) { await Task.Delay(100, token); }
                }
            }

            async Task DrainUntilStall()
            {
                while (watch.ElapsedMilliseconds < StallAtMs)
                    if (await TransportSocket.ReceiveAsync<Delivery>(blackhole, token) == null)
                        throw new IOException("The slow subscriber disconnected before the stall.");
            }

            async Task Publish(MirrorPublisher publisher, int group)
            {
                for (int tick = 0; tick < Frames; tick++)
                {
                    long sleep = tick * FrameMs - watch.ElapsedMilliseconds;
                    if (sleep > 0) await Task.Delay(TimeSpan.FromMilliseconds(sleep), stop.Token);
                    for (int i = group * 3; i < group * 3 + 3; i++)
                    {
                        var source = sources[i];
                        long time = watch.ElapsedMilliseconds;
                        var frame = BuildFrame(source, i, tick, time);
                        await ActorDeltaProbe.SendLiveAsync(publisher, source.Profile, frame, source.Revision, stop.Token);
                        Interlocked.Increment(ref acknowledged);
                        finalTime[i] = time;
                    }
                }
            }

            async Task Collect(MirrorSubscriber subscriber, int observer)
            {
                var last = new long[Actors];
                try
                {
                    while (await subscriber.ReadNextAsync(stop.Token) is { } update)
                    {
                        double now = watch.Elapsed.TotalMilliseconds;
                        foreach (var (role, actor) in update.View.Actors)
                        {
                            if (actor.State is not { } state || !index.TryGetValue(role, out int i) || state.Sequence <= last[i]) continue;
                            last[i] = state.Sequence;
                            var time = state.Data.GetProperty("sampleTimeMs").GetInt64();
                            observed[observer].Add(new(i, time, Math.Max(0, now - time)));
                        }
                        foreach (var evt in update.Events)
                        {
                            receivedCues.AddOrUpdate((observer, evt.Revision), 1, static (_, count) => count + 1);
                            if (evt.RequiresApplicationAck) await subscriber.AcknowledgeCueAsync(evt.Revision, true, stop.Token);
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var subscriber in subscriptions) await subscriber.DisposeAsync();
            foreach (var publisher in publishers.Skip(1)) publisher.Dispose();
        }
    }

    private static MirrorActorFrame BuildFrame(Source source, int actor, int tick, long time)
    {
        var bones = source.Bones;
        float phase = tick / 1024f;
        if (actor % 3 == 1)
        {
            bones = bones.ToArray();
            bones[4] = bones[4] with { Position = new(phase, 0, 1) };
        }
        else if (actor % 3 == 2)
        {
            bones = bones.Select(b => b with { Position = new(b.BoneIndex / 37f + phase, phase, .125f) }).ToArray();
        }
        var root = new MirrorActorRoot(new(tick / 20f, MathF.Max(0, MathF.Sin(tick / 12f)), actor), tick / 140f, null);
        return new(source.Profile.RoleId, root, bones, Empty, Empty) { SampleTimeMs = time, PoseMode = bones.Length != 0 };
    }

    private static double Percentile(Observation[] samples) =>
        samples.Select(row => row.Delay).Order().ElementAt((int)Math.Ceiling(samples.Length * .95) - 1);

    private static void Check(bool condition, string label, bool print = true)
    {
        if (!condition) throw new InvalidOperationException(label);
        if (print) Console.WriteLine("PASS " + label);
    }
}
