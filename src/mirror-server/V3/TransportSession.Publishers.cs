using System.Diagnostics;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    internal sealed class Publisher(Guid owner)
    {
        internal Guid Owner { get; } = owner;
        internal Guid Id { get; } = Guid.NewGuid();
        internal WriteMessage? LastWrite { get; set; }
        internal WriteReceipt? LastReceipt { get; set; }
        internal long LastSequence => LastReceipt?.Sequence ?? 0;
        internal bool Attached { get; set; } = true;
        internal long DetachedAt { get; set; }
        internal long NextTimelinePatchAt { get; set; }
        internal bool ExpiryScheduled { get; set; }
        internal CancellationTokenSource Revoked { get; } = new();
    }

    private readonly Dictionary<string, Guid> objectOwners = new(StringComparer.Ordinal);
    private static bool TryLiveObjectChannel(string? key, out string entity)
    {
        entity = "";
        if (key is not { Length: >= 42 } || !key.StartsWith("live:", StringComparison.Ordinal) ||
            key[37] != ':' || !Guid.TryParseExact(key.AsSpan(5, 32), "N", out _)) return false;
        if (key[38..] is not ("position" or "rotation" or "scale" or "color" or "intensity" or "speed" or
            "lightRange" or "lightIntensity" or "lightAngle" or "visible" or "name")) return false;
        entity = "object:live-" + key.Substring(5, 32);
        return true;
    }

    private static bool ValidLiveChannel(WriteMessage message)
    {
        if (message.Payload.ValueKind != JsonValueKind.Object ||
            !message.Payload.TryGetProperty("value", out var value)) return false;
        var channel = message.Key![38..];
        if (channel == "name") return value.ValueKind == JsonValueKind.String && TransportSocket.ValidPlacementName(value.GetString());
        if (channel == "visible") return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        if (channel is "speed" or "lightRange" or "lightIntensity" or "lightAngle")
            return Number(value, 1000) && value.GetDouble() >= 0;
        if (value.ValueKind != JsonValueKind.Object) return false;
        if (!value.TryGetProperty("X", out var x) || !value.TryGetProperty("Y", out var y) ||
            !value.TryGetProperty("Z", out var z) || !Number(x, 100000) || !Number(y, 100000) ||
            !Number(z, 100000)) return false;
        if (channel is not ("color" or "rotation")) return true;
        if (!value.TryGetProperty("W", out var w) || !Number(w, 100000)) return false;
        if (channel != "rotation") return true;
        double sum = x.GetDouble() * x.GetDouble() + y.GetDouble() * y.GetDouble() +
            z.GetDouble() * z.GetDouble() + w.GetDouble() * w.GetDouble();
        return sum is >= .9 and <= 1.1;

        static bool Number(JsonElement v, double max) => v.ValueKind == JsonValueKind.Number &&
            v.TryGetDouble(out var n) && double.IsFinite(n) && Math.Abs(n) <= max;
    }

    private Guid ActorController(string key, ActorStream actor) => controllers.GetValueOrDefault(key, actor.Owner);

    private bool MatchesActorControlEpoch(WriteMessage message)
    {
        if (pairing?.NetworkRoom != true) return message.ActorControlEpoch is null or 0;
        string? key = null;
        if (message.Type is "actor_profile" or "actor_state" or "actor_patch")
            key = message.Key;
        else if (message.Type == "event" && message.Key == "actor:cue" &&
            message.Payload.ValueKind == JsonValueKind.Object &&
            message.Payload.TryGetProperty("roleId", out var role) && role.ValueKind == JsonValueKind.String &&
            role.TryGetGuid(out var id))
            key = id.ToString("N");
        long expected = key != null ? actors.GetValueOrDefault(key)?.ControlEpoch ?? 0 : 0;
        return message.ActorControlEpoch.GetValueOrDefault() == expected;
    }

    private readonly Publisher hostPublisher = new(Guid.Empty);
    private readonly Dictionary<Guid, Publisher> memberPublishers = [];

    internal Publisher? AttachMemberPublisher(Guid owner, string? credential, Guid? publisherId, TimeSpan grace)
    {
        lock (gate)
        {
            if (ended || pairing?.CanPublish(owner, credential) != true) return null;
            if (memberPublishers.TryGetValue(owner, out var existing))
            {
                if (existing.Attached) return null;
                if (Stopwatch.GetElapsedTime(existing.DetachedAt) < grace)
                {
                    if (publisherId is not null && publisherId != existing.Id) return null;
                    existing.Attached = true;
                    return existing;
                }
                RemoveMemberPublisher(existing);
            }
            if (publisherId is not null) return null;
            var created = new Publisher(owner);
            memberPublishers.Add(owner, created);
            return created;
        }
    }

    internal void DetachMemberPublisher(Publisher publisher, bool intentional, TimeSpan grace)
    {
        lock (gate)
        {
            if (!memberPublishers.TryGetValue(publisher.Owner, out var current) || current != publisher) return;
            publisher.Attached = false;
            ReturnActorControllers(publisher.Owner);
            if (intentional)
            {
                RemoveMemberPublisher(publisher);
                return;
            }
            publisher.DetachedAt = Stopwatch.GetTimestamp();
            if (!publisher.ExpiryScheduled)
            {
                publisher.ExpiryScheduled = true;
                _ = ExpireMemberPublisherAsync(publisher, grace);
            }
        }
    }

    private async Task ExpireMemberPublisherAsync(Publisher publisher, TimeSpan grace)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (gate)
            {
                if (publisher.Revoked.IsCancellationRequested) return;
                if (publisher.Attached)
                {
                    publisher.ExpiryScheduled = false;
                    return;
                }
                remaining = grace - Stopwatch.GetElapsedTime(publisher.DetachedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    RemoveMemberPublisher(publisher);
                    return;
                }
            }
            try { await Task.Delay(remaining, publisher.Revoked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void RemoveMemberPublisher(Publisher publisher)
    {
        memberPublishers.Remove(publisher.Owner);
        if (pairing?.NetworkRoom == true)
        {
            pairing.ExpireNetworkMember(publisher.Owner);
            ForgetCueReaders(publisher.Owner);
            foreach (var subscriber in subscribers)
                if (subscriber.MemberId == publisher.Owner) subscriber.Revoked.Cancel();
            ReturnActorControllers(publisher.Owner);
        }
        publisher.Attached = false;
        publisher.Revoked.Cancel();
        var roles = actors.Where(entry => entry.Value.Owner == publisher.Owner).Select(entry => entry.Key).ToArray();
        foreach (var role in roles)
            Commit(new Delivery("actor_remove", ++revision, ++deliverySequence, role), 0);
        var objects = objectOwners.Where(entry => entry.Value == publisher.Owner).Select(entry => entry.Key).ToArray();
        if (pairing?.KeepPlacedObjects == true)
        {
            // Placed set pieces belong to the room after their builder leaves.
            // The host can manage their metadata while members continue editing live channels.
            foreach (var key in objects)
            {
                objectOwners[key] = Guid.Empty;
                if (!TransportSocket.TryPlacementKey(key, out _) || !project.TryGetValue(key, out var placement)) continue;
                // Publish the handoff as an authoritative update. Keep the same placement ID,
                // track and live channels, including for clients joining after the transfer.
                Commit(placement.Item with
                {
                    Revision = ++revision, Sequence = ++deliverySequence, PlacementRetained = true
                }, placement.Bytes, Guid.Empty);
            }
        }
        else
        {
            foreach (var key in objects)
            {
                Commit(new Delivery("project_remove", ++revision, ++deliverySequence, key), 0);
                projectVersions.Remove(key);
            }
        }
        if (roles.Length != 0 || objects.Length != 0) Notify();
    }

    private bool CanWriteRoomMessage(WriteMessage message, Guid owner)
    {
        if (message.Key == RoomFactions.Key)
            return pairing is { NetworkRoom: true } room && owner == Guid.Empty &&
                message.Type == "project_upsert" && message.ExpectedRevision is >= 0 &&
                RoomFactions.TryRead(message.Payload, out var assignments) &&
                assignments.Keys.All(room.IsJoinedMember);
        if (RoomSkyMode.IsKey(message.Key))
            return pairing?.NetworkRoom == true && message.Type == "project_upsert" && message.ExpectedRevision is >= 0 &&
                !message.PlacementDeleted && RoomSkyMode.TryRead(message.Key!, message.Payload, out _);
        if (TransportSocket.IsSceneObjectTrack(message.Key))
            return pairing?.NetworkRoom == true && message.Type is ("project_upsert" or "project_remove") &&
                message.ExpectedRevision.HasValue && objectOwners.TryGetValue("object:live-" + message.Key!.Substring(5, 32), out var builder) &&
                builder == owner;
        var actor = message.Key is { } key ? actors.GetValueOrDefault(key) : null;
        if (pairing?.NetworkRoom == true)
        {
            if (message.Type == "actor_profile" && owner != Guid.Empty && IsDutyEnvironmentProfile(message.Payload)) return false;
            if (message.Type == "heartbeat") return true;
            if (message.Type == "actor_patch") return actor != null;
            if (message.Type == "actor_remove") return actor?.Owner == owner;
            if (message.Type == "event") return message.Key == "actor:cue" && OwnsCue(message.Payload, owner);
            if (message.Type is "actor_profile" or "actor_state" && message.Key is { } roleKey)
                return actor == null ? message.Type == "actor_profile" : ActorController(roleKey, actor) == owner;
            if (message.Type == "project_upsert" && TryLiveObjectChannel(message.Key, out var entity))
                return message.ExpectedRevision.HasValue && objectOwners.ContainsKey(entity) && ValidLiveChannel(message);
            if (message.Type is "project_upsert" or "project_remove" && IsObjectKey(message.Key))
                return message.ExpectedRevision.HasValue &&
                    (objectOwners.TryGetValue(message.Key!, out var objectOwner) ? objectOwner == owner :
                     message.Type == "project_upsert" && !project.ContainsKey(message.Key!));
            return message.Type is "actor_track_upsert" or "actor_track_remove" or TimelineKeyframeDelta.WriteType &&
                TransportSocket.TryActorTrackKey(message.Key, out string role) &&
                actors.GetValueOrDefault(role)?.Owner == owner && message.ExpectedRevision.HasValue;
        }
        return message.Type switch
        {
            "actor_profile" => actor is null || actor.Owner == owner,
            "actor_state" or "actor_remove" => actor?.Owner == owner,
            "actor_track_upsert" or "actor_track_remove" or TimelineKeyframeDelta.WriteType => TransportSocket.TryActorTrackKey(message.Key, out string role) &&
                actors.GetValueOrDefault(role)?.Owner == owner && message.ExpectedRevision.HasValue,
            "project_upsert" or "project_remove" => owner == Guid.Empty && !TransportSocket.IsActorTrackKey(message.Key),
            "event" when message.Key == "actor:cue" => OwnsCue(message.Payload, owner),
            "heartbeat" => true,
            "profile" or "state" => false,
            _ => owner == Guid.Empty
        };
    }

    private bool OwnsCue(JsonElement payload, Guid owner) => payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("roleId", out var role) && role.ValueKind == JsonValueKind.String &&
        role.TryGetGuid(out var id) && actors.TryGetValue(id.ToString("N"), out var actor) &&
        (pairing?.NetworkRoom == true ? ActorController(id.ToString("N"), actor) : actor.Owner) == owner &&
        payload.TryGetProperty("profileRevision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
        revision.TryGetInt64(out long value) && value == actor.Profile.Revision;
}
