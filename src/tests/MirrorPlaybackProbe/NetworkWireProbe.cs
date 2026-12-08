using System.Collections.Concurrent;
using System.Numerics;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class NetworkWireProbe
{
    internal static async Task RunAsync(Uri relay, bool requireRelayClock = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        await using var publisher = await MirrorActorPublisherSession.OpenRoomAsync(relay, ct);
        var host = publisher.RoomAccess!.Member;
        var invite = await host.OpenNetworkRoomAsync(ct);
        var member = new MirrorRoomMember(relay, invite.RoomCode, "Wire QA");
        if (!await member.EnterNetworkRoomAsync(invite, ct)) throw new IOException("Could not join the test room.");
        await MeasureAsync(1);
        await MeasureAsync(4);

        async Task MeasureAsync(int count)
        {
            const int frames = 80;
            var profiles = Enumerable.Range(0, count).Select(index => AaaMirrorPayloads.Profile(
                Guid.NewGuid(), "wire-test.lvb", "wire-rig", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = 17 } }) with
                { DisplayName = $"Wire actor {index}", EditableRoot = index != 0 }).ToArray();
            var states = new MirrorActorFrame[count];
            for (int index = 0; index < count; index++)
            {
                var profile = profiles[index];
                states[index] = AaaMirrorPayloads.Frame(profile, new() { Position = new(2 + index, 3, 4), Rotation = .4f },
                    [new() { ActionTimelineId = 42, Speed = 1 }], new(false, [], null, null, []), false, false, () => throw new InvalidOperationException());
                var receipt = await publisher.PublishAsync(profile, states[index], ct);
                if (!receipt.Accepted) throw new IOException("Relay rejected the initial test frame.");
            }
            await member.ReadRosterAsync(ct);
            await using var subscriber = await MirrorSubscriber.ConnectRoomAsync(member, new(), profiles.Select(profile => profile.RoleId), ct);
            var received = new List<long>();
            var receipts = new ConcurrentQueue<long>();
            int rejected = 0;
            int sent = 0;
            int auxiliarySent = 0;
            using var receiveStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var receive = ReadAsync();
            try
            {
                long start = Environment.TickCount64;
                for (int step = 0; step < frames; step++)
                {
                    long target = start + step * 50;
                    long wait = target - Environment.TickCount64;
                    if (wait > 0) await Task.Delay((int)wait, ct);
                    for (int index = 0; index < count; index++)
                    {
                        var sample = states[index] with { SampleTimeMs = Environment.TickCount64 };
                        if (index == 0) sample = sample with { Root = sample.Root with { Position = new Vector3(2 + step * .15f, 3, 4) } };
                        var profile = profiles[index];
                        bool measured = index == 0;
                        long sentAt = Environment.TickCount64;
                        if (await publisher.PublishLiveAsync(profile, sample, ack =>
                            {
                                if (!ack.Accepted) Interlocked.Increment(ref rejected);
                                else if (measured) receipts.Enqueue(Environment.TickCount64 - sentAt);
                            }))
                        {
                            if (measured) sent++;
                            else auxiliarySent++;
                        }
                    }
                }
                await Task.Delay(1250, ct);
            }
            finally
            {
                receiveStop.Cancel();
                await receive;
            }
            Console.WriteLine($"WIRE roles={count} sent={sent}/{frames} ack={receipts.Count} received={received.Count} " +
                $"auxiliarySent={auxiliarySent}/{(count - 1) * frames} rejected={rejected} " +
                $"ackMs={FormatLatency(receipts)} receiveMs={FormatLatency(received)}");
            if (sent == 0 || received.Count == 0 || rejected != 0)
                throw new IOException("The direct actor path did not deliver valid measurements.");
            foreach (var profile in profiles)
                if (!(await publisher.RemoveActorAsync(profile.RoleId, ct)).Accepted)
                    throw new IOException("Could not remove a test actor.");

            async Task ReadAsync()
            {
                long sequence = 0;
                var monitored = profiles[0];
                try
                {
                    while (await subscriber.ReadNextAsync(receiveStop.Token) is { } update)
                    {
                        if (update.View.Actors.GetValueOrDefault(monitored.RoleId)?.State is not { } state ||
                            state.Sequence == sequence) continue;
                        sequence = state.Sequence;
                        if (requireRelayClock && (state.RelayAcceptedAtMs is null || state.ReceivedAtMs is null))
                            throw new InvalidOperationException("The isolated relay must provide a receiver-stamped monotonic snapshot.");
                        if (MirrorActorPackets.ReadFrame(state.Data, monitored).SampleTimeMs is { } sample)
                            received.Add(Environment.TickCount64 - sample);
                    }
                }
                catch (OperationCanceledException) when (receiveStop.IsCancellationRequested) { }
            }
        }
    }

    private static string FormatLatency(IEnumerable<long> samples)
    {
        var sorted = samples.Order().ToArray();
        return sorted.Length == 0 ? "none" :
            $"{sorted[(sorted.Length - 1) / 2]}/{sorted[(int)((sorted.Length - 1) * .95)]} (median/p95)";
    }
}
