using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class CueReplayProbe
{
    internal static async Task RunAsync(Uri relay, CancellationToken stop)
    {
        using var publisher = await MirrorPublisher.ConnectRoomAsync(relay, stop);
        var host = publisher.RoomAccess!.Member;
        var invite = await host.OpenNetworkRoomAsync(stop);
        var member = new MirrorRoomMember(relay, invite.RoomCode, "Cue receiver");
        Require(await member.EnterNetworkRoomAsync(invite, stop), "join room");
        var role = Guid.NewGuid();
        var payload = JsonSerializer.SerializeToElement(new { });
        var profile = new MirrorActorProfile(role, "cue-test", "fixture", [], payload);
        var declaration = await publisher.PublishActorProfileAsync(profile, stop);
        Require(declaration.Accepted, "declare role");
        var frame = new MirrorActorFrame(role, new(default, 0, null), [], payload, payload);
        Require((await publisher.PublishActorStateAsync(profile, frame, declaration.Revision, stop)).Accepted, "publish state");
        await member.ReadRosterAsync(stop);

        var replica = new MirrorReplica();
        var anotherReplica = new MirrorReplica();
        var anotherMember = new MirrorRoomMember(relay, invite.RoomCode, "Independent cue receiver");
        Require(await anotherMember.EnterNetworkRoomAsync(invite, stop), "second cue receiver joins");
        await anotherMember.ReadRosterAsync(stop);
        long appliedRevision;
        long pendingRevision;
        await using (var another = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(anotherMember, anotherReplica, [role], stop))
        await using (var receiver = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            Require(receiver.AppliedCueAcks, "negotiate application acknowledgements");
            appliedRevision = await Publish("already-applied");
            pendingRevision = await Publish("pending-on-disconnect");
            var first = await NextCue(receiver);
            var second = await NextCue(receiver);
            Require(first.Revision == appliedRevision && second.Revision == pendingRevision &&
                first.RequiresApplicationAck && second.RequiresApplicationAck, "initial cue delivery order");
            await receiver.AcknowledgeCueAsync(appliedRevision, applied: true, stop);
            await Task.Delay(200, stop);
        }

        const string key = "object:cue-journal-load";
        long version = 0;
        for (int i = 0; i < 280; i++)
        {
            var edited = await publisher.UpsertAsync(key, version, JsonSerializer.SerializeToElement(new { i }), stop);
            if (!edited.Accepted) throw new InvalidOperationException(edited.Reason);
            version = edited.ProjectRevision!.Value;
        }
        Require(version - pendingRevision > 256, "rotate the ordinary 256-revision journal while disconnected");

        await using (var another = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(anotherMember, anotherReplica, [role], stop))
            Require((await NextCue(another)).Revision == appliedRevision, "one member acknowledgement never consumes another member cue");

        await using (var resumed = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            var replay = await NextCue(resumed);
            Require(replay.Revision == pendingRevision && replica.Current.Revision == version,
                "resume from full snapshot replays pending cue and excludes applied cue");
            await resumed.AcknowledgeCueAsync(replay.Revision, applied: true, stop);
            await Task.Delay(200, stop);
        }

        await using (var resumedAgain = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            long sentinel = await Publish("new-live-cue");
            Require((await NextCue(resumedAgain)).Revision == sentinel, "acknowledged cue never repeats on next reconnect");
        }

        await using (var fresh = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, new MirrorReplica(), [role], stop))
        {
            long sentinel = await Publish("new-reader-cue");
            Require((await NextCue(fresh)).Revision == sentinel, "fresh reader does not inherit historical actions");
        }
        long priorRevision = declaration.Revision;
        await using (var beforeHandoff = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            long retired = await Publish("unapplied-at-handoff");
            // Finish reading any earlier unacknowledged cue before rotating control.
            while ((await NextCue(beforeHandoff)).Revision != retired) { }
        }
        using var delegateWriter = await MirrorPublisher.ConnectMemberAsync(anotherMember, stop);
        Require(await host.AssignControllerAsync(role, anotherMember.Id, stop) &&
            await host.AssignControllerAsync(role, host.Id, stop), "control changes while receiver is detached");
        declaration = await publisher.PublishActorProfileAsync(profile, stop);
        Require(declaration.Accepted && declaration.Revision > priorRevision &&
            (await publisher.PublishActorStateAsync(profile, frame, declaration.Revision, stop)).Accepted,
            "publish next-generation state");
        await using (var afterHandoff = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            long next = await Publish("after-handoff");
            Require((await NextCue(afterHandoff)).Revision == next, "unapplied retired-authority cues are not replayed");
        }
        // Establish a replacement while the old reader socket is deliberately still open.
        await using (var original = await MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, [role], stop))
        {
            long restart = await Publish("pending-on-open-socket");
            while ((await NextCue(original)).Revision != restart) { }
            var (replacement, opened) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(relay, false),
                new OpenSession(TransportSocket.Version, member.RoomCode, ActorRoles: [role.ToString("N")],
                    MemberId: member.Id, MemberToken: member.Credential, CueReaderId: replica.CueReaderId), stop);
            using (replacement)
            {
                Require(opened.AppliedCueAcks, "same authenticated reader can reconnect before the old socket closes");
                Delivery? delivery;
                do { delivery = await TransportSocket.ReceiveAsync<Delivery>(replacement, stop); }
                while (delivery != null && (delivery.Type != "actor_cue" || delivery.Revision != restart));
                Require(delivery?.Revision == restart, "replacement reader receives the unapplied cue");
            }
        }
        await publisher.EndAsync(stop);

        async Task<long> Publish(string instance)
        {
            var cue = new MirrorActorCue(role, declaration.Revision, instance, MirrorActorCueKind.AnimationStart, payload);
            var receipt = await publisher.PublishEventAsync(MirrorActorPlayback.CueKey, MirrorActorPackets.Cue(cue), 30_000, stop);
            if (!receipt.Accepted) throw new InvalidOperationException(receipt.Reason);
            return receipt.Revision;
        }

        async Task<MirrorEvent> NextCue(MirrorSubscriber subscriber)
        {
            while (await subscriber.ReadNextAsync(stop) is { } update)
                if (update.Events.Count != 0) return update.Events.Single();
            throw new IOException("Subscriber disconnected before the cue.");
        }
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
