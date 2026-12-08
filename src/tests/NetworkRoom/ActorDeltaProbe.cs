using System.Net.WebSockets;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class ActorDeltaProbe
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement Animation = JsonSerializer.SerializeToElement(new { id = 358, progress = 0.375 });
    private static readonly JsonElement Effects = JsonSerializer.SerializeToElement(new { visible = true, jaw = 0.25, eyes = new { left = 0.42, right = 0.78 } });

    internal static async Task RunAsync(Uri relay, CancellationToken stop)
    {
        await using var measured = await ActorDeltaWireTap.StartAsync(relay, stop);
        await using var legacy = await ActorDeltaWireTap.StartAsync(relay, stop);
        using var host = await MirrorPublisher.ConnectRoomAsync(measured.Endpoint, stop);
        var member = host.RoomAccess!.Member;
        var admin = MemberAt(member, relay);
        var invite = await admin.OpenNetworkRoomAsync(stop);
        var guest = new MirrorRoomMember(relay, invite.RoomCode, "Other editor");
        Check(await guest.EnterNetworkRoomAsync(invite, stop), "guest joins for independent property editing");
        using var guestPublisher = await MirrorPublisher.ConnectMemberAsync(guest, stop);

        Guid role = Guid.NewGuid();
        string key = role.ToString("N");
        var bones = Enumerable.Range(0, 512).Select(index =>
            new MirrorBoneSample((ushort)index, new Vector3(index / 256f, index / 512f, -.5f),
                Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, index / 512f)), new Vector3(1, 1 + index / 512f, 1))).ToArray();
        var profile = new MirrorActorProfile(role, "delta-layout", "delta-rig",
            bones.Select(bone => new MirrorBoneId($"j_{bone.BoneIndex:D3}", 0, MirrorBoneSlot.Character)).ToArray(), Empty)
        { EditableRoot = true, RootEditAcks = true, DisplayName = "Full photography rig" };
        long revision = (await host.PublishActorProfileAsync(profile, stop)).Revision;
        await admin.ReadRosterAsync(stop);
        var replica = new MirrorReplica();
        var subscriber = await MirrorSubscriber.ConnectRoomAsync(member, replica, [role], stop);
        try
        {
            var (oldSubscriber, legacyHello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(legacy.Endpoint, false),
                new OpenSession(TransportSocket.Version, admin.RoomCode, ActorRoles: [key],
                    MemberId: admin.Id, MemberToken: admin.Credential, ExtendedDutyActors: true), stop);
            using (oldSubscriber)
            {
                Check(!legacyHello.ActorStateDeltas, "legacy subscriber keeps full frames");
                for (int i = 0; i < 50; i++)
                {
                    var expected = Frame(i);
                    var receipt = await SendLiveAsync(host, profile, expected, revision, stop);
                    var live = await ReadActorAsync(subscriber, profile, AcceptedSequence(receipt), stop);
                    var old = await ReadWireAsync(oldSubscriber, AcceptedSequence(receipt), stop);
                    var oldFrame = MirrorActorPackets.ReadFrame(old.Payload, profile);
                    if (live.Frame.Root.Position != expected.Root.Position || live.Frame.Root.Yaw != expected.Root.Yaw ||
                        live.Frame.SampleTimeMs != expected.SampleTimeMs || !live.Frame.Bones.SequenceEqual(bones) ||
                        !live.Frame.IkTargets.SequenceEqual(expected.IkTargets) || !JsonElement.DeepEquals(live.Data, old.Payload) ||
                        !JsonElement.DeepEquals(oldFrame.Effects, Effects) || !JsonElement.DeepEquals(oldFrame.Animation, Animation))
                        throw new InvalidOperationException($"Frame {i} changed authored data.");
                    if (i != 49) await Task.Delay(50, stop);
                }
                Check(true, "50 frames including all 512 position/rotation/scale bones, IK, facial effects and animation reconstruct exactly");
                var ingress = measured.Samples.Where(s => s.Key == key && s.Upstream).ToArray();
                var deltaOutput = measured.Samples.Where(s => s.Key == key && !s.Upstream).ToArray();
                var fullOutput = legacy.Samples.Where(s => s.Key == key && !s.Upstream).ToArray();
                var rawTotal = fullOutput.Sum(s => s.Bytes);
                Check(ingress.Length == 50 && deltaOutput.Length == 50 && fullOutput.Length == 50 &&
                    ingress.Count(s => s.BaseSequence == null) is >= 2 and <= 7 &&
                    deltaOutput.Count(s => s.BaseSequence == null) is >= 2 and <= 7 &&
                    fullOutput.All(s => s.BaseSequence == null), "real wire negotiates deltas and periodically refreshes both full anchors");
                Console.WriteLine($"WIRE one 512-bone actor | 50 checked frames | publish {ingress.Sum(s => s.Bytes)} B, " +
                    $"delta delivery {deltaOutput.Sum(s => s.Bytes)} B, legacy delivery {rawTotal} B");
                Check(deltaOutput.Sum(s => s.Bytes) < rawTotal / 5, "stable photography data does not consume repeated pose bandwidth");

                var lastWire = MirrorActorPackets.ReadFrame(replica.Current.Actors[role].State!.Data, profile);
                var yawPatch = JsonSerializer.SerializeToElement(new { channel = "yaw", value = -1.75f });
                var guestEdit = await guestPublisher.PatchActorAsync(role, revision, lastWire.Root.Versions!["yaw"], yawPatch);
                Check(guestEdit.Accepted, "guest can publish an independent yaw property edit");
                // Simulate an older captured pose sent after a different member's edit was accepted.
                var delayed = Frame(50) with
                {
                    Root = Frame(50).Root with { Yaw = .25f, Rotation = Quaternion.Identity },
                    Bones = [new(0, new Vector3(8, 9, 10), null, null)]
                };
                var positionResult = await SendLiveAsync(host, profile, delayed, revision, stop);
                var combined = await ReadActorAsync(subscriber, profile, AcceptedSequence(positionResult), stop);
                Console.WriteLine(FormattableString.Invariant(
                    $"ROOT delayed pose: yaw={combined.Frame.Root.Yaw}, modelRotation={combined.Frame.Root.Rotation.HasValue}"));
                Check(combined.Frame.Root.Position == delayed.Root.Position && combined.Frame.Root.Yaw == -1.75f &&
                    combined.Frame.Root.Rotation == null && combined.Frame.Bones.SequenceEqual(delayed.Bones) &&
                    combined.Frame.Root.Authors?["yaw"] == guest.Id &&
                    combined.Frame.Root.PendingEdits?.SequenceEqual(["yaw", "rotation"]) == true,
                    "captured motion and pose are accepted without overwriting confirmed yaw or model rotation");

                long firstYaw = combined.Frame.Root.Versions!["yaw"];
                var secondEdit = await guestPublisher.PatchActorAsync(role, revision, firstYaw,
                    JsonSerializer.SerializeToElement(new { channel = "yaw", value = -2f }));
                Check(secondEdit.Accepted, "a second edit supersedes a pending root version");
                var tooOld = delayed with
                {
                    Root = delayed.Root with { AppliedVersions = new Dictionary<string, long> { ["yaw"] = firstYaw, ["rotation"] = firstYaw } }
                };
                var olderAck = await SendLiveAsync(host, profile, tooOld, revision, stop);
                var stillHeld = await ReadActorAsync(subscriber, profile, AcceptedSequence(olderAck), stop);
                Check(stillHeld.Frame.Root.Yaw == -2 && stillHeld.Frame.Root.Rotation == null &&
                    stillHeld.Frame.Root.PendingEdits?.Count == 2, "an ACK for a superseded property version cannot release the newer edit");

                long currentYaw = stillHeld.Frame.Root.Versions!["yaw"];
                var applied = Frame(51) with
                {
                    Root = Frame(51).Root with
                    {
                        Yaw = -2,
                        AppliedVersions = new Dictionary<string, long> { ["yaw"] = currentYaw, ["rotation"] = currentYaw }
                    },
                    BoneOffsets = true, Animation = Empty
                };
                var appliedWrite = await SendLiveAsync(host, profile, applied, revision, stop);
                var confirmed = await ReadActorAsync(subscriber, profile, AcceptedSequence(appliedWrite), stop);
                Check(confirmed.Frame.Root.Yaw == -2 && confirmed.Frame.Root.Versions?["yaw"] == currentYaw &&
                    confirmed.Frame.Root.PendingEdits == null && confirmed.Frame.Root.AppliedVersions == null &&
                    confirmed.Frame.BoneOffsets && confirmed.Frame.Bones.SequenceEqual(bones),
                    "application ACK releases exactly its pending channels without turning into a new edit or wire state");

                var offsets = Frame(51) with { BoneOffsets = true, Animation = Empty, SampleTimeMs = 2675 };
                var offsetWrite = await SendLiveAsync(host, profile, offsets, revision, stop);
                var decoded = await ReadActorAsync(subscriber, profile, AcceptedSequence(offsetWrite), stop);
                Check(decoded.Frame.BoneOffsets && decoded.Frame.Bones.SequenceEqual(bones) && JsonElement.DeepEquals(decoded.Frame.Animation, Empty) &&
                    decoded.Frame.Root.Yaw == offsets.Root.Yaw && decoded.Frame.Root.Authors?["yaw"] == admin.Id,
                    "after application, the current source can move and keep precise pose offsets");
                var native = Frame(52) with { PoseMode = false, Bones = [], IkTargets = [], Animation = Empty, Effects = Empty };
                var nativeWrite = await SendLiveAsync(host, profile, native, revision, stop);
                var released = await ReadActorAsync(subscriber, profile, AcceptedSequence(nativeWrite), stop);
                Check(!released.Frame.PoseMode && released.Frame.Bones.Count == 0 && released.Frame.IkTargets.Count == 0 &&
                    JsonElement.DeepEquals(released.Frame.Effects, Empty), "native activity releases both pose spaces and IK");
            }

            var baselineSequence = replica.Current.Actors[role].State!.Sequence;
            int precedingAnchors = CountAnchors(measured, key, baselineSequence);
            await subscriber.DisposeAsync();
            subscriber = await MirrorSubscriber.ConnectRoomAsync(member, replica, [role], stop);
            while (CountAnchors(measured, key, baselineSequence) == precedingAnchors)
                await Task.Delay(10, stop);
            var followUp = Frame(53);
            var resumed = await SendLiveAsync(host, profile, followUp, revision, stop);
            var reconnected = await ReadActorAsync(subscriber, profile, AcceptedSequence(resumed), stop);
            Check(reconnected.Frame.Bones.SequenceEqual(bones) &&
                CountAnchors(measured, key, baselineSequence) > precedingAnchors,
                "reconnecting observer receives a full anchor at the last sequence");
            await host.ReconnectAsync(stop);
            var resumedPublish = await SendLiveAsync(host, profile, Frame(54), revision, stop);
            await ReadActorAsync(subscriber, profile, AcceptedSequence(resumedPublish), stop);
            Check(measured.Samples.Any(s => s.Key == key && s.Upstream && s.Sequence == resumedPublish.Sequence && s.BaseSequence == null),
                "publisher reconnect starts with a full write");
        }
        finally { await subscriber.DisposeAsync(); }

        await CheckRejectionsAsync(relay, profile, Frame(0), Frame(1), stop);
        await CheckFourActorsAsync(relay, profile, Frame(0), stop);

        MirrorActorFrame Frame(int index) => new(role, new(new(index, 2, 3), 1.1f, null), bones, Animation, Effects)
        {
            PoseMode = true, SampleTimeMs = 100 + index * 50, IkTargets = [new(14, new(1, 2, 3))]
        };
    }

    private static async Task CheckRejectionsAsync(Uri relay, MirrorActorProfile profile, MirrorActorFrame first,
        MirrorActorFrame second, CancellationToken stop)
    {
        string key = profile.RoleId.ToString("N");
        var (host, opened) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(relay, true),
            new OpenSession(TransportSocket.Version, AllowResume: true, RequirePairing: true, ActorStateDeltas: true), stop);
        using (host)
        {
            Check(opened.ActorStateDeltas, "relay explicitly advertises publisher delta support");
            var announce = await Send(new("actor_profile", 1, key, MirrorActorPackets.Profile(profile)));
            var full = MirrorActorPackets.Frame(first, profile);
            var changed = MirrorActorPackets.Frame(second, profile);
            Check(ActorStateDelta.TryCreate(full, changed, out var delta) &&
                ActorStateDelta.TryApply(full, delta, out var rebuilt) && JsonElement.DeepEquals(rebuilt, changed),
                "delta codec is lossless before framing");
            var write = await Send(new("actor_state", 2, key, full, announce.Revision));
            Check(write.Accepted, "full basis is established by the authorized publisher");
            var missing = await Send(new("actor_state", 3, key, delta, announce.Revision, ActorStateBaseSequence: 99));
            Check(missing.Reason == ActorStateDelta.BaselineChanged, "wrong publisher baseline is rejected intact");
            var malformed = JsonSerializer.SerializeToElement(new { set = new { roleId = Guid.NewGuid() }, remove = Array.Empty<string>() });
            var injected = await Send(new("actor_state", 3, key, malformed, announce.Revision, ActorStateBaseSequence: 2));
            Check(!injected.Accepted, "delta cannot edit identity");
            var accepted = new WriteMessage("actor_state", 3, key, delta, announce.Revision, ActorStateBaseSequence: 2);
            var initial = await Send(accepted);
            Check(initial.Accepted && await Send(accepted) == initial, "reliable sequence retries preserve delta identity and receipt");
            var replacement = await Send(new("actor_profile", 4, key, MirrorActorPackets.Profile(profile)));
            Check((await Send(accepted with { Sequence = 5, ProfileRevision = replacement.Revision })).Reason ==
                ActorStateDelta.BaselineChanged, "full anchor cannot cross profile replacement");
            Check((await Send(new("actor_state", 5, key, changed, replacement.Revision))).Accepted,
                "a full sample recovers after a stale basis rejection");
        }
        Task<MirrorWriteResult> Send(WriteMessage value) => RelayConnection.WriteAsync(host, value, stop);
    }

    private static async Task CheckFourActorsAsync(Uri relay, MirrorActorProfile template, MirrorActorFrame sample,
        CancellationToken stop)
    {
        await using var tap = await ActorDeltaWireTap.StartAsync(relay, stop);
        using var publisher = await MirrorPublisher.ConnectRoomAsync(tap.Endpoint, stop);
        var member = publisher.RoomAccess!.Member;
        var owner = MemberAt(member, relay);
        await owner.OpenNetworkRoomAsync(stop);
        var profiles = Enumerable.Range(1, 4).Select(i =>
            template with { RoleId = Guid.NewGuid(), EditableRoot = false, DisplayName = $"Actor {i}" }).ToArray();
        var revisions = new long[profiles.Length];
        for (int i = 0; i < profiles.Length; i++)
            revisions[i] = (await publisher.PublishActorProfileAsync(profiles[i], stop)).Revision;
        await owner.ReadRosterAsync(stop);
        var roles = profiles.Select(p => p.RoleId).ToArray();
        await using var observer = await MirrorSubscriber.ConnectRoomAsync(member, new(), roles, stop);
        const int ticks = 46;
        for (int tick = 1; tick <= ticks; tick++)
        {
            var writes = profiles.Select((profile, i) => SendLiveAsync(publisher, profile, sample with
            {
                RoleId = profile.RoleId, SampleTimeMs = tick * 50,
                Root = sample.Root with { Position = new Vector3(tick, i, 0) }
            }, revisions[i], stop));
            await Task.WhenAll(writes);
            var waiting = new HashSet<Guid>(roles);
            while (waiting.Count != 0 && await observer.ReadNextAsync(stop) is { } update)
            {
                foreach (var profile in profiles)
                    if (waiting.Contains(profile.RoleId) &&
                        update.View.Actors.GetValueOrDefault(profile.RoleId)?.State is { } state)
                    {
                        var frame = MirrorActorPackets.ReadFrame(state.Data, profile);
                        if (frame.SampleTimeMs != tick * 50) continue;
                        if (frame.Root.Position.X != tick || !frame.Bones.SequenceEqual(sample.Bones))
                            throw new InvalidOperationException("Concurrent actor stream diverged.");
                        waiting.Remove(profile.RoleId);
                    }
            }
            if (waiting.Count != 0) throw new IOException("Subscription ended during four-actor test.");
            if (tick < ticks) await Task.Delay(50, stop);
        }
        var frames = tap.Samples.ToArray();
        var up = frames.Where(x => x.Upstream).ToArray();
        var down = frames.Where(x => !x.Upstream).ToArray();
        Check(up.Length == ticks * 4 && down.Length == ticks * 4 &&
            up.Where(x => x.BaseSequence != null).Select(x => x.Key).Distinct().Count() == 4 &&
            down.Where(x => x.BaseSequence != null).Select(x => x.Key).Distinct().Count() == 4,
            "four concurrent actors each maintain independent pose baselines");
        Console.WriteLine($"WIRE four 512-bone actors | {down.Length} checked frames | publish {up.Sum(x => x.Bytes)} B, " +
            $"delta delivery {down.Sum(x => x.Bytes)} B");
    }

    internal static MirrorRoomMember MemberAt(MirrorRoomMember member, Uri relay) =>
        new(relay, member.RoomCode, "Host", member.Id, member.Credential);

    internal static int CountAnchors(ActorDeltaWireTap tap, string key, long sequence) =>
        tap.Samples.Count(s => s.Key == key && !s.Upstream && s.Sequence == sequence && s.BaseSequence == null);

    internal static long AcceptedSequence(MirrorWriteResult receipt) => receipt.DeliverySequence ?? receipt.Sequence;

    internal static async Task<MirrorWriteResult> SendLiveAsync(MirrorPublisher host, MirrorActorProfile profile,
        MirrorActorFrame frame, long revision, CancellationToken stop)
    {
        var done = new TaskCompletionSource<MirrorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!await host.SendLiveStateAsync(profile.RoleId, MirrorActorPackets.Frame(frame, profile), revision, r => done.SetResult(r), 0))
            throw new InvalidOperationException("Live sample was not queued.");
        var result = await done.Task.WaitAsync(stop);
        if (!result.Accepted) throw new InvalidOperationException(result.Reason);
        return result;
    }

    internal static async Task<(MirrorActorFrame Frame, JsonElement Data)> ReadActorAsync(MirrorSubscriber subscriber,
        MirrorActorProfile profile, long sequence, CancellationToken stop)
    {
        while (await subscriber.ReadNextAsync(stop) is { } update)
            if (update.View.Actors.GetValueOrDefault(profile.RoleId)?.State is { } current && current.Sequence == sequence)
                return (MirrorActorPackets.ReadFrame(current.Data, profile), current.Data);
        throw new IOException("Subscription ended before the expected state.");
    }

    internal static async Task<Delivery> ReadWireAsync(ClientWebSocket socket, long sequence, CancellationToken stop)
    {
        while (await TransportSocket.ReceiveAsync<Delivery>(socket, stop) is { } message)
            if (message.Type == "actor_state" && message.Sequence == sequence) return message;
        throw new IOException("Legacy subscription ended before the expected state.");
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
