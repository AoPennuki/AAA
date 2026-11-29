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
public sealed record AaaSceneObjectUpdate(string LayoutId, SceneObjectEntry Entry, Guid? CasterRole, Guid? TargetRole);

public sealed class AaaSharedScene
{
    private sealed record LocalAttachment(SceneObjectEntry Entry, long? ConfirmedRevision);

    private const string Prefix = "object:";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly SceneProjectFile? project;
    private readonly TimelineController? controller;
    private readonly Dictionary<string, SceneObjectEntry> attached = new(StringComparer.Ordinal);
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

    public static JsonElement Encode(SceneObjectEntry entry, string layoutId, Guid? casterRole = null, Guid? targetRole = null)
    {
        if (!ValidId(entry.Id)) throw Invalid("Invalid shared scene object ID.");
        var copy = DecodeOwnEntry(JsonSerializer.SerializeToElement(entry, Json));
        ScrubBinding(copy);
        var payload = new AaaSceneObjectUpdate(layoutId, copy, casterRole, targetRole);
        Validate(payload, entry.Id);
        return JsonSerializer.SerializeToElement(payload, Json);
    }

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
        localAttachments.Clear();
    }

    internal void IgnoreLocalLiveObject(string wireId) => ownedLiveIds.Add(wireId);

    public IReadOnlyList<AaaSceneObjectResult> Apply(MirrorReplicaView view, string? loadedLayout,
        IReadOnlyDictionary<Guid, MirrorLocalRole> localRoles, Func<SceneObjectEntry, bool> hasResource)
    {
        if (view.Revision is not { } revision || revision < appliedRevision)
            throw Invalid("Expected a confirmed scene revision in order.");

        var current = SceneObjects.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var incoming = new Dictionary<string, (SceneObjectEntry Entry, AaaSceneObjectStatus Status, long Revision)>(StringComparer.Ordinal);
        foreach (var (key, value) in view.Project)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            string id = key[Prefix.Length..];
            if (ownedLiveIds.Contains(id)) continue;
            if (!view.ProjectRevisions.TryGetValue(key, out long entryRevision) || entryRevision is <= 0 || entryRevision > revision)
                throw Invalid("Shared object has no valid revision.");
            var update = Decode(value, id);
            if (id.StartsWith("live-", StringComparison.Ordinal))
                update.Entry.Initial = MergeLiveFrame(update.Entry.Initial, id, view);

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
            var status = current.TryGetValue(id, out var existing) &&
                !ReferenceEquals(claimed, existing) ? AaaSceneObjectStatus.LocalIdConflict
                : !update.Entry.Enabled ? AaaSceneObjectStatus.Disabled
                : update.LayoutId != loadedLayout ? AaaSceneObjectStatus.LayoutPending
                : update.Entry.Kind == SceneObjectKind.ActorVfx && (!casterReady || update.CasterRole is null ||
                    !targetReady || (update.Entry.TargetActorId == "" && update.TargetRole is null)) ? AaaSceneObjectStatus.BindingPending
                : !hasResource(update.Entry) ? AaaSceneObjectStatus.ResourcePending
                : AaaSceneObjectStatus.Ready;
            incoming.Add(id, (update.Entry, status, entryRevision));
        }

        // All updates were validated before changing the controller or archive.
        var removedKeys = project == null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, entry) in attached.ToArray())
        {
            if (incoming.ContainsKey(id)) continue;
            RemoveEntry(entry);
            attached.Remove(id);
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
            var existing = attached.GetValueOrDefault(id) ?? localAttachments.GetValueOrDefault(id)?.Entry;
            if (existing == null && current.TryGetValue(id, out var retained) &&
                controller?.IsRetainedRoomSceneObject(retained) == true)
            {
                if (updated.Status != AaaSceneObjectStatus.Ready) continue;
                existing = retained;
            }
            if (controller != null)
            {
                attached[id] = controller.ApplySharedSceneObject(updated.Entry, existing, updated.Status == AaaSceneObjectStatus.Ready,
                    live: updated.Entry.Id.StartsWith("live-", StringComparison.Ordinal));
                continue;
            }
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
        IReadOnlyDictionary<string, JsonElement>? pending = null)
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
            if (pending?.TryGetValue(name, out var payload) != true && !view.Project.TryGetValue(key, out payload))
                return fallback;
            try { return payload.GetProperty("value").Deserialize<T>(Json)!; }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            { return fallback; }
        }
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
        if (entry.IsLight || entry.Kind == SceneObjectKind.Prop) return string.IsNullOrEmpty(entry.Path);
        string extension = entry.Kind == SceneObjectKind.Furniture ? ".sgb" : entry.IsVfx ? ".avfx" : ".mdl";
        return entry.Path is { Length: > 0 and <= 512 } path && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
            path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/') &&
            path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or ".."));
    }

    private static InvalidDataException Invalid(string reason) => new(reason);
}
