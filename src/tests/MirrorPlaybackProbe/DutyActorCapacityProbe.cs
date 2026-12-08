using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class DutyActorCapacityProbe
{
    internal static async Task RunAsync(Uri relay)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var proxy = new NetworkDropProxy(relay);
        using var host = await MirrorPublisher.ConnectRoomAsync(relay, token);
        var invite = await host.RoomAccess!.Member.OpenNetworkRoomAsync(token);
        var legacy = new MirrorRoomMember(relay, invite.RoomCode, "Legacy viewer");
        var legacyRequest = new PairingCommand(TransportSocket.Version, invite.RoomCode, "network_join",
            legacy.Credential, legacy.Id, Text: "Legacy viewer", InviteToken: invite.Token);
        Check(!(await PairingClient.ExchangeAsync(RelayConnection.Endpoint(relay, "pair"), legacyRequest, token)).Accepted,
            "an older client cannot join an extended room that it cannot decode");
        var guest = new MirrorRoomMember(proxy.Endpoint, invite.RoomCode, "Large duty viewer");
        Check(await guest.EnterNetworkRoomAsync(invite, token), "updated viewer joins through independently interruptible sockets");
        var roster = await guest.ReadRosterAsync(token);
        Check(roster.ExtendedDutyActors, "the room negotiates extra duty actor records");
        await using var receiver = await MirrorActorSubscriberSession.OpenRoomAsync(guest, _ => null, [], token);

        var duty = Enumerable.Range(1, TransportSocket.ExtendedDutyActorRecords).Select(id => MakeProfile((uint)id)).ToArray();
        var ordinary = Enumerable.Range(0, TransportSocket.StandardActorRecords).Select(_ => MakeProfile()).ToArray();
        foreach (var profile in duty.Concat(ordinary))
            if (!(await host.PublishActorProfileAsync(profile, token)).Accepted) throw new InvalidOperationException("Expected an available slot.");
        Check(!(await host.PublishActorProfileAsync(MakeProfile(99), token)).Accepted &&
            !(await host.PublishActorProfileAsync(MakeProfile(), token)).Accepted &&
            (await host.PublishActorProfileAsync(duty[0] with { DisplayName = "New phase" }, token)).Accepted,
            "capacity admits 32 duty and 16 ordinary roles, allows updates and rejects overflow");

        await guest.ReadRosterAsync(token);
        var grants = await receiver.FollowApprovedRolesAsync(null, token);
        Check(grants?.Count == TransportSocket.MaxActorRecords, "the subscriber receives all 48 authorized role grants");
        await WaitFor(() => receiver.View.Actors.Count == TransportSocket.MaxActorRecords);
        Check(receiver.View.Actors.Keys.ToHashSet().SetEquals(duty.Concat(ordinary).Select(profile => profile.RoleId)),
            "the subscriber commits a followed profile batch beyond the old bound");

        proxy.Disconnect();
        var changed = duty[0] with { DisplayName = "Recovered phase" };
        Check((await host.PublishActorProfileAsync(changed, token)).Accepted, "the host can publish a newer phase while the viewer reconnects");
        await WaitFor(() => receiver.View.Actors.Count == TransportSocket.MaxActorRecords &&
            receiver.View.Actors.TryGetValue(changed.RoleId, out var actor) &&
            MirrorActorPackets.ReadProfile(actor.Profile.Data).DisplayName == changed.DisplayName);
        Check((await receiver.FollowApprovedRolesAsync(grants, token))?.Count == TransportSocket.MaxActorRecords,
            "reconnect restores the full actor scope and the latest profile");

        using var standard = await MirrorPublisher.ConnectRoomAsync(relay, token);
        var standardMember = standard.RoomAccess!.Member;
        var defaultRequest = new PairingCommand(TransportSocket.Version, standardMember.RoomCode, "network_open", standardMember.Credential);
        Check((await PairingClient.ExchangeAsync(RelayConnection.Endpoint(relay, "pair"), defaultRequest, token)).Accepted &&
            !(await standardMember.ReadRosterAsync(token)).ExtendedDutyActors, "ordinary rooms stay compatible without the extension");
        foreach (var profile in ordinary)
            if (!(await standard.PublishActorProfileAsync(profile, token)).Accepted) throw new InvalidOperationException("Expected a standard slot.");
        Check(!(await standard.PublishActorProfileAsync(MakeProfile(1), token)).Accepted,
            "ordinary rooms retain the 16 actor limit");

        async Task WaitFor(Func<bool> ready)
        {
            while (!ready())
            {
                receiver.Advance(DateTimeOffset.UtcNow);
                if (receiver.Fault is { } failure) throw new IOException("Extended receiver stopped.", failure);
                await Task.Delay(10, token);
            }
        }
    }

    private static MirrorActorProfile MakeProfile(uint? dutyEntity = null) =>
        new(Guid.NewGuid(), "fixture-duty.lvb", "fixture", [], JsonSerializer.SerializeToElement(new { }))
        {
            DisplayName = "Fixture actor",
            NativeKind = dutyEntity.HasValue ? MirrorNativeActorKind.Hostile : MirrorNativeActorKind.None,
            DutyActor = dutyEntity is { } id ? new(12, id, id, Environment: true) : null,
        };

    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
