using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed record MirrorProfile(long Revision, JsonElement Data)
{
    public Guid? OwnerId { get; init; }
    public long? GrantId { get; init; }
}
public sealed record MirrorState(long Sequence, long ProfileRevision, JsonElement Data)
{
    internal long? RelayAcceptedAtMs { get; init; }
    internal double? ReceivedAtMs { get; init; }
}
public sealed record MirrorActorStream(MirrorProfile Profile, MirrorState? State = null);
public sealed record MirrorEvent(long Revision, string Key, DateTimeOffset ExpiresAt, JsonElement Data)
{
    internal bool RequiresApplicationAck { get; init; }
}

public sealed record MirrorReplicaView(long? Revision, MirrorProfile? Profile,
    IReadOnlyDictionary<string, JsonElement> Project, MirrorState? State)
{
    internal ImmutableDictionary<Guid, long> RemovedPlacements { get; init; } = ImmutableDictionary<Guid, long>.Empty;
    internal ImmutableHashSet<Guid> RetainedPlacements { get; init; } = ImmutableHashSet<Guid>.Empty;
    public IReadOnlyDictionary<Guid, MirrorActorStream> Actors { get; init; } =
        new ReadOnlyDictionary<Guid, MirrorActorStream>(new Dictionary<Guid, MirrorActorStream>());
    public IReadOnlyDictionary<string, long> ProjectRevisions { get; init; } =
        new ReadOnlyDictionary<string, long>(new Dictionary<string, long>());
}

public sealed record MirrorUpdate(MirrorReplicaView View, IReadOnlyList<MirrorEvent> Events)
{
    internal IReadOnlyDictionary<Guid, Guid> DeletedActors { get; init; } = ImmutableDictionary<Guid, Guid>.Empty;
    internal bool ReplacesSnapshot { get; init; }
    internal bool ResumedConnection { get; init; }
}

public sealed class MirrorReplica
{
    private readonly object gate = new();
    internal WireTraffic Traffic { get; } = new();
    internal Guid CueReaderId { get; } = Guid.NewGuid();
    private MirrorReplicaView view = new(null, null,
        new ReadOnlyDictionary<string, JsonElement>(new Dictionary<string, JsonElement>()), null);
    private string? sessionIdentity;
    private IReadOnlyDictionary<string, long>? roomGrants;
    private Guid? roomId;
    private Guid? roomSubscriptionId;
    private bool attached;

    public MirrorReplicaView Current => Volatile.Read(ref view);
    internal Guid? RoomId { get { lock (gate) return roomId; } }
    internal Guid? RoomSubscriptionId { get { lock (gate) return roomSubscriptionId; } }
    internal bool IsRoom { get { lock (gate) return roomGrants is not null; } }
    internal long? GetRoomGrant(string role)
    {
        lock (gate) return roomGrants is { } grants && grants.TryGetValue(role, out long grant) ? grant : null;
    }

    internal IReadOnlyDictionary<string, long>? Attach(Uri endpoint, string code, string[]? roles, Guid? member = null)
    {
        lock (gate)
        {
            string identity = endpoint.AbsoluteUri + "#" + code.ToUpperInvariant() +
                (roles is null ? "" : ":" + string.Join(',', roles)) + (member is { } id ? "/" + id.ToString("N") : "");
            if (attached || (sessionIdentity is not null && sessionIdentity != identity))
                throw new InvalidOperationException("A replica belongs to one relay and pairing code.");
            sessionIdentity ??= identity;
            attached = true;
            return roomGrants;
        }
    }

    internal MirrorUpdate? ConfirmRoomGrants(string[] selected, IReadOnlyDictionary<string, long>? grants, Guid? subscriptionId,
        Guid? openedRoom = null)
    {
        lock (gate)
        {
            if (grants is null || openedRoom == Guid.Empty || (roomGrants is not null && roomId != openedRoom) ||
                (roomGrants is null && grants.Count != selected.Length) ||
                grants.Any(entry => entry.Value <= 0 || !selected.Contains(entry.Key, StringComparer.Ordinal) ||
                    (roomGrants is not null && roomGrants[entry.Key] != entry.Value)))
                throw new JsonException("Relay returned an invalid room subscription scope.");
            roomGrants = new ReadOnlyDictionary<string, long>(new Dictionary<string, long>(grants, StringComparer.Ordinal));
            roomId = openedRoom;
            roomSubscriptionId = subscriptionId;
            var current = Current;
            if (current.Actors.Keys.All(role => grants.ContainsKey(role.ToString("N")))) return null;
            var surviving = current.Actors.Where(actor => grants.ContainsKey(actor.Key.ToString("N"))).ToDictionary();
            return Commit(current with
            {
                Actors = new ReadOnlyDictionary<Guid, MirrorActorStream>(surviving),
                Project = KeepTrackScope(current.Project, grants),
                ProjectRevisions = KeepTrackScope(current.ProjectRevisions, grants)
            }, []);
        }
    }

    private static IReadOnlyDictionary<string, T> KeepTrackScope<T>(IReadOnlyDictionary<string, T> entries,
        IReadOnlyDictionary<string, long> grants) =>
        new ReadOnlyDictionary<string, T>(entries.Where(item =>
            !TransportSocket.TryActorTrackKey(item.Key, out string role) || grants.ContainsKey(role))
            .ToDictionary(StringComparer.Ordinal));

    internal void Detach()
    {
        lock (gate)
        {
            attached = false;
            roomSubscriptionId = null;
            if (view.Revision is null && roomGrants is null) sessionIdentity = null;
        }
    }

    internal MirrorUpdate Commit(MirrorReplicaView value, IReadOnlyList<MirrorEvent> events, bool reconcileRoomGrants = false)
    {
        if (reconcileRoomGrants)
        {
            lock (gate)
            {
                if (roomGrants is { } grants && grants.Keys.Any(key => !value.Actors.ContainsKey(Guid.ParseExact(key, "N"))))
                    roomGrants = new ReadOnlyDictionary<string, long>(grants
                        .Where(entry => value.Actors.ContainsKey(Guid.ParseExact(entry.Key, "N"))).ToDictionary(StringComparer.Ordinal));
            }
        }
        Volatile.Write(ref view, value);
        return new MirrorUpdate(value, events);
    }

    internal MirrorUpdate CommitFollow(IReadOnlyDictionary<Guid, MirrorActorStream> baseline,
        IReadOnlyDictionary<string, Delivery> tracks, IReadOnlyDictionary<string, long> grants)
    {
        lock (gate)
        {
            var current = Current;
            if (roomGrants is null || current.Actors.Count + baseline.Count > TransportSocket.MaxActorRecords ||
                baseline.Keys.Any(current.Actors.ContainsKey) || tracks.Keys.Any(current.Project.ContainsKey))
                throw new JsonException("Relay sent an invalid followed role baseline.");
            var actors = new Dictionary<Guid, MirrorActorStream>(current.Actors);
            foreach (var (id, actor) in baseline)
                actors.Add(id, actor with { Profile = actor.Profile with { GrantId = grants[id.ToString("N")] } });
            var nextGrants = new Dictionary<string, long>(roomGrants, StringComparer.Ordinal);
            foreach (var (key, grant) in grants) nextGrants[key] = grant;
            var followed = current with { Actors = new ReadOnlyDictionary<Guid, MirrorActorStream>(actors) };
            if (tracks.Count > 0)
            {
                var project = new Dictionary<string, JsonElement>(current.Project, StringComparer.Ordinal);
                var revisions = new Dictionary<string, long>(current.ProjectRevisions, StringComparer.Ordinal);
                foreach (var (key, track) in tracks)
                {
                    project.Add(key, track.Payload);
                    revisions[key] = track.Revision;
                }
                followed = followed with
                {
                    Project = new ReadOnlyDictionary<string, JsonElement>(project),
                    ProjectRevisions = new ReadOnlyDictionary<string, long>(revisions)
                };
            }
            roomGrants = new ReadOnlyDictionary<string, long>(nextGrants);
            return Commit(followed, []);
        }
    }
}

internal sealed class ReplicaReader(MirrorReplica replica, bool appliedCueAcks = false, bool actorStateDeltas = false, bool actorBoneDeltas = false, bool rootTrackDeltas = false, bool animationTrackDeltas = false, bool cameraTrackDeltas = false, bool sceneAssemblies = false)
{
    private const int MaxBatchItems = TransportSocket.MaxJournalRecords + TransportSocket.MaxActorRecords + 1;
    private const int MaxSnapshotItems = TransportSocket.MaxProjectRecords + TransportSocket.MaxActorRecords + 1;
    private readonly List<Delivery> pending = [];
    private readonly Dictionary<Guid, MirrorActorStream> pendingFollow = [];
    private readonly Dictionary<string, Delivery> pendingFollowTracks = new(StringComparer.Ordinal);
    private long? snapshotRevision;
    private ImmutableDictionary<Guid, long> snapshotRemovals = ImmutableDictionary<Guid, long>.Empty;
    private readonly Dictionary<Guid, MirrorState> actorAnchors = new();

    internal MirrorUpdate? Receive(Delivery message)
    {
        if (message.PlacementDeleted && (!sceneAssemblies || message.Type != "project_remove" || !TransportSocket.TryPlacementKey(message.Key, out _)))
            throw Invalid();
        if (message.RemovedPlacements != null && (!sceneAssemblies || message.Type != "snapshot_begin" ||
            message.RemovedPlacements.Count > TransportSocket.MaxVersionedKeys ||
            message.RemovedPlacements.Any(pair => pair.Key == Guid.Empty || pair.Value <= 0 || pair.Value > message.Revision)))
            throw Invalid();
        if (message.ActorStateBaseSequence != null && (!actorStateDeltas || message.Type != "actor_state"))
            throw Invalid();
        if (message.TimelineBaseRevision is { } basis &&
            (message.Type != "project_upsert" ||
             !(message.Key == CameraKeyframeDelta.Key ? cameraTrackDeltas :
                 TimelineKeyframeDelta.SupportsTrack(message.Key, rootTrackDeltas, animationTrackDeltas)) ||
             snapshotRevision.HasValue || basis <= 0 || basis >= message.Revision))
            throw Invalid();
        var current = replica.Current;
        if (pendingFollow.Count != 0 && message.Type is not ("follow_profile" or "follow_track" or "follow_end"))
            throw Invalid();
        switch (message.Type)
        {
            case "follow_profile":
                if (pending.Count != 0 || snapshotRevision is not null || current.Revision is not { } watermark ||
                    message.Revision <= 0 || message.Revision > watermark || pendingFollow.Count >= TransportSocket.MaxActorRecords ||
                    message.Payload.ValueKind != JsonValueKind.Object || !TransportSocket.TryActorKey(message.Key, out var role) ||
                    !pendingFollow.TryAdd(role, new MirrorActorStream(ReadActorProfile(message))))
                    throw Invalid();
                return null;

            case "follow_end":
                if (message.Revision != current.Revision || pendingFollow.Count == 0 ||
                    message.ActorGrants is not { } grants || grants.Count != pendingFollow.Count ||
                    grants.Any(entry => entry.Value <= 0 || !TransportSocket.TryActorKey(entry.Key, out var id) ||
                        !pendingFollow.ContainsKey(id)))
                    throw Invalid();
                var followed = replica.CommitFollow(pendingFollow, pendingFollowTracks, grants);
                pendingFollow.Clear();
                pendingFollowTracks.Clear();
                return followed;

            case "follow_track":
                if (current.Revision is not { } baseline || message.Revision <= 0 || message.Revision > baseline ||
                    message.Payload.ValueKind != JsonValueKind.Object ||
                    !TransportSocket.TryActorTrackKey(message.Key, out string owner) ||
                    !pendingFollow.ContainsKey(Guid.ParseExact(owner, "N")) ||
                    !pendingFollowTracks.TryAdd(message.Key!, message))
                    throw Invalid();
                return null;

            case "snapshot_begin":
                if (snapshotRevision is not null || pending.Count != 0 || message.Revision < (current.Revision ?? 0))
                    throw Invalid();
                actorAnchors.Clear();
                snapshotRevision = message.Revision;
                snapshotRemovals = message.RemovedPlacements?.ToImmutableDictionary() ?? ImmutableDictionary<Guid, long>.Empty;
                return null;

            case "profile":
            case "actor_profile":
            case "actor_remove":
            case "project_upsert":
            case "project_remove":
            case "event":
                Stage(message, current);
                return null;

            case "snapshot_end":
                if (snapshotRevision != message.Revision) throw Invalid();
                return Commit(message.Revision, current, snapshot: true);

            case "synced":
                if (snapshotRevision is not null || current.Revision is null || message.Revision < current.Revision ||
                    (pending.Count != 0 && pending[^1].Revision > message.Revision))
                    throw Invalid();
                return Commit(message.Revision, current, snapshot: false);

            case "actor_cue":
                if (!appliedCueAcks || snapshotRevision is not null || pending.Count != 0 || current.Revision is not { } through ||
                    message.Revision <= 0 || message.Revision > through || message.Key != MirrorActorPlayback.CueKey ||
                    message.Payload.ValueKind != JsonValueKind.Object || message.ExpiresAtUnixMs is not (>= 0 and <= 253402300799999L))
                    throw Invalid();
                return new MirrorUpdate(current, [new(message.Revision, message.Key,
                    DateTimeOffset.FromUnixTimeMilliseconds(message.ExpiresAtUnixMs.Value), message.Payload)
                    { RequiresApplicationAck = true }]);

            case "state":
            case "actor_state":
                return ReceiveState(message, current);

            default:
                throw Invalid();
        }
    }

    private MirrorUpdate? ReceiveState(Delivery message, MirrorReplicaView current)
    {
        if (snapshotRevision is not null || pending.Count != 0 || current.Revision is null ||
            message.Revision > current.Revision || message.Sequence <= 0 || message.ProfileRevision is not { } required ||
            message.Payload.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var sample = new MirrorState(message.Sequence, required, message.Payload)
        {
            RelayAcceptedAtMs = message.RelayAcceptedAtMs is >= 0 ? message.RelayAcceptedAtMs : null,
            ReceivedAtMs = MirrorMotionBuffer.MonotonicMilliseconds()
        };
        if (message.Type == "actor_state")
        {
            if (!TransportSocket.TryActorKey(message.Key, out var role) ||
                !current.Actors.TryGetValue(role, out var actor) || required != actor.Profile.Revision)
                throw Invalid();
            if (message.ActorStateBaseSequence is { } basis)
            {
                if (actor.State is { } prior && prior.Sequence >= message.Sequence) return DiscardDuplicate();
                int? boneCount = actorBoneDeltas ? BonePacketFormat.ReadProfileCount(actor.Profile.Data) : null;
                if (basis >= message.Sequence || !actorAnchors.TryGetValue(role, out var anchor) ||
                    anchor.Sequence != basis || anchor.ProfileRevision != required ||
                    !ActorStateDelta.TryApply(anchor.Data, sample.Data, out var full, boneCount))
                    throw Invalid();
                sample = sample with { Data = full };
            }
            else if (actorStateDeltas)
            {
                // Reconnect may send a full anchor with the same sequence already in the replica.
                actorAnchors[role] = sample;
            }
            if (actor.State is { } oldActorState && oldActorState.Sequence >= message.Sequence) return DiscardDuplicate();
            var actors = new Dictionary<Guid, MirrorActorStream>(current.Actors) { [role] = actor with { State = sample } };
            return replica.Commit(current with { Actors = new ReadOnlyDictionary<Guid, MirrorActorStream>(actors) }, []);
        }
        if (message.Key is not null || required != (current.Profile?.Revision ?? 0)) throw Invalid();
        if (current.State is { } old && old.Sequence >= message.Sequence) return DiscardDuplicate();
        return replica.Commit(current with { State = sample }, []);
    }

    private MirrorUpdate? DiscardDuplicate()
    {
        replica.Traffic.Duplicate();
        return null;
    }

    private void Stage(Delivery message, MirrorReplicaView current)
    {
        int limit = snapshotRevision.HasValue ? MaxSnapshotItems : MaxBatchItems;
        if (pending.Count >= limit || message.Revision <= 0 ||
            (message.Type is not ("project_remove" or "actor_remove") && message.Payload.ValueKind != JsonValueKind.Object) ||
            (message.Type != "profile" && string.IsNullOrEmpty(message.Key)) ||
            (message.Type is "actor_profile" or "actor_remove" && !TransportSocket.TryActorKey(message.Key, out _)) ||
            (message.Type == "event" && message.ExpiresAtUnixMs is not (>= 0 and <= 253402300799999L)))
            throw Invalid();
        if (message.Type is ("project_upsert" or "project_remove") && replica.IsRoom &&
            TransportSocket.IsActorTrackKey(message.Key) &&
            (!TransportSocket.TryActorTrackKey(message.Key, out string role) || replica.GetRoomGrant(role) is null))
            throw Invalid();

        if (snapshotRevision is { } snapshot)
        {
            if (message.Revision > snapshot || message.Type is not ("profile" or "actor_profile" or "project_upsert"))
                throw Invalid();
        }
        else if (current.Revision is not { } committed ||
            message.Revision <= (pending.Count == 0 ? committed : pending[^1].Revision))
            throw Invalid();

        pending.Add(message);
    }

    private MirrorUpdate Commit(long revision, MirrorReplicaView current, bool snapshot)
    {
        MirrorProfile? profile = snapshot ? null : current.Profile;
        MirrorState? state = snapshot ? null : current.State;
        Dictionary<string, JsonElement>? project = snapshot ? new(StringComparer.Ordinal) : null;
        Dictionary<string, long>? versions = snapshot ? new(StringComparer.Ordinal) : null;
        Dictionary<Guid, MirrorActorStream>? actors = snapshot ? new() : null;
        var removals = snapshot ? snapshotRemovals : current.RemovedPlacements;
        var retained = snapshot ? ImmutableHashSet<Guid>.Empty : current.RetainedPlacements;
        if (snapshot)
            foreach (var (id, version) in removals) versions!["object:live-" + id.ToString("N")] = version;
        List<MirrorEvent> events = [];
        Dictionary<Guid, Guid>? deletedActors = null;

        foreach (var item in pending)
        {
            if (item.PlacementRetained &&
                (!replica.IsRoom || item.Type != "project_upsert" || !TransportSocket.TryPlacementKey(item.Key, out _)))
                throw Invalid();
            switch (item.Type)
            {
                case "profile":
                    if (snapshot && profile is not null) throw Invalid();
                    profile = new MirrorProfile(item.Revision, item.Payload);
                    state = null;
                    break;
                case "actor_profile":
                    var role = Guid.ParseExact(item.Key!, "N");
                    actorAnchors.Remove(role);
                    actors ??= new(current.Actors);
                    if (snapshot && actors.ContainsKey(role)) throw Invalid();
                    var actorProfile = ReadActorProfile(item) with { GrantId = replica.GetRoomGrant(item.Key!) };
                    actors[role] = new MirrorActorStream(actorProfile);
                    if (actorProfile.OwnerId is { } owner && actorProfile.Data.TryGetProperty("deleted", out var flag) &&
                        flag.ValueKind == JsonValueKind.True) (deletedActors ??= [])[role] = owner;
                    else deletedActors?.Remove(role);
                    break;
                case "actor_remove":
                    var removedRole = Guid.ParseExact(item.Key!, "N");
                    actorAnchors.Remove(removedRole);
                    (actors ??= new(current.Actors)).Remove(removedRole);
                    if (replica.IsRoom)
                    {
                        ForgetActorTrack(item.Key!, ":root");
                        ForgetActorTrack(item.Key!, ":animation");
                    }
                    break;
                case "project_upsert":
                    if (TransportSocket.TryPlacementKey(item.Key, out var restored))
                    {
                        removals = removals.Remove(restored);
                        retained = item.PlacementRetained ? retained.Add(restored) : retained.Remove(restored);
                    }
                    project ??= new(current.Project, StringComparer.Ordinal);
                    JsonElement track = item.Payload;
                    if (item.TimelineBaseRevision is { } basis &&
                        ((versions ?? current.ProjectRevisions).GetValueOrDefault(item.Key!) != basis ||
                         !project.TryGetValue(item.Key!, out var previous) ||
                         !TimelineKeyframeDelta.TryApplyTrack(item.Key!, previous, item.Payload, out track)))
                        throw Invalid();
                    project[item.Key!] = track;
                    SetVersion(item);
                    break;
                case "project_remove":
                    if (TransportSocket.TryPlacementKey(item.Key, out var deleted))
                    {
                        retained = retained.Remove(deleted);
                        if (item.PlacementDeleted) removals = removals.SetItem(deleted, item.Revision);
                    }
                    (project ??= new(current.Project, StringComparer.Ordinal)).Remove(item.Key!);
                    if (item.Key!.StartsWith("object:live-", StringComparison.Ordinal) &&
                        TransportSocket.TryActorKey(item.Key[12..], out _))
                    {
                        string prefix = "live:" + item.Key[12..] + ":";
                        foreach (string channel in project.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                        {
                            project.Remove(channel);
                            (versions ??= new(current.ProjectRevisions, StringComparer.Ordinal)).Remove(channel);
                        }
                    }
                    SetVersion(item);
                    break;
                case "event":
                    events.Add(new MirrorEvent(item.Revision, item.Key!,
                        DateTimeOffset.FromUnixTimeMilliseconds(item.ExpiresAtUnixMs!.Value), item.Payload));
                    break;
            }
        }
        if (snapshot && replica.IsRoom && project!.Keys.Any(key =>
            TransportSocket.TryActorTrackKey(key, out string role) && !actors!.ContainsKey(Guid.ParseExact(role, "N"))))
            throw Invalid();

        pending.Clear();
        snapshotRevision = null;
        var committed = new MirrorReplicaView(revision, profile,
            project is null ? current.Project : new ReadOnlyDictionary<string, JsonElement>(project), state)
        {
            RemovedPlacements = removals,
            RetainedPlacements = retained,
            Actors = actors is null ? current.Actors : new ReadOnlyDictionary<Guid, MirrorActorStream>(actors),
            ProjectRevisions = versions is null ? current.ProjectRevisions : new ReadOnlyDictionary<string, long>(versions)
        };
        var update = replica.Commit(committed, events.AsReadOnly(), reconcileRoomGrants: actors is not null);
        if (!snapshot && deletedActors is not { Count: > 0 }) return update;
        return update with
        {
            ReplacesSnapshot = snapshot,
            DeletedActors = deletedActors is { Count: > 0 } ? deletedActors : update.DeletedActors
        };

        void SetVersion(Delivery entry)
        {
            if (!entry.Key!.StartsWith(WorkspaceCodec.Prefix, StringComparison.Ordinal))
                (versions ??= new(current.ProjectRevisions, StringComparer.Ordinal))[entry.Key] = entry.Revision;
        }

        void ForgetActorTrack(string role, string suffix)
        {
            string key = TransportSocket.ActorTrackPrefix + role + suffix;
            if ((project ?? current.Project).ContainsKey(key))
                (project ??= new(current.Project, StringComparer.Ordinal)).Remove(key);
            if ((versions ?? current.ProjectRevisions).ContainsKey(key))
                (versions ??= new(current.ProjectRevisions, StringComparer.Ordinal)).Remove(key);
        }
    }

    private static MirrorProfile ReadActorProfile(Delivery item) =>
        new(item.Revision, item.Payload) { OwnerId = item.ActorOwnerId };

    private static JsonException Invalid() => new("Relay sent an invalid replica batch.");
}
