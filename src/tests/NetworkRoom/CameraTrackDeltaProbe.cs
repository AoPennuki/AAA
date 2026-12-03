using System.Net.WebSockets;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class CameraTrackDeltaProbe
{
    internal static async Task RunAsync(Uri relay, CancellationToken token, bool expectDelta)
    {
        const string key = CameraKeyframeDelta.Key;
        var before = Archive(0);
        var after = Archive(1);
        var next = Archive(2);
        var full = MirrorTimelinePayload.Pack(after);
        if (!CameraKeyframeDelta.TryCreate(before, after, out var patch))
            throw new InvalidOperationException("Camera delta fixture did not produce a patch.");
        Check(CameraKeyframeDelta.TryApply(MirrorTimelinePayload.Pack(before), patch, out var rebuilt) &&
            JsonElement.DeepEquals(after, rebuilt), "all five camera lanes reconstruct the exact archive");
        Check(!CameraKeyframeDelta.TryCreate(before, Archive(1, "other.lvb"), out _),
            "a layout change needs a full camera archive");
        var invalid = TransportSocket.PayloadElement(new
        {
            Lanes = new[] { new { Name = "GazeKeyframes", Set = new[] { new Key("wrong-lane", 1, 1) }, Remove = Array.Empty<string>() } }
        });
        Check(!CameraKeyframeDelta.TryApply(before, invalid, out _), "camera patches cannot modify an actor lane");

        await using var tap = await ActorDeltaWireTap.StartAsync(relay, token);
        await using var legacyTap = await ActorDeltaWireTap.StartAsync(relay, token);
        using var host = await MirrorPublisher.ConnectRoomAsync(tap.Endpoint, token);
        var owner = host.RoomAccess!.Member;
        var invitation = await owner.OpenNetworkRoomAsync(token);
        using var editor = await MirrorProjectEditor.ConnectRoomAsync(owner, token);
        var replica = new MirrorReplica();
        var client = await MirrorSubscriber.ConnectRoomAsync(owner, replica, [], token);
        var (legacy, hello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(legacyTap.Endpoint, false),
            new OpenSession(TransportSocket.Version, owner.RoomCode, ActorRoles: [],
                MemberId: owner.Id, MemberToken: owner.Credential, ActorTracks: true, LargeTimelineTracks: true,
                AnimationTrackDeltas: true), token);
        using (legacy)
        try
        {
            Check(!hello.CameraTrackDeltas, "legacy subscriber does not negotiate camera deltas");
            long baseRevision = Revision(await editor.UpsertAsync(key, 0, MirrorTimelinePayload.Pack(before), token));
            Check(JsonElement.DeepEquals(before, await Read(client, baseRevision)) &&
                JsonElement.DeepEquals(before, MirrorTimelinePayload.Unpack((await ReadLegacy(legacy, baseRevision)).Payload)),
                "new and legacy subscriptions read the same camera baseline");
            long revision = Revision(await editor.UpdateCameraTrackAsync(baseRevision, full, patch, token));
            Check(JsonElement.DeepEquals(after, await Read(client, revision)),
                "the room editor commits the camera revision and the subscriber reconstructs it");
            var legacyFull = await ReadLegacy(legacy, revision);
            Check(legacyFull.TimelineBaseRevision == null && JsonElement.DeepEquals(after, MirrorTimelinePayload.Unpack(legacyFull.Payload)),
                "a subscriber without camera deltas gets the same full track");
            var up = tap.Samples.Last(s => s.Upstream && s.Key == key);
            var down = tap.Samples.Single(s => !s.Upstream && s.Key == key && s.Revision == revision);
            var old = legacyTap.Samples.Single(s => !s.Upstream && s.Key == key && s.Revision == revision);
            Check(expectDelta ? up.Type == CameraKeyframeDelta.WriteType && down.TrackBaseline == baseRevision &&
                up.Bytes < old.Bytes / 2 && down.Bytes < old.Bytes / 2 :
                up.Type == "project_upsert" && down.TrackBaseline == null && up.Bytes > old.Bytes / 2,
                expectDelta ? "the measured editor and subscriber messages are sparse" : "the new client falls back to a full upload on the old relay");
            Console.WriteLine($"WIRE camera track | edit upload {up.Bytes} B, edit delivery {down.Bytes} B, legacy full {old.Bytes} B");
            var stale = await editor.UpdateCameraTrackAsync(baseRevision, full, patch, token);
            Check(!stale.Accepted && stale.ProjectRevision == revision, "an outdated camera write leaves the authoritative version intact");
            if (expectDelta)
            {
                await Task.Delay(270, token);
                var rejected = await editor.UpdateCameraTrackAsync(revision, full, invalid, token);
                Check(!rejected.Accepted && rejected.ProjectRevision == revision, "the relay rejects out-of-schema camera updates");
            }
            var guest = new MirrorRoomMember(relay, invitation.RoomCode, "Camera viewer");
            Check(await guest.EnterNetworkRoomAsync(invitation, token), "a guest can join the camera room");
            using (var publisher = await MirrorPublisher.ConnectMemberAsync(guest, token))
                Check(!(await publisher.UpsertAsync(key, revision, full, token)).Accepted,
                    "an actor publisher cannot overwrite the room camera");
            if (!CameraKeyframeDelta.TryCreate(after, next, out var nextPatch)) throw new InvalidOperationException();
            await client.DisposeAsync();
            client = await MirrorSubscriber.ConnectRoomAsync(owner, replica, [], token);
            await Task.Delay(270, token);
            long recovery = Revision(await editor.UpdateCameraTrackAsync(revision, MirrorTimelinePayload.Pack(next), nextPatch, token));
            Check(JsonElement.DeepEquals(next, await Read(client, recovery)) &&
                tap.Samples.Any(s => !s.Upstream && s.Key == key && s.Revision == recovery && s.TrackBaseline == null),
                "a resumed subscription establishes a full connection baseline");
            await using var later = await MirrorSubscriber.ConnectRoomAsync(guest, new MirrorReplica(), [], token);
            Check(JsonElement.DeepEquals(next, await Read(later, recovery)), "late join reads the materialized camera archive");
        }
        finally { await client.DisposeAsync(); }

        async Task<JsonElement> Read(MirrorSubscriber from, long expected)
        {
            while (await from.ReadNextAsync(token) is { } update)
                if (update.View.ProjectRevisions.GetValueOrDefault(key) == expected &&
                    update.View.Project.TryGetValue(key, out var payload)) return MirrorTimelinePayload.Unpack(payload);
            throw new IOException("Camera subscription ended.");
        }

        async Task<Delivery> ReadLegacy(ClientWebSocket from, long expected)
        {
            while (await TransportSocket.ReceiveAsync<Delivery>(from, token, largeTracks: true) is { } item)
                if (item.Type == "project_upsert" && item.Key == key && item.Revision == expected) return item;
            throw new IOException("Legacy camera subscription ended.");
        }
    }

    private sealed record Key(string Id, float Time, float X);

    private static JsonElement Archive(int edited, string layout = "camera.lvb")
    {
        Key[] Lane(string name) => Enumerable.Range(0, 145).Select(i =>
                new Key($"{name}-{i:D3}", i * .2f, MathF.Sin(i) + (i == 20 ? edited * .17f : 0)))
            .Where(key => edited == 0 || key.Id != $"{name}-040").ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            Track = new
            {
                Duration = 29f, Keyframes = Lane("transform"), LensKeyframes = Lane("lens"),
                FovKeyframes = Lane("fov"), DistanceKeyframes = Lane("distance"), DofKeyframes = Lane("dof")
            },
            Follows = new { }, Layout = layout
        });
    }

    private static long Revision(MirrorWriteResult receipt) => receipt.Accepted && receipt.ProjectRevision is { } revision
        ? revision : throw new InvalidOperationException(receipt.Reason);

    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
