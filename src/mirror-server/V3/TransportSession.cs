using System.Text.Json;
using System.Threading.Channels;
using System.Security.Cryptography;

namespace TimelineRecorder.Mirror.V3;

internal sealed record DeliveryBatch(bool Ended, bool Snapshot, long Revision, Delivery[] Changes, Delivery[] States);

internal sealed partial class TransportSession(RoomPairing? pairing)
{
    private const int MaxActors = 16;
    private const int MaxTrackCount = 512;
    private const int MaxCachedBytes = 1024 * 1024;
    private const int MaxJournalBytes = 256 * 1024;
    private const int MaxJournalEntries = 256;
    private const int MaxBatchChanges = 32;
    private const int MaxEditors = 8;
    private const int MaxVersionedKeys = 1024;

    private readonly object gate = new();
    private readonly Dictionary<string, (Delivery Item, int Bytes)> project = new(StringComparer.Ordinal);
    private readonly Queue<(Delivery Item, int Bytes)> journal = new();
    private readonly HashSet<Subscription> subscribers = [];
    private readonly Dictionary<string, ActorStream> actors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> projectVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EditorGrant> editors = new(StringComparer.Ordinal);
    private sealed record ActorStream(Delivery Profile, Guid Owner, Delivery? State = null);
    internal sealed class Subscription(IReadOnlySet<string>? roles, Guid? memberId, string? credential,
        IReadOnlyDictionary<string, long>? grants, long floor, bool actorTracks = false, bool largeTimelineTracks = false,
        bool actorInviteOnly = false)
    {
        private IReadOnlySet<string>? activeRoles = roles;
        private readonly Dictionary<string, long> removals = new(StringComparer.Ordinal);
        internal IReadOnlySet<string>? Roles => Volatile.Read(ref activeRoles);
        internal Guid? MemberId { get; } = memberId;
        internal Guid? Id { get; } = memberId.HasValue ? Guid.NewGuid() : null;
        internal string? Credential { get; } = credential;
        internal IReadOnlyDictionary<string, long>? Grants { get; } = grants;
        internal bool ActorTracks { get; } = actorTracks;
        internal bool LargeTimelineTracks { get; } = largeTimelineTracks;
        internal Dictionary<string, long> PendingFollows { get; } = new(StringComparer.Ordinal);
        internal long Floor { get; } = floor;
        internal CancellationTokenSource Revoked { get; } = new();
        internal Channel<bool> Wake { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        internal void RemoveRole(string key, long revision)
        {
            PendingFollows.Remove(key);
            if (Roles is not { } current || !current.Contains(key)) return;
            var remaining = new HashSet<string>(current, StringComparer.Ordinal);
            remaining.Remove(key);
            removals[key] = revision;
            Volatile.Write(ref activeRoles, remaining);
        }

        internal bool IncludesChange(Delivery item) =>
            Grants is not null && item.Type == "actor_remove"
                ? removals.TryGetValue(item.Key!, out long revision) && revision == item.Revision
                : CanSee(item);

        // An already read batch can be in flight when access changes.
        internal bool CanSend(Delivery item) => Grants is null || item.Type == "actor_remove" || CanSee(item);

        private bool CanSee(Delivery item)
        {
            if (actorInviteOnly && item.Type is not ("actor_profile" or "actor_state" or "actor_remove") &&
                !(item.Type == "event" && item.Key == "actor:cue")) return false;
            return Grants is not null && item.Type is ("project_upsert" or "project_remove" or "follow_track") &&
                TransportSocket.IsActorTrackKey(item.Key)
                ? ActorTracks && TransportSocket.TryActorTrackKey(item.Key, out string role) && Roles!.Contains(role)
                : IsVisible(item, Roles);
        }

        internal void ForgetRemovals(long? deliveredThrough)
        {
            if (removals.Count == 0) return;
            foreach (string key in removals.Where(entry => entry.Value <= deliveredThrough).Select(entry => entry.Key).ToArray())
                removals.Remove(key);
        }

        internal void AddRoles(IEnumerable<string> keys)
        {
            var next = new HashSet<string>(Roles!, StringComparer.Ordinal);
            next.UnionWith(keys);
            Volatile.Write(ref activeRoles, next);
        }
    }
    internal sealed class EditorGrant
    {
        internal readonly CancellationTokenSource Revoked = new();
        internal bool Attached;
        internal WriteMessage? LastWrite;
        internal WriteReceipt? LastReceipt;
    }
    private Delivery? profile;
    private Delivery? state;
    private int cachedBytes;
    private int journalBytes;
    private long revision;
    private long deliverySequence;
    private bool ended;
    internal bool RequiresPairing => pairing is not null;
    internal Guid? RoomId { get; } = pairing is null ? null : Guid.NewGuid();

    internal volatile bool HostOnline = true;
    private readonly Dictionary<string, Guid> controllers = new(StringComparer.Ordinal);

    private PairingReply NetworkCommand(PairingCommand command)
    {
        if (command.Type == "network_open")
            return pairing!.IsJoined(Guid.Empty, command.Credential)
                ? new(true, RoleCode: pairing.OpenNetworkRoom(), ShortCode: pairing.ShortCode) : RoomPairing.Denied;
        if (pairing?.NetworkRoom != true) return RoomPairing.Denied;
        if (command.Type == "network_join") return new(pairing.AdmitViewer(command, memberPublishers.ContainsKey));
        if (!pairing.IsJoined(command.MemberId, command.Credential)) return RoomPairing.Denied;
        if (command.Type == "network_roster")
        {
            var roles = actors.Select(entry => new NetworkRole(Guid.ParseExact(entry.Key, "N"),
                entry.Value.Profile.Payload.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() ?? entry.Key : entry.Key,
                ActorController(entry.Key, entry.Value)) { Owner = entry.Value.Owner }).ToArray();
            pairing.GrantViewing(command.MemberId, roles.Select(role => role.Id), revision);
            return new(true, Roster: new(pairing.NetworkMembers(id => id == Guid.Empty ? HostOnline :
                memberPublishers.GetValueOrDefault(id)?.Attached == true), roles));
        }
        var key = command.RoleId.ToString("N");
        if (command.Type != "network_control" || command.MemberId != Guid.Empty ||
            !actors.TryGetValue(key, out var actor) || actor.Owner != command.MemberId || command.TargetMemberId is not { } target ||
            target != Guid.Empty && memberPublishers.GetValueOrDefault(target)?.Attached != true) return RoomPairing.Denied;
        controllers[key] = target;
        return new(true);
    }

    internal bool AdmitShortCode(PairingCommand command)
    {
        lock (gate) return !ended && pairing?.AdmitViewer(command, memberPublishers.ContainsKey) == true;
    }

    internal PairingReply Pair(PairingCommand command)
    {
        lock (gate)
        {
            if (ended || pairing is null) return RoomPairing.Denied;
            if (command.Type?.StartsWith("network_", StringComparison.Ordinal) == true) return NetworkCommand(command);
            if (pairing.NetworkRoom && command.Type is not ("follow_roles" or "follow_approved" or "leave" or "status"))
                return RoomPairing.Denied;
            if (command.Type is "follow_roles" or "follow_approved") return QueueFollow(command);
            if (command.Type is "edit_access" or "edit_status" or "edit_unlock") return ManageRoomEditing(command);
            var result = pairing.Execute(command, role => actors.GetValueOrDefault(role.ToString("N"))?.Owner, revision,
                out var revokedMember);
            bool membershipRemoved = command.Type == "leave" || (command.Type == "join_decision" && !command.Allow);
            if (result.Accepted && membershipRemoved)
            {
                foreach (var subscriber in subscribers)
                    if (subscriber.MemberId == command.MemberId) subscriber.Revoked.Cancel();
                if (memberPublishers.TryGetValue(command.MemberId, out var publisher))
                    RemoveMemberPublisher(publisher);
                RevokeMemberEditor(command.MemberId);
            }
            if (revokedMember is { } member)
            {
                string key = command.RoleId.ToString("N");
                ++revision;
                foreach (var subscriber in subscribers)
                    if (subscriber.MemberId == member) subscriber.RemoveRole(key, revision);
                AppendJournal(new Delivery("actor_remove", revision, Key: key), 0);
                Notify();
            }
            return result;
        }
    }

    internal long LastSequence
    {
        get { lock (gate) return hostPublisher.LastSequence; }
    }

    internal WriteReceipt Write(WriteMessage message, Publisher? member = null)
    {
        lock (gate)
        {
            if (ended || (member is not null && !member.Attached))
                return Reject(message, "Publisher session unavailable");
            var publisher = member ?? hostPublisher;
            if (message.Sequence <= 0 || message.Sequence < publisher.LastSequence)
                return Reject(message, "Sequence is behind current publisher");
            if (publisher.LastReceipt is { } previous && message.Sequence == previous.Sequence)
                return publisher.LastWrite is { } original && SameWrite(original, message) ? previous
                    : Reject(message, "Sequence was used for a different message");

            int payloadBytes = TransportSocket.PayloadBytes(message.Payload);
            if (pairing is not null && !CanWriteRoomMessage(message, publisher.Owner))
                return Reject(message, "Publisher does not own that actor or permission");
            if (message.Type == "actor_patch") return PatchActorRoot(message, publisher);
            if (message.Type is "editor_invite" or "editor_revoke")
                return ChangeEditors(message, payloadBytes);
            if (HasConflictingObjectLease(message, hostEditor))
                return Reject(message, "Object is locked by another editor", EntryRevision(message));
            var reason = Validate(message, payloadBytes);
            if (reason is not null) return Reject(message, reason, EntryRevision(message));

            long? delivery = message.Type == "heartbeat" ? null :
                pairing is null ? message.Sequence : ++deliverySequence;
            if (message.Type is "state" or "actor_state")
            {
                var sample = new Delivery(message.Type, revision, delivery!.Value, message.Key, message.Payload,
                    ProfileRevision: message.ProfileRevision);
                if (message.Key is { } role)
                {
                    var actor = actors[role];
                    actors[role] = actor with { State = sample with
                        { Payload = ObserveActorRoot(role, actor, message.Payload, sample.Sequence) } };
                }
                else state = sample;
            }
            else if (message.Type != "heartbeat")
            {
                long? expires = message.LifetimeMs is { } ttl
                    ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ttl
                    : null;
                var entry = new Delivery(ProjectDeliveryType(message.Type), ++revision, delivery!.Value, message.Key,
                    message.Payload, ExpiresAtUnixMs: expires,
                    ActorOwnerId: pairing is not null && message.Type == "actor_profile"
                        ? actors.GetValueOrDefault(message.Key!)?.Owner ?? publisher.Owner : null);
                Commit(entry, payloadBytes, entry.ActorOwnerId ?? publisher.Owner);
            }

            publisher.LastWrite = message;
            publisher.LastReceipt = new WriteReceipt("ack", message.Sequence, revision, ProjectRevision: EntryRevision(message),
                DeliverySequence: delivery == message.Sequence ? null : delivery);
            if (message.Type != "heartbeat") Notify(message.Type == "actor_state" ? message.Key : null);
            return publisher.LastReceipt;
        }
    }

    private string? Validate(WriteMessage msg, int bytes)
    {
        if (msg.ExpectedRevision is not null &&
            (ProjectDeliveryType(msg.Type) is not ("project_upsert" or "project_remove") || EntryRevision(msg) != msg.ExpectedRevision))
            return "Project entry changed";
        bool hasObject = msg.Payload.ValueKind == JsonValueKind.Object;
        bool validKey = ValidKey(msg.Key);
        bool packedTrack = TransportSocket.IsTimelineKey(msg.Key) && TimelineTrackEnvelope.IsPacked(msg.Payload);
        if (packedTrack && (pairing is null || msg.ExpectedRevision is null || TimelineTrackEnvelope.Read(msg.Payload) is null))
            return "Invalid large timeline track";
        if (pairing is null && msg.Type is ("actor_track_upsert" or "actor_track_remove")) return "Actor tracks require a room";
        return ProjectDeliveryType(msg.Type) switch
        {
            "state" when hasObject && bytes <= 40 * 1024 && msg.Key is null && msg.LifetimeMs is null
                && msg.ProfileRevision == (profile?.Revision ?? 0) => null,
            "profile" when hasObject && bytes <= 48 * 1024 && msg.Key is null
                && msg.ProfileRevision is null && msg.LifetimeMs is null => null,
            "actor_profile" when hasObject && bytes <= 48 * 1024 && TransportSocket.TryActorKey(msg.Key, out _)
                && RoleMatches(msg) && msg.ProfileRevision is null && msg.LifetimeMs is null =>
                actors.ContainsKey(msg.Key!) || actors.Count < MaxActors ? null : "Actor limit reached",
            "actor_state" when hasObject && bytes <= 40 * 1024 && msg.Key is { } role
                && actors.TryGetValue(role, out var actor) && msg.ProfileRevision == actor.Profile.Revision
                && RoleMatches(msg) && msg.LifetimeMs is null => null,
            "actor_remove" when bytes == 0 && msg.Key is { } role && actors.ContainsKey(role)
                && msg.ProfileRevision is null && msg.LifetimeMs is null => null,
            "event" when hasObject && bytes <= 4 * 1024 && validKey && msg.LifetimeMs is >= 50 and <= 30_000
                && msg.ProfileRevision is null => null,
            "project_upsert" when hasObject && (bytes <= 48 * 1024 || packedTrack) && validKey && msg.ProfileRevision is null
                && msg.LifetimeMs is null => CanCache(msg.Key!, bytes) && CanVersion(msg.Key!) ? null : "Project cache limit reached",
            "project_remove" when bytes == 0 && validKey && msg.ProfileRevision is null && msg.LifetimeMs is null =>
                CanVersion(msg.Key!) ? null : "Project version limit reached",
            "heartbeat" when bytes == 0 && msg.Key is null && msg.ProfileRevision is null && msg.LifetimeMs is null => null,
            _ => "Invalid message shape or profile revision"
        };
    }

    private static bool SameWrite(WriteMessage first, WriteMessage second) =>
        first.Type == second.Type && first.Key == second.Key && first.ProfileRevision == second.ProfileRevision &&
        first.LifetimeMs == second.LifetimeMs && first.ExpectedRevision == second.ExpectedRevision &&
        first.Payload.ValueKind == second.Payload.ValueKind &&
        (first.Payload.ValueKind == JsonValueKind.Undefined || JsonElement.DeepEquals(first.Payload, second.Payload));

    private static bool RoleMatches(WriteMessage message) =>
        message.Payload.TryGetProperty("roleId", out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetGuid(out var role) && role.ToString("N") == message.Key;

    private static bool ValidKey(string? key)
    {
        if (key is null || key.Length is < 1 or > 96) return false;
        foreach (char c in key)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':')) return false;
        return true;
    }

    private bool CanCache(string key, int bytes) =>
        (project.TryGetValue(key, out var old) || project.Count < MaxTrackCount) &&
        cachedBytes - old.Bytes + bytes <= MaxCachedBytes;

    private WriteReceipt Reject(WriteMessage message, string reason, long? entryRevision = null) =>
        new("rejected", message.Sequence, revision, reason, entryRevision);

    private static bool IsVersioned(string key) => !key.StartsWith("workspace:", StringComparison.Ordinal);

    private static string ProjectDeliveryType(string type) => type switch
    {
        "actor_track_upsert" => "project_upsert",
        "actor_track_remove" => "project_remove",
        _ => type
    };

    private bool CanVersion(string key) =>
        !IsVersioned(key) || projectVersions.ContainsKey(key) || projectVersions.Count < MaxVersionedKeys;

    private long? EntryRevision(WriteMessage message) =>
        ProjectDeliveryType(message.Type) is ("project_upsert" or "project_remove") && message.Key is { } key && IsVersioned(key)
            ? projectVersions.GetValueOrDefault(key)
            : null;

    private WriteReceipt ChangeEditors(WriteMessage message, int bytes)
    {
        if (pairing is not null) return Reject(message, "Use room member editing permissions");
        if (bytes != 0 || message.ProfileRevision is not null || message.LifetimeMs is not null || message.ExpectedRevision is not null)
            return Reject(message, "Invalid editor authorization");
        string? token = null;
        if (message.Type == "editor_invite")
        {
            if (message.Key is not null || editors.Count >= MaxEditors)
                return Reject(message, "Editor limit reached or invalid invitation");
            do { token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); }
            while (!editors.TryAdd(token, new EditorGrant()));
        }
        else
        {
            if (message.Key is not { } old || !editors.Remove(old, out var grant))
                return Reject(message, "Editor credential unavailable");
            grant.Revoked.Cancel();
        }
        hostPublisher.LastWrite = message;
        hostPublisher.LastReceipt = new WriteReceipt("ack", message.Sequence, revision, EditorToken: token);
        return hostPublisher.LastReceipt;
    }

    internal EditorGrant? AttachEditor(OpenSession hello)
    {
        lock (gate)
        {
            if (ended) return null;
            var grant = pairing is null
                ? hello.EditorToken is { } token ? editors.GetValueOrDefault(token) : null
                : hello.MemberId is { } id && pairing.IsJoined(id, hello.MemberToken) ? RoomEditor(id) : null;
            if (grant is null || grant.Attached) return null;
            grant.Attached = true;
            return grant;
        }
    }

    internal void DetachEditor(EditorGrant grant)
    {
        lock (gate)
        {
            grant.Attached = false;
            ReleaseObjectLeases(grant);
        }
    }

    internal WriteReceipt Edit(WriteMessage message, EditorGrant grant)
    {
        lock (gate)
        {
            if (ended || grant.Revoked.IsCancellationRequested || !grant.Attached)
                return Reject(message, "Editor credential unavailable");
            if (message.Sequence <= 0 || message.Sequence < grant.LastReceipt?.Sequence)
                return Reject(message, "Sequence is behind current editor");
            if (message.Type is ("actor_track_upsert" or "actor_track_remove") ||
                pairing is not null && TransportSocket.IsActorTrackKey(message.Key))
                return Reject(message, "Actor tracks require the role publisher");
            if (grant.LastReceipt is { } last && message.Sequence == last.Sequence)
                return grant.LastWrite is { } old && SameWrite(old, message)
                    ? last : Reject(message, "Sequence was used for a different edit");

            if (pairing is not null && message.Type is ("object_lock" or "object_renew" or "object_unlock"))
                return ChangeObjectLease(message, grant);
            long? current = EntryRevision(message);
            if (current is null || message.ExpectedRevision is null or < 0)
                return Reject(message, "Editor must supply a versioned project entry and its expected revision");
            if (HasConflictingObjectLease(message, grant))
                return Reject(message, "Object is locked by another editor", current);
            int bytes = TransportSocket.PayloadBytes(message.Payload);
            var reason = Validate(message, bytes);
            if (reason is not null) return Reject(message, reason, current);

            Commit(new Delivery(message.Type, ++revision, message.Sequence, message.Key, message.Payload), bytes);
            grant.LastWrite = message;
            grant.LastReceipt = new WriteReceipt("ack", message.Sequence, revision, ProjectRevision: revision);
            Notify();
            return grant.LastReceipt;
        }
    }

    private void Commit(Delivery entry, int bytes, Guid owner = default)
    {
        switch (entry.Type)
        {
            case "profile":
                profile = entry;
                // Any state from the old model must wait for a fresh sample.
                state = null;
                break;
            case "actor_profile":
                actors[entry.Key!] = new ActorStream(entry, owner);
                break;
            case "actor_remove":
                actors.Remove(entry.Key!);
                liveActorRoots.Remove(entry.Key!);
                controllers.Remove(entry.Key!);
                if (pairing is not null)
                {
                    foreach (var key in ActorTrackKeys(entry.Key!))
                    {
                        if (project.Remove(key, out var track)) cachedBytes -= track.Bytes;
                        projectVersions.Remove(key);
                    }
                    pairing.RemoveRole(Guid.ParseExact(entry.Key!, "N"));
                    foreach (var subscriber in subscribers)
                        subscriber.RemoveRole(entry.Key!, entry.Revision);
                }
                break;
            case "project_upsert":
                if (pairing?.NetworkRoom == true && IsObjectKey(entry.Key)) objectOwners.TryAdd(entry.Key!, owner);
                if (project.TryGetValue(entry.Key!, out var old)) cachedBytes -= old.Bytes;
                project[entry.Key!] = (entry, bytes);
                cachedBytes += bytes;
                if (IsVersioned(entry.Key!)) projectVersions[entry.Key!] = entry.Revision;
                break;
            case "project_remove":
                if (objectOwners.Remove(entry.Key!) && entry.Key!.StartsWith("object:live-", StringComparison.Ordinal))
                {
                    var prefix = "live:" + entry.Key[12..] + ":";
                    foreach (var channel in project.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    {
                        if (project.Remove(channel, out var removedChannel)) cachedBytes -= removedChannel.Bytes;
                        projectVersions.Remove(channel);
                    }
                }
                if (project.Remove(entry.Key!, out var removed)) cachedBytes -= removed.Bytes;
                objectLeases.Remove(entry.Key!);
                if (IsVersioned(entry.Key!)) projectVersions[entry.Key!] = entry.Revision;
                break;
        }

        AppendJournal(entry, bytes);
    }

    private void AppendJournal(Delivery entry, int bytes)
    {
        journal.Enqueue((entry, bytes));
        journalBytes += bytes;
        while (journal.Count > MaxJournalEntries || journalBytes > MaxJournalBytes)
            journalBytes -= journal.Dequeue().Bytes;
    }

    internal Subscription? Subscribe(IReadOnlySet<string>? roles, int capacity, Guid? memberId, string? credential,
        IReadOnlyDictionary<string, long>? previousGrants, bool actorTracks, bool largeTimelineTracks)
    {
        lock (gate)
        {
            if (ended || subscribers.Count >= capacity) return null;
            Subscription subscriber;
            if (pairing is null)
            {
                if (memberId is not null) return null;
                subscriber = new Subscription(roles, null, null, null, 0);
            }
            else
            {
                if (memberId is not { } id || pairing.SelectGrants(id, credential, roles, previousGrants) is not { } selection)
                    return null;
                bool actorInviteOnly = pairing.IsActorInviteOnly(id) && !pairing.NetworkRoom;
                subscriber = new Subscription(selection.Grants.Keys.ToHashSet(StringComparer.Ordinal), id, credential, selection.Grants,
                    selection.Floor, actorTracks && !actorInviteOnly, largeTimelineTracks && !actorInviteOnly, actorInviteOnly);
            }
            subscribers.Add(subscriber);
            return subscriber;
        }
    }

    internal void Unsubscribe(Subscription subscriber)
    {
        lock (gate)
        {
            subscribers.Remove(subscriber);
            subscriber.Wake.Writer.TryComplete();
            subscriber.Revoked.Dispose();
        }
    }

    internal DeliveryBatch Read(long? afterRevision, IReadOnlyDictionary<string, long> afterStates, Subscription subscriber)
    {
        lock (gate)
        {
            if (ended || subscriber.Revoked.IsCancellationRequested)
                return new(true, false, revision, [], []);
            subscriber.ForgetRemovals(afterRevision);
            var roles = subscriber.Roles;
            long earliest = journal.TryPeek(out var oldest) ? oldest.Item.Revision : revision + 1;
            if (afterRevision is null || afterRevision < Math.Max(earliest - 1, subscriber.Floor) || afterRevision > revision)
            {
                var all = project.Values.Select(value => value.Item).Where(subscriber.CanSend).OrderBy(item => item.Revision).ToList();
                if (profile is not null && subscriber.CanSend(profile)) all.Insert(0, profile);
                all.AddRange(actors.Values.Select(actor => actor.Profile).Where(item => IsVisible(item, roles)));
                return new(false, true, revision, all.ToArray(), States(revision, null, subscriber));
            }

            var changes = journal.Where(item => item.Item.Revision > afterRevision)
                .Take(MaxBatchChanges).Select(item => item.Item).ToArray();
            long watermark = changes.Length == 0 ? afterRevision.Value : changes[^1].Revision;
            return new(false, false, watermark, changes.Where(subscriber.IncludesChange).ToArray(),
                States(watermark, afterStates, subscriber));
        }
    }

    private static IEnumerable<string> ActorTrackKeys(string role)
    {
        yield return TransportSocket.ActorTrackPrefix + role + ":root";
        yield return TransportSocket.ActorTrackPrefix + role + ":animation";
    }

    private Delivery[] States(long watermark, IReadOnlyDictionary<string, long>? afterStates, Subscription subscriber) =>
        actors.Values.Select(actor => actor.State).Append(state).OfType<Delivery>()
            .Where(frame => frame.Sequence > (afterStates?.GetValueOrDefault(frame.Key ?? "") ?? 0) &&
                frame.Revision <= watermark && subscriber.IncludesChange(frame))
            .OrderBy(frame => frame.Sequence).ToArray();

    private static bool IsVisible(Delivery item, IReadOnlySet<string>? roles)
    {
        if (roles is null) return true;
        if (item.Type is "actor_profile" or "actor_state" or "actor_remove")
            return roles.Contains(item.Key!);
        return item.Type != "event" || item.Key != "actor:cue" ||
            item.Payload.TryGetProperty("roleId", out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetGuid(out var role) && roles.Contains(role.ToString("N"));
    }

    internal void End()
    {
        lock (gate)
        {
            ended = true;
            profile = null;
            state = null;
            hostPublisher.LastWrite = null;
            hostPublisher.LastReceipt = null;
            foreach (var publisher in memberPublishers.Values)
            {
                publisher.Attached = false;
                publisher.Revoked.Cancel();
            }
            memberPublishers.Clear();
            project.Clear();
            journal.Clear();
            actors.Clear();
            projectVersions.Clear();
            foreach (var editor in editors.Values) editor.Revoked.Cancel();
            editors.Clear();
            hostEditor.Revoked.Cancel();
            foreach (var editor in memberEditors.Values) editor.Revoked.Cancel();
            memberEditors.Clear();
            objectLeases.Clear();
            foreach (var subscriber in subscribers) subscriber.Wake.Writer.TryComplete();
            subscribers.Clear();
        }
    }

    private void Notify(string? actor = null)
    {
        foreach (var subscriber in subscribers)
            if (actor is null || subscriber.Roles is null || subscriber.Roles.Contains(actor))
                subscriber.Wake.Writer.TryWrite(true);
    }
}
