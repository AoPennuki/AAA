#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public sealed record AaaSceneActorRoles(Guid? Caster, Guid? Target);

public sealed partial class AaaMirrorRoomSession
{
    private sealed record ScenePublication(SceneObjectEntry Entry, Task<MirrorWriteResult> Write);

    private sealed class SharedScene(TimelineController editor, Func<SceneObjectEntry, bool> hasResource)
    {
        internal AaaSharedScene Adapter { get; } = new(editor);
        internal Func<SceneObjectEntry, bool> HasResource { get; } = hasResource;
        internal Dictionary<string, ScenePublication> Publications { get; } = new(StringComparer.Ordinal);
        internal MirrorReplicaView? LastChecked;
        internal MirrorReplicaView? LastValid;
        internal Dictionary<Guid, MirrorLocalRole> Roles = [];
        internal string? Layout;
        internal long CheckedAt;
        internal bool Refresh;
    }

    private SharedScene? sharedScene;
    private readonly SemaphoreSlim projectWrites = new(1);
    private MirrorProjectEditor? projectWriter;
    private static readonly Dictionary<Guid, MirrorLocalRole> NoSceneRoles = [];
    public IReadOnlyList<AaaSceneObjectResult> SceneObjectStatuses { get; private set; } = [];
    public Exception? SceneFault { get; private set; }

    // Supply the local resource check on the controller thread. Advance consumes the room's confirmed scene records.
    public void EnableSharedScene(Func<SceneObjectEntry, bool> hasResource)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(hasResource);
        if (sharedScene != null || Receiver.Completion.IsCompleted)
            throw new InvalidOperationException("Expected an open room without an active shared scene.");
        sharedScene = new(editor, hasResource);
    }

    internal static bool HasRoomSceneResource(SceneObjectEntry entry) => entry.IsAssembly || entry.IsLight || entry.Kind == SceneObjectKind.Prop ||
        Brio.Resources.GameDataProvider.Instance?.FileExists(entry.Path) == true;

    internal void EnableRoomScene() => EnableSharedScene(HasRoomSceneResource);

    internal void OwnLiveObject(string wireId) => RequireSharedScene().Adapter.IgnoreLocalLiveObject(wireId);

    internal bool SupportsSceneAssemblies => publisher.SupportsSceneAssemblies;
    internal bool SupportsSceneObjectTracks => publisher.SupportsSceneObjectTracks;
    internal bool SupportsSceneSkyModes => publisher.SupportsSceneSkyModes;

    internal Task<MirrorWriteResult> SendRoomFactionsAsync(IReadOnlyDictionary<Guid, RoomFaction> assignments,
        long revision, CancellationToken cancellation) =>
        publisher.UpdateRoomObjectAsync(RoomFactions.Key, revision, RoomFactions.Encode(assignments), cancellation);

    internal Task<MirrorWriteResult> SendSkyModeAsync(string layout, bool custom, long revision, CancellationToken cancellation) =>
        publisher.UpdateRoomObjectAsync(RoomSkyMode.Key(layout), revision, JsonSerializer.SerializeToElement(new { layout, custom }), cancellation);

    internal Task<MirrorWriteResult> SendSceneObjectTrackAsync(SceneObjectEntry entry, string wireId, string loadedLayout,
        long revision, CancellationToken cancellation)
    {
        var saved = entry.Clone();
        saved.Id = wireId;
        saved.ParentAssemblyId = RoomParentId(saved.ParentAssemblyId);
        var snapshot = ResolveSceneEdit(saved, loadedLayout, null);
        return EncodeAndSend();

        async Task<MirrorWriteResult> EncodeAndSend()
        {
            // Actor bindings were resolved on the framework thread. No game state is accessed by the encoder.
            var packed = await Task.Run(() => MirrorTimelinePayload.Pack(AaaSharedScene.Encode(snapshot.Entry,
                snapshot.LayoutId, snapshot.CasterRole, snapshot.TargetRole)), cancellation).ConfigureAwait(false);
            return await publisher.UpdateRoomObjectAsync(AaaSharedScene.LiveKey(wireId, "track"),
                revision, packed, cancellation).ConfigureAwait(false);
        }
    }

    internal void FollowExistingPlacement(string wireId, SceneObjectEntry local)
    {
        var scene = RequireSharedScene();
        scene.Adapter.FollowExistingPlacement(wireId, local);
        scene.Refresh = true;
    }

    internal AaaSceneObjectUpdate CaptureLiveObject(SceneObjectEntry entry, string wireId, string loadedLayout, SceneObjectFrame? memberFrame = null)
    {
        var live = editor.CaptureLiveSceneObject(entry, flattenAssembly: !SupportsSceneAssemblies, memberFrame: memberFrame);
        live.ParentAssemblyId = RoomParentId(live.ParentAssemblyId);
        live.Id = wireId;
        var update = ResolveSceneEdit(live, loadedLayout, null);
        return SupportsSceneObjectTracks && entry.ModelParts is { Length: > 0 } ? update with { RequiresModelParts = true } : update;
    }

    private string? RoomParentId(string? localId) =>
        localId != null && SupportsSceneAssemblies && editor.SceneObjects.FirstOrDefault(e => e.IsAssembly && e.Id == localId)?.SharedPlacementId is { } id
            ? "live-" + id.ToString("N") : null;

    internal Task<MirrorWriteResult> SendLiveObjectAsync(string wireId, long revision, JsonElement? payload,
        CancellationToken cancellation, bool deletePlacement = false) =>
        deletePlacement ? publisher.DeletePlacementAsync(AaaSharedScene.Key(wireId), revision, cancellation) :
            publisher.UpdateRoomObjectAsync(AaaSharedScene.Key(wireId), revision, payload, cancellation);

    // Associate an existing local row after the room editor has acknowledged its publication.
    public void AttachPublishedSceneObject(SceneObjectEntry entry, MirrorWriteResult receipt)
    {
        var scene = RequireSharedScene();
        if (!receipt.Accepted || receipt.ProjectRevision is not > 0 || receipt.ProjectRevision > receipt.Revision)
            throw new ArgumentException("Expected an accepted room object write.", nameof(receipt));
        scene.Adapter.AttachExisting(entry, receipt.ProjectRevision);
        scene.Refresh = true;
    }

    public Task<MirrorWriteResult> PublishSceneObjectAsync(SceneObjectEntry entry, long expectedRevision = 0,
        AaaSceneActorRoles? actorRoles = null, CancellationToken cancellation = default)
    {
        var scene = RequireSharedScene();
        if (string.IsNullOrWhiteSpace(layout) || !editor.SceneObjects.Contains(entry))
            throw new InvalidOperationException("Select an existing local object in the loaded layout.");
        if (scene.Publications.ContainsKey(entry.Id))
            throw new InvalidOperationException("This local object has a publication awaiting confirmation.");
        var key = AaaSharedScene.Key(entry.Id);
        var payload = EncodeSceneEdit(entry, layout, actorRoles);
        var operation = WriteProjectAsync((writer, ct) => writer.UpsertAsync(key, expectedRevision, payload, ct), cancellation);
        scene.Publications.Add(entry.Id, new(entry, operation));
        return operation;
    }

    // The draft can be cloned and edited without changing the confirmed scene row.
    public Task<MirrorWriteResult> UpdateSceneObjectAsync(SceneObjectEntry draft, long expectedRevision,
        AaaSceneActorRoles? actorRoles = null, CancellationToken cancellation = default)
    {
        var scene = RequireSharedScene();
        string key = AaaSharedScene.Key(draft.Id);
        var view = scene.LastValid;
        if (view is null || !view.Project.TryGetValue(key, out var data) ||
            view.ProjectRevisions.GetValueOrDefault(key) < expectedRevision)
            throw new InvalidOperationException("The scene does not have the confirmed object revision for this edit.");
        var current = AaaSharedScene.Decode(data, draft.Id);
        if (actorRoles == null && current.CasterRole.HasValue)
            actorRoles = new(current.CasterRole, current.TargetRole);
        var payload = EncodeSceneEdit(draft, current.LayoutId, actorRoles);
        return WriteProjectAsync((writer, ct) => writer.UpsertAsync(key, expectedRevision, payload, ct), cancellation);
    }

    public Task<MirrorWriteResult> RemoveSceneObjectAsync(string objectId, long expectedRevision,
        CancellationToken cancellation = default)
    {
        RequireSharedScene();
        string key = AaaSharedScene.Key(objectId);
        return WriteProjectAsync((writer, ct) => writer.RemoveAsync(key, expectedRevision, ct), cancellation);
    }

    public Task<MirrorWriteResult> AcquireSceneObjectLeaseAsync(string objectId, CancellationToken cancellation = default)
    {
        RequireSharedScene();
        string key = AaaSharedScene.Key(objectId);
        return WriteProjectAsync((writer, ct) => writer.AcquireObjectLeaseAsync(key, ct), cancellation);
    }

    public Task<MirrorWriteResult> RenewSceneObjectLeaseAsync(string objectId, CancellationToken cancellation = default)
    {
        RequireSharedScene();
        string key = AaaSharedScene.Key(objectId);
        return WriteProjectAsync((writer, ct) => writer.RenewObjectLeaseAsync(key, ct), cancellation);
    }

    public Task<MirrorWriteResult> ReleaseSceneObjectLeaseAsync(string objectId, CancellationToken cancellation = default)
    {
        RequireSharedScene();
        string key = AaaSharedScene.Key(objectId);
        return WriteProjectAsync((writer, ct) => writer.ReleaseObjectLeaseAsync(key, ct), cancellation);
    }

    internal Task<MirrorWriteResult> SendLiveChannelAsync(string key, long revision, JsonElement payload,
        CancellationToken cancellation) => publisher.UpdateRoomObjectAsync(key, revision, payload, cancellation);

    private SharedScene RequireSharedScene()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sharedScene is not { } scene || Receiver.Completion.IsCompleted)
            throw new InvalidOperationException("Enable scene synchronization in an open room first.");
        return scene;
    }

    private JsonElement EncodeSceneEdit(SceneObjectEntry entry, string sceneLayout, AaaSceneActorRoles? actorRoles)
    {
        var edit = ResolveSceneEdit(entry, sceneLayout, actorRoles);
        return AaaSharedScene.Encode(edit.Entry, edit.LayoutId, edit.CasterRole, edit.TargetRole);
    }

    private AaaSceneObjectUpdate ResolveSceneEdit(SceneObjectEntry entry, string sceneLayout, AaaSceneActorRoles? actorRoles)
    {
        if (entry.Kind != SceneObjectKind.ActorVfx) return new(sceneLayout, entry, null, null);
        if (actorRoles == null)
        {
            var roles = ReadSharedSceneRoles();
            var caster = entry.CasterActorId == null && entry.CasterActorSlot == 0 && editor.LocalMirrorPlayerSource is { } player
                ? publications.FirstOrDefault(pair => ReferenceEquals(pair.Value.Actor, player) &&
                    pair.Value.Feed.LastWrite?.Accepted == true).Key
                : (Guid?)null;
            actorRoles = new(caster is { } actual && actual != Guid.Empty ? actual : Resolve(entry.CasterActorId, entry.CasterActorSlot),
                Resolve(entry.TargetActorId, entry.TargetActorSlot));

            Guid? Resolve(string? id, int slot)
            {
                if (id is null && slot <= 0) return null;
                var matches = roles.Where(pair => id is null ? pair.Value.Slot == slot : pair.Value.WorkspaceActorId == id)
                    .Take(2).ToArray();
                if (matches.Length != 1) throw new InvalidOperationException("The effect actor does not identify one shared role.");
                return matches[0].Key;
            }
        }
        if (!actorRoles.Caster.HasValue) throw new InvalidOperationException("Select a shared role as the effect caster.");
        if (!actorRoles.Target.HasValue && (entry.TargetActorId != null || entry.TargetActorSlot > 0))
        {
            entry = entry.Clone();
            entry.TargetActorId = null;
            entry.TargetActorSlot = 0;
        }
        return new(sceneLayout, entry, actorRoles.Caster, actorRoles.Target);
    }

    private async Task<MirrorWriteResult> WriteProjectAsync(
        Func<MirrorProjectEditor, CancellationToken, Task<MirrorWriteResult>> write, CancellationToken cancellation)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellation);
        await projectWrites.WaitAsync(active.Token).ConfigureAwait(false);
        try
        {
            projectWriter ??= await OpenProjectEditorAsync(active.Token).ConfigureAwait(false);
            return await write(projectWriter, active.Token).ConfigureAwait(false);
        }
        finally { projectWrites.Release(); }
    }

    private async Task CloseProjectWriterAsync()
    {
        await projectWrites.WaitAsync().ConfigureAwait(false);
        try { projectWriter?.Dispose(); }
        finally { projectWrites.Release(); }
    }

    private void AttachAcceptedPublications(SharedScene scene)
    {
        foreach (var (id, pending) in scene.Publications.Where(pair => pair.Value.Write.IsCompleted).ToArray())
        {
            scene.Publications.Remove(id);
            if (pending.Write.IsCompletedSuccessfully && pending.Write.Result.Accepted &&
                editor.SceneObjects.Contains(pending.Entry))
                AttachPublishedSceneObject(pending.Entry, pending.Write.Result);
        }
    }

    private void AdvanceSharedScene(string? loadedLayout)
    {
        if (sharedScene is not { } scene) return;
        if (Receiver.Completion.IsCompleted)
        {
            DetachSharedScene();
            return;
        }
        var view = Receiver.View;
        if (!view.Revision.HasValue) return;
        AttachAcceptedPublications(scene);
        if (string.IsNullOrWhiteSpace(loadedLayout)) loadedLayout = null;
        var roles = loadedLayout == null || view.Project.Count == 0 ? NoSceneRoles : ReadSharedSceneRoles(includeDirectorAliases: true);
        long now = clock.GetTimestamp();
        if (!scene.Refresh && scene.LastChecked is { } previous && ReferenceEquals(previous.Project, view.Project) &&
            scene.Layout == loadedLayout && scene.Roles.Count == roles.Count &&
            roles.All(entry => scene.Roles.GetValueOrDefault(entry.Key) == entry.Value) &&
            clock.GetElapsedTime(scene.CheckedAt, now) < TimeSpan.FromSeconds(1))
            return;
        scene.Refresh = false;
        scene.LastChecked = view;
        scene.Layout = loadedLayout;
        scene.Roles = roles;
        scene.CheckedAt = now;
        try
        {
            SceneObjectStatuses = scene.Adapter.Apply(view, loadedLayout, roles, scene.HasResource);
            scene.LastValid = view;
            SceneFault = null;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            SceneFault = error;
            if (scene.LastValid is { } valid)
                SceneObjectStatuses = scene.Adapter.Apply(valid, loadedLayout, roles, scene.HasResource);
        }
    }

    internal Dictionary<Guid, MirrorLocalRole> ReadSharedSceneRoles(bool includeDirectorAliases = false)
    {
        var roles = new Dictionary<Guid, MirrorLocalRole>();
        var actors = editor.ActorWorkspaceEntries;
        var slots = actors.Select((actor, index) => (actor.Id, Slot: index + 1))
            .ToDictionary(item => item.Id, item => item.Slot, StringComparer.Ordinal);
        foreach (var (role, source) in publications)
            if (source.Feed.LastWrite?.Accepted == true && ResolvePublishedActor(role) != null) Add(role, source.Actor);
        foreach (var (role, actor) in Receiver.ReadSceneEffectActors(includeDirectorAliases)) Add(role, actor);
        return roles;

        void Add(Guid role, TimelineActorEntity actor)
        {
            if (!slots.TryGetValue(actor.Id, out int slot)) return;
            var binding = actor.Binding;
            roles.TryAdd(role, new(slot, actor.Id, new((int)binding.Source, binding.Name, binding.ObjectKind,
                binding.GameObjectId, binding.EntityId, binding.DataId, binding.ObjectIndex), binding.GameObjectId));
        }
    }

    private void DetachSharedScene()
    {
        sharedScene?.Adapter.DetachFromController();
        sharedScene = null;
        SceneObjectStatuses = [];
        SceneFault = null;
    }
}
