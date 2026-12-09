#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.IO;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public enum AaaSceneObjectStatus { Ready, Disabled, LayoutPending, BindingPending, ResourcePending, LocalIdConflict }
public sealed record AaaSceneObjectResult(string Id, long Revision, AaaSceneObjectStatus Status);
public sealed record AaaSceneObjectUpdate(string LayoutId, SceneObjectEntry Entry, Guid? CasterRole, Guid? TargetRole)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresModelParts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deleted { get; init; }
}

public sealed class AaaSharedScene
{
    private sealed record LocalAttachment(SceneObjectEntry Entry, long? ConfirmedRevision);

    private const string Prefix = "object:";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly SceneProjectFile? project;
    private readonly TimelineController? controller;
    private readonly Dictionary<string, SceneObjectEntry> attached = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Revision, AaaSceneObjectUpdate? Track)> sceneTracks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Revision, JsonElement Payload, AaaSceneObjectUpdate Update)> livePlacements = new(StringComparer.Ordinal);
    private readonly HashSet<string> ownedLiveIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalAttachment> localAttachments = new(StringComparer.Ordinal);
    private long appliedRevision = -1;

    public AaaSharedScene(SceneProjectFile project) => this.project = project;
    public AaaSharedScene(TimelineController controller) => this.controller = controller;

    private IReadOnlyList<SceneObjectEntry> SceneObjects => controller?.SceneObjects ?? project!.SceneObjects;

    public static string Key(string objectId)
    {
        if (!ValidId(objectId)) throw new ArgumentException("Invalid shared object ID.", nameof(objectId));
        return Prefix + objectId;
    }

    public static JsonElement Encode(SceneObjectEntry entry, string layoutId, Guid? casterRole = null, Guid? targetRole = null) =>
        Encode(entry, layoutId, casterRole, targetRole, false);

    internal static JsonElement Encode(SceneObjectEntry entry, string layoutId, Guid? casterRole, Guid? targetRole, bool requiresModelParts)
    {
        if (!ValidId(entry.Id)) throw Invalid("Invalid shared scene object ID.");
        var copy = DecodeOwnEntry(JsonSerializer.SerializeToElement(entry, Json));
        copy.SharedPlacementId = null;
        ScrubBinding(copy);
        var payload = new AaaSceneObjectUpdate(layoutId, copy, casterRole, targetRole) { RequiresModelParts = requiresModelParts };
        Validate(payload, entry.Id);
        return JsonSerializer.SerializeToElement(payload, Json);
    }

    internal static JsonElement EncodeDeletion(JsonElement previous, string wireId)
    {
        var placement = Decode(previous, wireId);
        placement.Entry.Enabled = false;
        return JsonSerializer.SerializeToElement(placement with { Deleted = true }, Json);
    }

    internal static bool IsDeletion(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(nameof(AaaSceneObjectUpdate.Deleted), out var deleted) &&
        deleted.ValueKind == JsonValueKind.True;

    // The publisher may explicitly associate a preexisting local object with its shared ID.
    public void AttachExisting(SceneObjectEntry entry) => AttachExisting(entry, null);

    internal void AttachExisting(SceneObjectEntry entry, long? confirmedRevision)
    {
        if (!ValidId(entry.Id) || !SceneObjects.Contains(entry))
            throw new InvalidOperationException("Expected an existing scene object in this workspace.");
        if (ReferenceEquals(attached.GetValueOrDefault(entry.Id), entry) ||
            ReferenceEquals(localAttachments.GetValueOrDefault(entry.Id)?.Entry, entry))
            return;
        if (!localAttachments.TryAdd(entry.Id, new(entry, confirmedRevision)))
            throw new InvalidOperationException("Expected an existing, unclaimed object in this workspace.");
    }

    internal void DetachFromController()
    {
        if (controller == null) return;
        foreach (var (id, entry) in attached)
            if (!controller.TryRetainLiveSceneObject(entry))
                controller.RemoveSharedSceneObject(entry, preserveLocal: localAttachments.ContainsKey(id));
        attached.Clear();
        sceneTracks.Clear();
        livePlacements.Clear();
        localAttachments.Clear();
    }

    internal void IgnoreLocalLiveObject(string wireId) => ownedLiveIds.Add(wireId);

    internal void FollowExistingPlacement(string wireId, SceneObjectEntry local)
    {
        ownedLiveIds.Remove(wireId);
        localAttachments[wireId] = new(local, null);
    }

    public IReadOnlyList<AaaSceneObjectResult> Apply(MirrorReplicaView view, string? loadedLayout,
        IReadOnlyDictionary<Guid, MirrorLocalRole> localRoles, Func<SceneObjectEntry, bool> hasResource)
    {
        if (view.Revision is not { } revision || revision < appliedRevision)
            throw Invalid("Expected a confirmed scene revision in order.");

        var current = SceneObjects.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var restoredPlacements = new Dictionary<Guid, SceneObjectEntry?>();
        foreach (var local in current.Values)
            if (local.SharedPlacementId is { } placement && !restoredPlacements.TryAdd(placement, local))
                restoredPlacements[placement] = null;
        var incoming = new Dictionary<string, (SceneObjectEntry Entry, AaaSceneObjectStatus Status, long Revision,
            string Layout, SceneObjectEntry? Existing, SceneObjectEntry? Track)>(StringComparer.Ordinal);
        var deletedPlacements = view.RemovedPlacements.Keys.ToHashSet();
        foreach (var (key, value) in view.Project)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (key.StartsWith("object:aaa-room-world-", StringComparison.Ordinal) &&
                value.ValueKind == JsonValueKind.Object && value.TryGetProperty("RoomWorld", out _)) continue;
            string id = key[Prefix.Length..];
            if (ownedLiveIds.Contains(id)) continue;
            if (!view.ProjectRevisions.TryGetValue(key, out long entryRevision) || entryRevision is <= 0 || entryRevision > revision)
                throw Invalid("Shared object has no valid revision.");
            bool live = id.StartsWith("live-", StringComparison.Ordinal);
            var update = ReadPlacement(value, id, entryRevision, live);
            if (live)
            {
                if (ReadPlacementName(id, view) is { } name) update.Entry.Name = name;
                update.Entry.Initial = MergeLiveFrame(update.Entry.Initial, id, view);
                update.Entry.SharedPlacementId = Guid.TryParseExact(id.AsSpan(5), "N", out var placement) ? placement : null;
                if (update.Deleted && update.Entry.SharedPlacementId is { } deleted)
                {
                    deletedPlacements.Add(deleted);
                    continue;
                }
            }

            ScrubBinding(update.Entry);
            bool casterReady = Bind(update.CasterRole, localRoles, (actor, slot) =>
            { update.Entry.CasterActorId = actor; update.Entry.CasterActorSlot = slot; });
            bool targetReady = Bind(update.TargetRole, localRoles, (actor, slot) =>
            { update.Entry.TargetActorId = actor; update.Entry.TargetActorSlot = slot; });
            var claimed = attached.GetValueOrDefault(id);
            if (claimed == null && current.TryGetValue(id, out var prior) &&
                controller?.IsRetainedRoomSceneObject(prior) == true) claimed = prior;
            if (claimed == null && localAttachments.TryGetValue(id, out var pending) &&
                (pending.ConfirmedRevision is null || entryRevision >= pending.ConfirmedRevision))
                claimed = pending.Entry;
            if (live && update.Entry.SharedPlacementId is { } identity &&
                restoredPlacements.GetValueOrDefault(identity) is { } restored)
                claimed = restored;
            if (live && claimed != null) update.Entry.Id = claimed.Id;
            if (live && update.Entry.ParentAssemblyId is { } parentId && parentId.StartsWith("live-", StringComparison.Ordinal) &&
                Guid.TryParseExact(parentId.AsSpan(5), "N", out var parentPlacement))
                update.Entry.ParentAssemblyId = restoredPlacements.GetValueOrDefault(parentPlacement)?.Id ?? parentId;
            string? archiveLayout = null;
            var track = live ? ReadTrack(id, update, view, out archiveLayout) : null;
            var status = current.TryGetValue(update.Entry.Id, out var existing) &&
                !ReferenceEquals(claimed, existing) ? AaaSceneObjectStatus.LocalIdConflict
                : archiveLayout != null && archiveLayout != update.LayoutId ? AaaSceneObjectStatus.ResourcePending
                : !update.Entry.Enabled ? AaaSceneObjectStatus.Disabled
                : update.LayoutId != loadedLayout ? AaaSceneObjectStatus.LayoutPending
                : update.Entry.Kind == SceneObjectKind.ActorVfx && (!casterReady || update.CasterRole is null ||
                    !targetReady || (update.Entry.TargetActorId == "" && update.TargetRole is null)) ? AaaSceneObjectStatus.BindingPending
                : update.RequiresModelParts && track?.ModelParts is not { Length: > 0 } ? AaaSceneObjectStatus.ResourcePending
                : !hasResource(track ?? update.Entry) ? AaaSceneObjectStatus.ResourcePending
                : AaaSceneObjectStatus.Ready;
            incoming.Add(id, (update.Entry, status, entryRevision, archiveLayout ?? update.LayoutId, claimed, track));
        }

        // All updates were validated before changing the controller or archive.
        foreach (string id in livePlacements.Keys.Where(id => !incoming.ContainsKey(id)).ToArray())
            livePlacements.Remove(id);
        var removedKeys = project == null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in deletedPlacements)
        {
            if (restoredPlacements.GetValueOrDefault(identity) is not { } removed) continue;
            string wireId = "live-" + identity.ToString("N");
            if (ownedLiveIds.Contains(wireId)) continue;
            if (controller != null) controller.RemoveConfirmedRoomPlacement(removed);
            else if (project!.SceneObjects.Remove(removed)) removedKeys!.UnionWith(TimelineController.SceneObjectKeyTokens(removed));
            attached.Remove(wireId);
            sceneTracks.Remove(wireId);
            localAttachments.Remove(wireId);
        }
        foreach (var (id, entry) in attached.ToArray())
        {
            if (incoming.ContainsKey(id)) continue;
            RemoveEntry(entry);
            attached.Remove(id);
            sceneTracks.Remove(id);
            localAttachments.Remove(id);
        }
        foreach (var (id, pending) in localAttachments.ToArray())
        {
            if (incoming.ContainsKey(id) || pending.ConfirmedRevision is not { } confirmed || revision < confirmed) continue;
            RemoveEntry(pending.Entry);
            localAttachments.Remove(id);
        }
        foreach (var (id, updated) in incoming)
        {
            if (updated.Status == AaaSceneObjectStatus.LocalIdConflict) continue;
            var existing = updated.Existing;
            if (controller != null)
            {
                var applied = controller.ApplySharedSceneObject(updated.Entry, existing, updated.Status == AaaSceneObjectStatus.Ready,
                    live: id.StartsWith("live-", StringComparison.Ordinal), layout: updated.Layout, track: updated.Track);
                if (applied.SharedPlacementId is { } placement && view.RetainedPlacements.Contains(placement))
                    controller.MarkRetainedRoomPlacement(applied);
                attached[id] = applied;
                continue;
            }
            if (updated.Track != null) TimelineController.RestoreRoomSceneTrack(updated.Entry, updated.Track);
            if (existing != null && project!.SceneObjects.IndexOf(existing) is >= 0 and var index)
            {
                removedKeys!.UnionWith(TimelineController.SceneObjectKeyTokens(existing)
                    .Except(TimelineController.SceneObjectKeyTokens(updated.Entry), StringComparer.Ordinal));
                project.SceneObjects[index] = updated.Entry;
            }
            else project!.SceneObjects.Add(updated.Entry);
            attached[id] = updated.Entry;
        }

        if (removedKeys is { Count: > 0 })
            project!.KeyGroups.RemoveAll(group => group.Members.RemoveAll(removedKeys.Contains) != 0 && group.Members.Count < 2);
        appliedRevision = revision;
        return incoming.Select(item => new AaaSceneObjectResult(item.Key, item.Value.Revision, item.Value.Status)).ToArray();

        void RemoveEntry(SceneObjectEntry entry)
        {
            if (controller != null)
            {
                if (!controller.TryRetainLiveSceneObject(entry)) controller.RemoveSharedSceneObject(entry);
            }
            else if (project!.SceneObjects.Remove(entry))
                removedKeys!.UnionWith(TimelineController.SceneObjectKeyTokens(entry));
        }
    }

    private AaaSceneObjectUpdate ReadPlacement(JsonElement value, string id, long revision, bool live)
    {
        if (!live) return Decode(value, id);
        if (livePlacements.TryGetValue(id, out var cached) && cached.Revision == revision && cached.Payload.Equals(value))
            return cached.Update with { Entry = cached.Update.Entry.Clone() };
        var update = Decode(value, id);
        livePlacements[id] = (revision, value, update);
        // Binding, readiness and live controls are reevaluated on the editable copy.
        return update with { Entry = update.Entry.Clone() };
    }

    private SceneObjectEntry? ReadTrack(string id, AaaSceneObjectUpdate live, MirrorReplicaView view, out string? archiveLayout)
    {
        archiveLayout = null;
        string key = LiveKey(id, "track");
        if (!view.Project.TryGetValue(key, out var payload) || !view.ProjectRevisions.TryGetValue(key, out var revision))
        {
            sceneTracks.Remove(id);
            return null;
        }
        if (!sceneTracks.TryGetValue(id, out var cached) || cached.Revision != revision)
        {
            AaaSceneObjectUpdate? decoded;
            try { decoded = Decode(MirrorTimelinePayload.Unpack(payload), id); }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
            {
                // A damaged track must not interrupt the other placements or replace their visible output.
                decoded = cached.Track;
            }
            sceneTracks[id] = cached = (revision, decoded);
        }
        var track = cached.Track;
        if (track == null || track.Entry.Kind != live.Entry.Kind || track.Entry.Path != live.Entry.Path) return null;
        if (track.LayoutId == live.LayoutId) return WithConfirmedPlacement(track.Entry, id, view, revision);
        // Earlier publishers can retag metadata on travel before sending a complete track in the new layout.
        // Keep the verified layout for offline saves and defer rendering until metadata and track agree.
        if (live.RequiresModelParts != (track.Entry.ModelParts is { Length: > 0 })) return null;
        archiveLayout = track.LayoutId;
        return track.Entry;
    }

    internal static SceneObjectEntry WithConfirmedPlacement(SceneObjectEntry track, string id, MirrorReplicaView view, long trackRevision)
    {
        if (track.Keys.Count != 0) return track;
        var frame = MergeLiveFrame(track.Initial, id, view, afterRevision: trackRevision);
        if (TimelineController.SameSceneFrame(frame, track.Initial)) return track;
        var placed = track.Clone();
        placed.Initial = frame;
        return placed;
    }

    private static bool Bind(Guid? id, IReadOnlyDictionary<Guid, MirrorLocalRole> roles, Action<string, int> set)
    {
        if (id is null) return true;
        if (!roles.TryGetValue(id.Value, out var role) || role.Slot <= 0 || string.IsNullOrWhiteSpace(role.WorkspaceActorId))
        {
            set("", 0);
            return false;
        }
        set(role.WorkspaceActorId, role.Slot);
        return true;
    }

    private static SceneObjectEntry DecodeOwnEntry(JsonElement source) =>
        source.Deserialize<SceneObjectEntry>(Json) ?? throw Invalid("Missing source scene object.");

    internal static SceneObjectFrame MergeLiveFrame(SceneObjectFrame baseline, string id, MirrorReplicaView view,
        IReadOnlyDictionary<string, JsonElement>? pending = null, long afterRevision = 0)
    {
        var frame = baseline.Clone();
        var value = frame.Value;
        var position = Read("position", value.Position);
        var rotation = Read("rotation", value.Rotation);
        var scale = Read("scale", value.Scale);
        var color = Read("color", value.Color);
        if (float.IsFinite(rotation.LengthSquared()) && rotation.LengthSquared() > .00001f)
            value.Rotation = rotation;
        value.Position = position; value.Scale = scale; value.Color = color;
        frame.Value = value;
        frame.Intensity = Read("intensity", frame.Intensity);
        frame.Speed = Read("speed", frame.Speed);
        frame.LightRange = Read("lightRange", frame.LightRange);
        frame.LightIntensity = Read("lightIntensity", frame.LightIntensity);
        frame.LightAngle = Read("lightAngle", frame.LightAngle);
        frame.Visible = Read("visible", frame.Visible);
        return frame.Normalize() ? frame : baseline;

        T Read<T>(string name, T fallback)
        {
            string key = LiveKey(id, name);
            if (pending?.TryGetValue(name, out var payload) != true &&
                (view.ProjectRevisions.GetValueOrDefault(key) <= afterRevision || !view.Project.TryGetValue(key, out payload)))
                return fallback;
            try { return payload.GetProperty("value").Deserialize<T>(Json)!; }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            { return fallback; }
        }
    }

    internal static string? ReadPlacementName(string id, MirrorReplicaView view)
    {
        if (!view.Project.TryGetValue(LiveKey(id, "name"), out var label) || label.ValueKind != JsonValueKind.Object ||
            !label.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) return null;
        var name = value.GetString();
        return TransportSocket.ValidPlacementName(name) ? name : null;
    }

    internal static string LiveKey(string id, string channel) => "live:" + id[5..] + ":" + channel;

    internal static Dictionary<string, JsonElement> LiveDelta(SceneObjectFrame before, SceneObjectFrame frame)
    {
        var delta = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Add("position", before.Value.Position, frame.Value.Position);
        Add("rotation", before.Value.Rotation, frame.Value.Rotation);
        Add("scale", before.Value.Scale, frame.Value.Scale);
        Add("color", before.Value.Color, frame.Value.Color);
        Add("intensity", before.Intensity, frame.Intensity);
        Add("speed", before.Speed, frame.Speed);
        Add("lightRange", before.LightRange, frame.LightRange);
        Add("lightIntensity", before.LightIntensity, frame.LightIntensity);
        Add("lightAngle", before.LightAngle, frame.LightAngle);
        Add("visible", before.Visible, frame.Visible);
        return delta;
        void Add<T>(string key, T previous, T next)
        {
            if (!EqualityComparer<T>.Default.Equals(previous, next))
                delta.Add(key, JsonSerializer.SerializeToElement(new { value = next }, Json));
        }
    }

    internal static AaaSceneObjectUpdate Decode(JsonElement value, string id)
    {
        var update = value.Deserialize<AaaSceneObjectUpdate>(Json) ?? throw Invalid("Missing shared scene object.");
        Validate(update, id);
        return update;
    }

    // A v3 relay without scene tracks can still store the original layout in the ordinary placement record.
    internal static JsonElement? InlineOriginalLayout(JsonElement metadata, SceneObjectEntry original, string id)
    {
        var update = Decode(metadata, id);
        update.Entry.ModelParts = original.ModelParts;
        update.Entry.PartTracks = original.PartTracks;
        if (original.DisabledTracks.Contains(TimelineController.ScenePartLane))
            update.Entry.DisabledTracks.Add(TimelineController.ScenePartLane);
        var data = Encode(update.Entry, update.LayoutId, update.CasterRole, update.TargetRole);
        return TransportSocket.PayloadBytes(data) <= TransportSocket.MaxProjectEntryBytes ? data : null;
    }

    private static void ScrubBinding(SceneObjectEntry entry)
    {
        if (entry.CasterActorId is not null || entry.CasterActorSlot > 0) entry.CasterActorId = "";
        if (entry.TargetActorId is not null || entry.TargetActorSlot > 0) entry.TargetActorId = "";
        entry.CasterActorSlot = 0;
        entry.TargetActorSlot = 0;
    }

    private static void Validate(AaaSceneObjectUpdate update, string id)
    {
        var entry = update.Entry;
        if (!ValidId(id) || entry is null || entry.Id != id || update.LayoutId is not { Length: > 0 and <= 256 } ||
            update.LayoutId.Any(char.IsControl) || update.CasterRole == Guid.Empty || update.TargetRole == Guid.Empty ||
            entry.Keys is null || entry.Cues is null || entry.Initial is null || !Enum.IsDefined(entry.Kind))
            throw Invalid("Invalid shared scene object.");
        if (entry.Keys.Any(key => key is null || !float.IsFinite(key.Time) || key.Time < 0) ||
            entry.Cues.Any(cue => cue is null || !float.IsFinite(cue.Time) || cue.Time < 0) ||
            entry.Keys.Any(key => !Enum.IsDefined(key.Interpolation)) ||
            !HasValidPath(entry))
            throw Invalid("Invalid scene object resource or key.");

        try { TimelineIo.NormalizeSceneProject(new SceneProjectFile { SceneObjects = [entry] }); }
        catch (ArgumentException error) { throw new InvalidDataException("Invalid scene object parameters.", error); }
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 89 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static bool HasValidPath(SceneObjectEntry entry)
    {
        if (entry.IsAssembly || entry.IsLight || entry.Kind == SceneObjectKind.Prop) return string.IsNullOrEmpty(entry.Path);
        string extension = entry.Kind == SceneObjectKind.Furniture ? ".sgb" : entry.IsVfx ? ".avfx" : ".mdl";
        return ValidResource(entry.Path, extension) && (entry.ModelParts == null || entry.ModelParts.All(part => part != null &&
            (ValidResource(part.Path, ".mdl") || ValidResource(part.Path, ".sgb"))));
    }

    internal static bool ValidResource(string? path, string extension) =>
        path is { Length: > 0 and <= 512 } && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
            path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/') &&
            path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or ".."));

    private static InvalidDataException Invalid(string reason) => new(reason);
}
