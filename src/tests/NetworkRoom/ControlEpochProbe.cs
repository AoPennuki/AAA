using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class ControlEpochProbe
{
    internal static async Task RunAsync(Uri relay, CancellationToken stop)
    {
        using var host = await MirrorPublisher.ConnectRoomAsync(relay, stop);
        var admin = host.RoomAccess!.Member;
        var invite = await admin.OpenNetworkRoomAsync(stop);
        var guest = new MirrorRoomMember(relay, invite.RoomCode, "Epoch guest");
        Check(await guest.EnterNetworkRoomAsync(invite, stop), "guest enters");
        using var writer = await MirrorPublisher.ConnectMemberAsync(guest, stop);
        var role = Guid.NewGuid();
        var otherRole = Guid.NewGuid();
        var empty = JsonSerializer.SerializeToElement(new { });
        var profile = new MirrorActorProfile(role, "epoch-layout", "epoch-rig", [new("j_kao", 0, MirrorBoneSlot.Character)], empty)
            { DisplayName = "Controllable actor", EditableRoot = true };
        var other = profile with { RoleId = otherRole, DisplayName = "Unrelated actor" };
        var before = await host.PublishActorProfileAsync(profile, stop);
        var otherBefore = await host.PublishActorProfileAsync(other, stop);
        Check(before.Accepted && otherBefore.Accepted &&
            (await host.PublishActorStateAsync(profile, Frame(1), before.Revision, stop)).Accepted &&
            (await host.PublishActorStateAsync(other, Frame(90) with { RoleId = otherRole }, otherBefore.Revision, stop)).Accepted,
            "host publishes two roles");
        await admin.ReadRosterAsync(stop);
        await using var viewer = await MirrorSubscriber.ConnectRoomAsync(admin, new(), [role, otherRole], stop);
        await Read(1, before.Revision);

        Check(await admin.AssignControllerAsync(role, guest.Id, stop), "first delegation");
        var first = await Current();
        Check(first.Controller == guest.Id && first.Owner == admin.Id && first.ControlEpoch > 0, "controller and owner are distinct");
        await Read(1, first.ControlEpoch);
        var rejectedOwner = await host.PublishActorStateAsync(role, Data(Frame(99)), before.Revision, stop, capturedEpoch: 0);
        Check(rejectedOwner.Reason == ActorAuthority.EpochChanged, "in-flight owner frame rejected");
        var g1 = await writer.PublishActorProfileAsync(profile, stop);
        Check(g1.Accepted && (await writer.PublishActorStateAsync(profile, Frame(2), g1.Revision, stop)).Accepted, "new controller authorizes full pose");
        var firstGuestFrame = await Read(2, g1.Revision, expectedAuthor: guest.Id);
        long oldPositionVersion = firstGuestFrame.Root.Versions!["position"];
        var oldCue = MirrorActorPackets.Cue(new(role, g1.Revision, "old-start", MirrorActorCueKind.AnimationStart, empty) { SampleTimeMs = 5 });
        Check(await admin.AssignControllerAsync(role, admin.Id, stop) && await admin.AssignControllerAsync(role, guest.Id, stop),
            "same guest regains control");
        var second = await Current();
        Check(second.Controller == guest.Id && second.ControlEpoch > first.ControlEpoch, "regrant issues a different epoch");
        await Read(2, second.ControlEpoch);
        Check((await writer.PublishActorProfileAsync(role, MirrorActorPackets.Profile(profile), stop, capturedEpoch: first.ControlEpoch)).Reason ==
            ActorAuthority.EpochChanged, "stale profile from same member rejected after regrant");
        Check((await writer.PublishActorStateAsync(role, Data(Frame(55)), second.ControlEpoch, stop, capturedEpoch: first.ControlEpoch)).Reason ==
            ActorAuthority.EpochChanged, "stale frame rejected even with current profile revision");
        Check((await writer.PublishActorCueAsync(oldCue, 1000, first.ControlEpoch)).Reason ==
            ActorAuthority.EpochChanged, "stale reliable cue rejected even from currently authorized member");
        Check((await writer.PublishActorCueAsync(oldCue, 1000, second.ControlEpoch)).Reason ==
            ActorAuthority.NoPermission, "a current epoch cannot replay a retired profile cue");
        var g2 = await writer.PublishActorProfileAsync(profile, stop);
        Check(g2.Accepted && (await writer.PublishActorStateAsync(profile, Frame(3), g2.Revision, stop)).Accepted, "regrant accepts new authoritative values");
        await Read(3, g2.Revision, expectedAuthor: guest.Id);
        var patch = JsonSerializer.SerializeToElement(new { channel = "position", value = new { x = 55, y = 0, z = 0 } });
        Check((await writer.PatchActorAsync(role, g2.Revision, oldPositionVersion, patch, first.ControlEpoch)).Reason ==
            ActorAuthority.EpochChanged, "an in-flight property patch from a retired authority is rejected");
        Check((await writer.PatchActorAsync(role, g2.Revision, oldPositionVersion, patch)).Reason == "Actor property changed",
            "a current controller must also edit the current property revision");

        await writer.ReconnectAsync(stop);
        var returned = await Current();
        Check(returned.Controller == admin.Id && returned.ControlEpoch > second.ControlEpoch, "transport loss returns control with a fresh epoch");
        await Read(3, returned.ControlEpoch);
        var rejoinedOwner = await host.PublishActorProfileAsync(profile, stop);
        Check(rejoinedOwner.Accepted && (await host.PublishActorStateAsync(profile, Frame(4), rejoinedOwner.Revision, stop)).Accepted,
            "owner resumes after observing the new authority");
        await Read(4, rejoinedOwner.Revision, expectedAuthor: admin.Id);
        Check((await host.PublishActorStateAsync(other, Frame(91) with { RoleId = otherRole }, otherBefore.Revision, stop)).Accepted,
            "handoffs never invalidate another actor");
        profile = profile with { RootEditAcks = true };
        var modern = await host.PublishActorProfileAsync(profile, stop);
        Check(modern.Accepted && (await host.PublishActorStateAsync(profile, Frame(6), modern.Revision, stop)).Accepted,
            "source declares application of confirmed root versions");
        var original = await Read(6, modern.Revision, expectedAuthor: admin.Id);
        Check((await writer.PatchActorAsync(role, modern.Revision, original.Root.Versions!["position"], patch)).Accepted,
            "guest confirms a position edit before taking control");
        var confirmed = await Read(55, modern.Revision, expectedAuthor: guest.Id, poseX: 6);
        Check(confirmed.Root.PendingEdits?.Contains("position") == true &&
            await admin.AssignControllerAsync(role, guest.Id, stop), "handoff begins while the position awaits native application");
        var takeover = await Current();
        await Read(55, takeover.ControlEpoch, expectedAuthor: guest.Id, poseX: 6);
        var lifted = await writer.PublishActorProfileAsync(profile, stop);
        Check(lifted.Accepted && (await writer.PublishActorStateAsync(profile, Frame(7), lifted.Revision, stop)).Accepted,
            "receiving controller may publish a fresh pose before applying the held position");
        var held = await Read(55, lifted.Revision, expectedAuthor: guest.Id, poseX: 7);
        Check(held.Root.PendingEdits?.Contains("position") == true && held.Root.Versions!["position"] == confirmed.Root.Versions!["position"],
            "new controller inherits the confirmed property across the profile change");
        var applied = Frame(8) with { Root = Frame(55).Root with
            { AppliedVersions = new Dictionary<string, long> { ["position"] = held.Root.Versions!["position"] } } };
        Check((await writer.PublishActorStateAsync(profile, applied, lifted.Revision, stop)).Accepted &&
            (await Read(55, lifted.Revision, expectedAuthor: guest.Id, poseX: 8)).Root.PendingEdits == null,
            "new controller can confirm the position even when it authored the edit");

        Check((await host.PatchActorAsync(role, lifted.Revision, held.Root.Versions!["position"], patch)).Accepted,
            "another position edit is accepted on the current layout");
        await Read(55, lifted.Revision, expectedAuthor: admin.Id, poseX: 8);
        profile = profile with { LayoutId = "another-layout" };
        var moved = await writer.PublishActorProfileAsync(profile, stop);
        Check(moved.Accepted && (await writer.PublishActorStateAsync(profile, Frame(9), moved.Revision, stop)).Accepted,
            "scene change accepts a fresh frame for the new layout");
        Check((await Read(9, moved.Revision, expectedAuthor: guest.Id)).Root.PendingEdits == null,
            "unapplied positions from the old layout do not block or move an actor in a new layout");

        Check((await host.RemoveActorAsync(role, stop)).Accepted && host.ActorControlEpoch(role) == 0,
            "actor removal clears the old local authority");
        var redeclared = await host.PublishActorProfileAsync(profile, stop);
        Check(redeclared.Accepted && (await host.PublishActorStateAsync(profile, Frame(5), redeclared.Revision, stop)).Accepted,
            "the owner can intentionally publish the same role again");
        Check((await Current()).ControlEpoch == 0 && writer.ActorControlEpoch(role) == 0,
            "observer replaces its retired authority when the role is intentionally recreated");
        await host.EndAsync(stop);

        async Task<NetworkRole> Current()
        {
            var found = (await guest.ReadRosterAsync(stop)).Roles.Single(entry => entry.Id == role);
            await admin.ReadRosterAsync(stop);
            return found;
        }

        JsonElement Data(MirrorActorFrame frame) => MirrorActorPackets.Frame(frame, profile);
        MirrorActorFrame Frame(int x) => new(role, new(new(x, 0, 0), 1, null),
            [new(0, new Vector3(x, 0, 0), Quaternion.Identity, new Vector3(1.1f))], empty, empty)
            { SampleTimeMs = x * 50, PoseMode = true };
        async Task<MirrorActorFrame> Read(int x, long revision, Guid? expectedAuthor = null, int? poseX = null)
        {
            while (await viewer.ReadNextAsync(stop) is { } update)
            {
                if (update.View.Actors.GetValueOrDefault(role)?.State is not { } sample || sample.ProfileRevision != revision)
                    continue;
                var frame = MirrorActorPackets.ReadFrame(sample.Data, profile);
                if (frame.Root.Position.X != x || !frame.Bones.SequenceEqual(Frame(poseX ?? x).Bones) ||
                    expectedAuthor.HasValue && frame.Root.Authors?.GetValueOrDefault("position") != expectedAuthor.Value)
                    continue;
                Check(true, $"role state {x} at profile {revision} retains pose {poseX ?? x} and authoritative labels");
                return frame;
            }
            throw new IOException("Observer disconnected before the authoritative frame.");
        }
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
