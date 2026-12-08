using System.Text.Json;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class RoomFactionProbe
{
    internal static async Task RunAsync(Uri relay)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var proxy = new NetworkDropProxy(relay);
        using var hostEditor = new TestGame().CreateEditor();
        using var guestEditor = new TestGame().CreateEditor();
        using var observerEditor = new TestGame().CreateEditor();
        await using var host = await AaaMirrorRoomSession.OpenHostAsync(hostEditor, relay, cancellation: token);
        var observerMember = new MirrorRoomMember(relay, host.Host!.Code, "Faction observer");
        Check(await observerMember.RequestJoinAsync(token) && await host.Host.DecideJoinAsync(observerMember.Id, true, token) &&
            await host.Host.SetProjectEditAccessAsync(observerMember.Id, true, token), "test observer has ordinary project editing rights");
        var invitation = await host.Member.OpenNetworkRoomAsync(token);
        var guestMember = new MirrorRoomMember(proxy.Endpoint, invitation.RoomCode, "Faction guest");
        Check(await guestMember.EnterNetworkRoomAsync(invitation, token) &&
            await observerMember.EnterNetworkRoomAsync(invitation, token), "three clients share one v3 room");
        await using var guest = await AaaMirrorRoomSession.OpenMemberAsync(guestEditor, guestMember, cancellation: token);
        await using var observer = await AaaMirrorRoomSession.OpenMemberAsync(observerEditor, observerMember, cancellation: token);
        var hostId = host.Member.Id;
        var guestId = guestMember.Id;
        var observerId = observerMember.Id;
        Check((await host.Member.ReadRosterAsync(token)).RoomFactions &&
            (await guestMember.ReadRosterAsync(token)).RoomFactions, "room roster advertises faction support");
        var revisions = new[] { host, guest, observer };
        long version = 0;
        await Publish(new() { [guestId] = RoomFaction.Team2, [observerId] = RoomFaction.Team2 });
        await WaitForVersion();
        Check(Relation(host, hostId, guestId) == RoomRelation.Hostile &&
            Relation(guest, guestId, hostId) == RoomRelation.Hostile &&
            Relation(observer, observerId, guestId) == RoomRelation.Friendly,
            "enemy is reciprocal and two members of another faction remain friendly to each other");

        using (var guestProject = await MirrorProjectEditor.ConnectRoomAsync(observerMember, token))
            Check(!(await guestProject.UpsertAsync(RoomFactions.Key, version, RoomFactions.Encode(RoomFactions.Default), token)).Accepted &&
                !(await guestProject.RemoveAsync(RoomFactions.Key, version, token)).Accepted,
                "guest project writes and deletes cannot modify factions");
        await using (var memberPublisher = await MirrorActorPublisherSession.OpenMemberAsync(
            await JoinAnotherMember(), token))
            Check(!(await memberPublisher.UpdateRoomObjectAsync(RoomFactions.Key, version, RoomFactions.Encode(RoomFactions.Default), token)).Accepted,
                "member publisher cannot modify room factions");

        using (var hostProject = await host.OpenProjectEditorAsync(token))
            Check(!(await hostProject.UpsertAsync(RoomFactions.Key, version, RoomFactions.Encode(RoomFactions.Default), token)).Accepted,
                "generic host project writes cannot bypass the reserved publisher path");
        Check(!(await host.SendRoomFactionsAsync(RoomFactions.Default, 0, token)).Accepted &&
            !(await host.SendRoomFactionsAsync(new Dictionary<Guid, RoomFaction> { [Guid.NewGuid()] = RoomFaction.Team2 }, version, token)).Accepted &&
            !RoomFactions.TryRead(JsonSerializer.SerializeToElement(new Dictionary<Guid, int> { [guestId] = 99 }), out _),
            "stale revision, unknown room membership and invalid team values are rejected");

        proxy.Disconnect();
        await Publish(new() { [guestId] = RoomFaction.Neutral });
        await WaitForVersion();
        Check(Relation(host, hostId, guestId) == RoomRelation.Neutral &&
            Relation(guest, guestId, hostId) == RoomRelation.Neutral &&
            Relation(observer, observerId, guestId) == RoomRelation.Neutral &&
            (await guestMember.ReadRosterAsync(token)).Members.Any(member => member.Id == guestId),
            "same guest identity receives the newest neutral relation after a TCP disconnect");

        await Publish(new());
        await WaitForVersion();
        Check(Relation(host, hostId, guestId) == RoomRelation.Friendly &&
            Relation(guest, guestId, hostId) == RoomRelation.Friendly,
            "returning to the default group restores friendly without a new room or subscriber");
        VerifyRuntime(relay, token);

        async Task Publish(Dictionary<Guid, RoomFaction> assignments)
        {
            var receipt = await host.SendRoomFactionsAsync(assignments, version, token);
            Check(receipt is { Accepted: true, ProjectRevision: { } next } && next > version, "host commits a new faction revision");
            version = receipt.ProjectRevision!.Value;
        }

        async Task WaitForVersion()
        {
            while (true)
            {
                foreach (var session in revisions) session.Advance(DateTimeOffset.UtcNow, null);
                if (revisions.All(session => session.Receiver.View.ProjectRevisions
                        .GetValueOrDefault(RoomFactions.Key) == version)) return;
                await Task.Delay(10, token);
            }
        }

        async Task<MirrorRoomMember> JoinAnotherMember()
        {
            var member = new MirrorRoomMember(relay, invitation.RoomCode, "Permission probe");
            if (!await member.EnterNetworkRoomAsync(invitation, token)) throw new InvalidOperationException("Cannot join permission probe.");
            return member;
        }
    }

    private static void VerifyRuntime(Uri relay, CancellationToken token)
    {
        const string layout = "faction-probe.lvb";
        var hostGame = new TestGame { ModelsReady = true, SourceX = 10, NetworkFixture = true };
        var guestGame = new TestGame { ModelsReady = true, SourceX = 20, NetworkFixture = true };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        hostGame.AttachScene(hostEditor);
        guestGame.AttachScene(guestEditor);
        var previousRelay = Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST");
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", relay.AbsoluteUri);
        var host = TestGame.CreateNetworkRuntime(hostEditor, TestGame.CreateLog(), () => "Runtime host",
            localPlayer: () => new ActorBinding { GameObjectId = 71, ObjectIndex = 1, Name = "Runtime host" });
        var guest = TestGame.CreateNetworkRuntime(guestEditor, TestGame.CreateLog(), () => "Runtime guest",
            localPlayer: () => new ActorBinding { GameObjectId = 71, ObjectIndex = 1, Name = "Runtime guest" });
        try
        {
            host.Create();
            Until(() => host.Snapshot.Invitation != null);
            guest.Join(host.Snapshot.Invitation!);
            Until(() => host.Snapshot.Factions != null && guest.Snapshot.Factions != null &&
                host.Snapshot.Roster.Members.Length == 2 && host.Snapshot.Receive?.Showing == 1 && guest.Snapshot.Receive?.Showing == 1);
            Guid member = guest.Snapshot.MemberId;
            var originalHost = guestEditor.ActorWorkspaceEntries.Single(guestEditor.IsMirrorActorPinned);
            var originalGuest = hostEditor.ActorWorkspaceEntries.Single(hostEditor.IsMirrorActorPinned);
            var hostRole = host.Snapshot.PlayerRole;
            var guestRole = guest.Snapshot.PlayerRole;

            guest.SetRoomFaction(Guid.Empty, RoomFaction.Team3);
            host.SetRoomFaction(member, RoomFaction.Team2);
            Until(() => host.Snapshot.Factions is { Writing: false } left && guest.Snapshot.Factions is { } right &&
                RoomFactions.Of(left.Assignments, member) == RoomFaction.Team2 && RoomFactions.Of(right.Assignments, member) == RoomFaction.Team2);
            Check(RoomFactions.Of(host.Snapshot.Factions!.Assignments, Guid.Empty) == RoomFaction.Team1 &&
                ReferenceEquals(originalHost, guestEditor.ActorWorkspaceEntries.Single(guestEditor.IsMirrorActorPinned)) &&
                ReferenceEquals(originalGuest, hostEditor.ActorWorkspaceEntries.Single(hostEditor.IsMirrorActorPinned)) &&
                host.Snapshot.PlayerRole == hostRole && guest.Snapshot.PlayerRole == guestRole,
                "the production room command switches the relation without replacing either actor or role");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", previousRelay);
            try
            {
                guest.ShutdownOnFramework();
                guest.ShutdownCompletion.GetAwaiter().GetResult();
            }
            finally
            {
                host.ShutdownOnFramework();
                host.ShutdownCompletion.GetAwaiter().GetResult();
            }
        }

        void Until(Func<bool> ready)
        {
            while (!ready())
            {
                host.Advance(layout, _ => false, MirrorLayoutReadiness.Ready);
                guest.Advance(layout, _ => false, MirrorLayoutReadiness.Ready);
                token.ThrowIfCancellationRequested();
                Thread.Sleep(15);
            }
        }
    }

    private static RoomRelation Relation(AaaMirrorRoomSession session, Guid local, Guid remote)
    {
        Check(session.Receiver.View.Project.TryGetValue(RoomFactions.Key, out var data), "subscriber receives faction checkpoint");
        if (!RoomFactions.TryRead(data, out var assignments)) throw new InvalidOperationException("Malformed faction checkpoint.");
        return RoomFactions.Between(assignments, local, remote);
    }

    private static void Check(bool result, string label)
    {
        if (!result) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
