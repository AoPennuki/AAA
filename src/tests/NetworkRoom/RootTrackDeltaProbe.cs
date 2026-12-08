using System.Net.WebSockets;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class RootTrackDeltaProbe
{
    internal static async Task RunAsync(Uri relay, CancellationToken token)
    {
        var keys = Enumerable.Range(0, 520).Select(i => new Key($"key-{i:D4}", i * .2f, i / 11f)).ToArray();
        var moved = keys.Skip(1).Where(k => k.Id != "key-0117").Append(keys[0] with { Time = 80.5f, X = 77.25f })
            .Append(new Key("inserted", 105.15f, -25.5f)).OrderBy(k => k.Time).ToArray();
        var initial = Track(keys);
        var updated = Track(moved);
        var packed = MirrorTimelinePayload.Pack(initial);
        Require(TimelineTrackEnvelope.IsPacked(packed), "the test baseline uses the real packed root-track envelope");
        Require(TimelineKeyframeDelta.TryCreate(initial, updated, out var delta) &&
            TimelineKeyframeDelta.TryApply(packed, delta, out var reconstructed) && JsonElement.DeepEquals(reconstructed, updated),
            "move, insert and delete reconstruct exact root keys, tangents and metadata from a packed baseline");
        var invalid = TransportSocket.PayloadElement(new { Set = new[] { moved[0], moved[0] }, Remove = Array.Empty<string>() });
        Require(!TimelineKeyframeDelta.TryApply(initial, invalid, out _), "malformed edit IDs are rejected");
        Require(!TimelineKeyframeDelta.TryCreate(initial, Track(moved, offset: 3), out _),
            "a world offset edit uses a complete authoritative track");
        Require(!TimelineKeyframeDelta.TryCreate(initial, Track(keys.Select(k => k with { X = k.X + 1 })), out _),
            "a dense edit uses the full-track fallback");

        var third = Track(moved.Select(k => k.Id == "inserted" ? k with { X = -12f } : k));
        await VerifyWireAsync(relay, token, "root", initial, updated, third, invalid, "520 authored root frames");
    }

    internal static async Task VerifyWireAsync(Uri relay, CancellationToken token, string lane,
        JsonElement initial, JsonElement updated, JsonElement third, JsonElement invalid, string sample)
    {
        var role = Guid.NewGuid();
        string key = TransportSocket.ActorTrackPrefix + role.ToString("N") + ":" + lane;
        var packed = MirrorTimelinePayload.Pack(initial);
        if (!TimelineKeyframeDelta.TryCreateTrack(key, initial, updated, out var delta))
            throw new InvalidOperationException("Unable to prepare the track patch.");
        int cooldown = lane == "animation" ? 270 : 120;
        await using var tap = await ActorDeltaWireTap.StartAsync(relay, token);
        await using var legacyTap = await ActorDeltaWireTap.StartAsync(relay, token);
        using var host = await MirrorPublisher.ConnectRoomAsync(tap.Endpoint, token);
        Require(host.SupportsTrackDeltas(key), "publisher negotiates the track extension");
        var owner = host.RoomAccess!.Member;
        var invite = await owner.OpenNetworkRoomAsync(token);
        var profile = new MirrorActorProfile(role, "layout", "rig", [], JsonSerializer.SerializeToElement(new { }));
        Require((await host.PublishActorProfileAsync(profile, token)).Accepted, "actor profile establishes the private track owner");
        await owner.ReadRosterAsync(token);
        var replica = new MirrorReplica();
        var client = await MirrorSubscriber.ConnectRoomAsync(owner, replica, [role], token);
        var (legacy, hello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(legacyTap.Endpoint, false),
            new OpenSession(TransportSocket.Version, owner.RoomCode, ActorRoles: [role.ToString("N")],
                MemberId: owner.Id, MemberToken: owner.Credential, ActorTracks: true, LargeTimelineTracks: true,
                RootTrackDeltas: lane == "animation"), token);
        using (legacy)
        try
        {
            Require(!hello.AnimationTrackDeltas && hello.RootTrackDeltas == (lane == "animation"),
                "the older subscription can keep independent root-track support and receive full documents on this lane");
            var first = await host.UpsertActorTrackAsync(key, 0, packed, token);
            long baseline = first.ProjectRevision ?? throw new InvalidOperationException(first.Reason);
            Require(JsonElement.DeepEquals(await ReadTrack(client, baseline), initial), "new connection receives a complete confirmed baseline");
            Require(JsonElement.DeepEquals(MirrorTimelinePayload.Unpack((await ReadLegacy(legacy, baseline)).Payload), initial),
                "legacy client receives the same baseline");

            var receipt = await host.PatchActorTrackAsync(key, baseline, delta, token);
            long revision = receipt.ProjectRevision ?? throw new InvalidOperationException(receipt.Reason);
            Require(receipt.Accepted && revision > baseline &&
                JsonElement.DeepEquals(await ReadTrack(client, revision), updated),
                "negotiated sender and receiver apply the same committed version");
            var legacyDelivery = await ReadLegacy(legacy, revision);
            Require(legacyDelivery.TimelineBaseRevision == null && JsonElement.DeepEquals(MirrorTimelinePayload.Unpack(legacyDelivery.Payload), updated),
                "one room sends a complete updated document to the old client");

            var up = tap.Samples.Single(s => s.Upstream && s.Key == key && s.Type == "actor_track_patch");
            var down = tap.Samples.Single(s => !s.Upstream && s.Key == key && s.Revision == revision);
            var full = legacyTap.Samples.Single(s => !s.Upstream && s.Key == key && s.Revision == revision);
            Require(down.TrackBaseline == baseline && up.Bytes < full.Bytes / 4 && down.Bytes < full.Bytes / 4,
                "actual upstream and downstream messages carry sparse edits");
            Console.WriteLine($"WIRE {sample} | patch upload {up.Bytes} B, patch delivery {down.Bytes} B, legacy full {full.Bytes} B");

            var rejected = await host.PatchActorTrackAsync(key, baseline, delta, token);
            Require(!rejected.Accepted && rejected.ProjectRevision == revision, "stale edits cannot replace a confirmed track revision");
            await Task.Delay(cooldown, token);
            rejected = await host.PatchActorTrackAsync(key, revision, invalid, token);
            Require(!rejected.Accepted && rejected.ProjectRevision == revision, "malformed patches leave the confirmed track untouched");

            var guest = new MirrorRoomMember(relay, invite.RoomCode, "Guest keyframe editor");
            Require(await guest.EnterNetworkRoomAsync(invite, token), "another room member joins");
            using (var other = await MirrorPublisher.ConnectMemberAsync(guest, token))
                Require(!(await other.PatchActorTrackAsync(key, revision, delta, token)).Accepted,
                    "another member cannot patch an actor it does not own");

            await client.DisposeAsync();
            client = await MirrorSubscriber.ConnectRoomAsync(owner, replica, [role], token);
            Require(TimelineKeyframeDelta.TryCreateTrack(key, updated, third, out var more), "a second authored edit uses the new verified baseline");
            await Task.Delay(cooldown, token);
            var next = await host.PatchActorTrackAsync(key, revision, more, token);
            if (!next.Accepted) throw new InvalidOperationException($"Recovery write rejected: {next.Reason}");
            long recovery = next.ProjectRevision ?? throw new InvalidOperationException(next.Reason);
            Require(next.Accepted && JsonElement.DeepEquals(await ReadTrack(client, recovery), third) &&
                tap.Samples.Any(s => !s.Upstream && s.Key == key && s.Revision == recovery && s.TrackBaseline == null),
                "resumed subscription safely establishes an independent baseline through full delivery");

            var newView = new MirrorReplica();
            await using var fresh = await MirrorSubscriber.ConnectRoomAsync(owner, newView, [role], token);
            Require(JsonElement.DeepEquals(await ReadTrack(fresh, recovery), third),
                "late subscribers see the materialized room snapshot");
        }
        finally { await client.DisposeAsync(); }

        async Task<JsonElement> ReadTrack(MirrorSubscriber from, long revision)
        {
            while (await from.ReadNextAsync(token) is { } update)
                if (update.View.ProjectRevisions.GetValueOrDefault(key) == revision &&
                    update.View.Project.TryGetValue(key, out var value))
                    return MirrorTimelinePayload.Unpack(value);
            throw new IOException("Root-track subscription ended.");
        }

        async Task<Delivery> ReadLegacy(ClientWebSocket from, long revision)
        {
            while (await TransportSocket.ReceiveAsync<Delivery>(from, token, largeTracks: true) is { } item)
                if (item.Type == "project_upsert" && item.Key == key && item.Revision == revision) return item;
            throw new IOException("Legacy root-track subscription ended.");
        }
    }

    private sealed record Key(string Id, float Time, float X);

    private static JsonElement Track(IEnumerable<Key> source, float offset = 0)
    {
        var keys = source.Select(k => new
        {
            k.Id, k.Time, Interpolation = 1, Position = new { k.X, Y = 2.5f, Z = -7.5f },
            IncomingBend = new { X = .1f, Y = .3f },
            IncomingTangents = new { Entry = new { X = .1f, Y = .2f, Z = .3f }, Exit = new { X = .4f, Y = .5f, Z = .6f } },
            Rotation = k.X / 15f, ModelRotation = new { X = 0, Y = 0, Z = 0, W = 1 }
        }).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            Version = 1, Duration = keys[^1].Time, Binding = new { },
            AuthoredPositionOffset = new { X = offset, Y = 0, Z = 0 }, Keyframes = keys, AnimationEvents = Array.Empty<object>()
        });
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
