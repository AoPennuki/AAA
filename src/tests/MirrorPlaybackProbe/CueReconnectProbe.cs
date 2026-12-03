using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class CueReconnectProbe
{
    internal static async Task RunAsync(Uri relay)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var stop = deadline.Token;
        using var proxy = new NetworkDropProxy(relay);
        using var host = await MirrorPublisher.ConnectRoomAsync(relay, stop);
        var invite = await host.RoomAccess!.Member.OpenNetworkRoomAsync(stop);
        var guest = new MirrorRoomMember(proxy.Endpoint, invite.RoomCode, "Applied cue QA");
        Require(await guest.EnterNetworkRoomAsync(invite, stop), "guest joins through independently interrupted transport");
        var role = Guid.NewGuid();
        var payload = JsonSerializer.SerializeToElement(new { });
        var profile = new MirrorActorProfile(role, "fixture", "fixture", [], payload);
        var declaration = await host.PublishActorProfileAsync(profile, stop);
        var frame = new MirrorActorFrame(role, new(default, 0, null), [], payload, payload);
        Require(declaration.Accepted && (await host.PublishActorStateAsync(profile, frame, declaration.Revision, stop)).Accepted,
            "host publishes target for application receipts");
        await guest.ReadRosterAsync(stop);
        var target = new Target();
        await using var receiver = await MirrorActorSubscriberSession.OpenRoomAsync(guest, _ => target, [role], stop);
        await Until(() => receiver.Advance(DateTimeOffset.UtcNow).GetValueOrDefault(role) == MirrorActorPlaybackStatus.Current);
        proxy.HoldClientWrites(true);
        await Publish("applied-before-drop");
        await Until(() => AdvanceUntilCount(1) && proxy.HeldClientWrites > 0);
        Require(proxy.HeldClientWrites > 0, "first application acknowledgement is held before reaching the relay");

        target.Ready = false;
        await Publish("pending-before-drop");
        await Until(() => receiver.Advance(DateTimeOffset.UtcNow).GetValueOrDefault(role) == MirrorActorPlaybackStatus.WaitingForCue);
        Require(target.Applied.SequenceEqual(new[] { "applied-before-drop" }), "target refused pending cue without completing it");

        var previousSubscription = receiver.View.Revision;
        proxy.Disconnect();
        proxy.HoldClientWrites(false);
        await Publish("generated-offline");
        const string key = "object:advance-journal-for-recovery";
        long version = 0;
        for (int i = 0; i < 280; i++)
        {
            var write = await host.UpsertAsync(key, version, JsonSerializer.SerializeToElement(new { i }), stop);
            if (!write.Accepted) throw new InvalidOperationException(write.Reason);
            version = write.ProjectRevision!.Value;
        }
        await Until(() =>
        {
            receiver.Advance(DateTimeOffset.UtcNow);
            return receiver.View.Revision >= version && receiver.View.Revision > previousSubscription;
        });
        target.Ready = true;
        await Until(() => AdvanceUntilCount(3));
        Require(target.Applied.SequenceEqual(new[] { "applied-before-drop", "pending-before-drop", "generated-offline" }),
            "pending and offline events apply in order once after reconnect and journal rotation");
        await Publish("after-recovery");
        await Until(() => AdvanceUntilCount(4));
        Require(target.Applied.SequenceEqual(new[] { "applied-before-drop", "pending-before-drop", "generated-offline", "after-recovery" }),
            "recovery continues with no second application of earlier cues");
        await host.EndAsync(stop);

        bool AdvanceUntilCount(int count)
        {
            receiver.Advance(DateTimeOffset.UtcNow);
            return target.Applied.Count >= count;
        }

        async Task Until(Func<bool> completed)
        {
            while (!completed())
            {
                if (receiver.Fault is { } fault) throw new IOException("Receiver faulted.", fault);
                await Task.Delay(10, stop);
            }
        }

        async Task Publish(string instance)
        {
            var cue = new MirrorActorCue(role, declaration.Revision, instance, MirrorActorCueKind.AnimationStart, payload);
            var write = await host.PublishEventAsync(MirrorActorPlayback.CueKey, MirrorActorPackets.Cue(cue), 30_000, stop);
            if (!write.Accepted) throw new InvalidOperationException(write.Reason);
        }
    }

    private sealed class Target : IMirrorActorTarget
    {
        internal bool Ready { get; set; } = true;
        internal List<string> Applied { get; } = [];
        public bool TryBeginProfile(MirrorActorProfile profile, long revision) => true;
        public bool IsModelReady(long revision) => true;
        public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => true;
        public bool TryApplyCue(MirrorActorCue cue, long revision)
        {
            if (!Ready) return false;
            Applied.Add(cue.Instance);
            return true;
        }
        public void Release() { }
    }

    private static void Require(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
