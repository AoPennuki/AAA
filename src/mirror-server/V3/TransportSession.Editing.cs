using System.Diagnostics;

namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    private static readonly TimeSpan ObjectLeaseDuration = TimeSpan.FromSeconds(5);
    private sealed record ObjectLease(EditorGrant Holder, long StartedAt, long ExpiresAtUnixMs);
    private readonly EditorGrant hostEditor = new();
    private readonly Dictionary<Guid, EditorGrant> memberEditors = [];
    private readonly Dictionary<string, ObjectLease> objectLeases = new(StringComparer.Ordinal);

    private EditorGrant? RoomEditor(Guid id) => id == Guid.Empty ? hostEditor : memberEditors.GetValueOrDefault(id);

    private PairingReply ManageRoomEditing(PairingCommand command)
    {
        if (command.Type == "edit_status")
            return new PairingReply(pairing!.IsJoined(command.MemberId, command.Credential) && RoomEditor(command.MemberId) is not null);
        if (!pairing!.IsJoined(Guid.Empty, command.Credential)) return RoomPairing.Denied;
        if (command.Type == "edit_unlock")
            return new PairingReply(IsObjectKey(command.Text) && GetActiveLease(command.Text!) is not null &&
                objectLeases.Remove(command.Text!));
        if (!pairing.IsApprovedMember(command.MemberId)) return RoomPairing.Denied;
        if (!command.Allow)
        {
            RevokeMemberEditor(command.MemberId);
            return new PairingReply(true);
        }
        if (memberEditors.ContainsKey(command.MemberId)) return new PairingReply(true);
        if (memberEditors.Count >= MaxEditors) return RoomPairing.Denied;
        memberEditors.Add(command.MemberId, new EditorGrant());
        return new PairingReply(true);
    }

    private void RevokeMemberEditor(Guid member)
    {
        if (!memberEditors.Remove(member, out var grant)) return;
        ReleaseObjectLeases(grant);
        grant.Revoked.Cancel();
    }

    private bool HasConflictingObjectLease(WriteMessage message, EditorGrant grant) =>
        pairing is not null && message.Type is ("project_upsert" or "project_remove") &&
        IsObjectKey(message.Key) && GetActiveLease(message.Key!) is { } lease && lease.Holder != grant;

    private WriteReceipt ChangeObjectLease(WriteMessage message, EditorGrant grant)
    {
        if (!IsObjectKey(message.Key) || message.ExpectedRevision is not null || message.LifetimeMs is not null ||
            message.ProfileRevision is not null || TransportSocket.PayloadBytes(message.Payload) != 0)
            return Reject(message, "Invalid object lease request");
        string key = message.Key!;
        long objectRevision = projectVersions.GetValueOrDefault(key);
        if (!project.ContainsKey(key)) return Reject(message, "Object is unavailable", objectRevision);
        var lease = GetActiveLease(key);
        if (lease is not null && lease.Holder != grant) return Reject(message, "Object is locked by another editor", objectRevision);
        if (lease is null && message.Type != "object_lock") return Reject(message, "Object lease has ended", objectRevision);

        if (message.Type == "object_unlock")
        {
            objectLeases.Remove(key);
            lease = null;
        }
        else if (lease is null || message.Type == "object_renew")
        {
            lease = new(grant, Stopwatch.GetTimestamp(), (DateTimeOffset.UtcNow + ObjectLeaseDuration).ToUnixTimeMilliseconds());
            objectLeases[key] = lease;
        }

        grant.LastWrite = message;
        grant.LastReceipt = new WriteReceipt("ack", message.Sequence, revision, ProjectRevision: objectRevision,
            LeaseExpiresAtUnixMs: lease?.ExpiresAtUnixMs);
        return grant.LastReceipt;
    }

    private ObjectLease? GetActiveLease(string key)
    {
        if (!objectLeases.TryGetValue(key, out var lease)) return null;
        if (Stopwatch.GetElapsedTime(lease.StartedAt) < ObjectLeaseDuration) return lease;
        objectLeases.Remove(key);
        return null;
    }

    private void ReleaseObjectLeases(EditorGrant grant)
    {
        foreach (var key in objectLeases.Where(entry => entry.Value.Holder == grant).Select(entry => entry.Key).ToArray())
            objectLeases.Remove(key);
    }

    private static bool IsObjectKey(string? key) =>
        key is { Length: > 7 } && key.StartsWith("object:", StringComparison.Ordinal) && ValidKey(key);
}
