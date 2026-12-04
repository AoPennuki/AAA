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

public enum AaaMirrorImportStatus
{
    Created, Reused, RoleUnavailable, WaitingForLayout, AppearanceUnavailable, CreationFailed, SavedActorUnavailable,
}
public sealed record AaaMirrorImportResult(Guid Role, AaaMirrorImportStatus Status, TimelineActorEntity? Actor = null);

// Binding, explicit imports, and playback operations run on the controller thread.
public sealed class AaaMirrorActorReceiver : IAsyncDisposable
{
    private sealed record Binding(TimelineActorEntity Actor, AaaMirrorActorTarget Target, bool Paused = false, bool Preview = false);

    private readonly TimelineController editor;
    private readonly MirrorActorSubscriberSession subscriber;
    private readonly Dictionary<Guid, Binding> bindings;
    private readonly Dictionary<Guid, string> importedActorIds = [];
    private readonly HashSet<Guid> withdrawnRoles = [];
    private readonly Func<Guid, ActorBinding?>? resolveOtherRole;
    private readonly Func<ushort, bool>? hasAnimation;
    private readonly TimeProvider? rootClock;
    private string? loadedLayout;
    private bool disposed;
    internal bool KeepRemoteActors { get; set; }
    internal bool AutoRemoveDespawnedActors { get; set; } = true;
    internal IReadOnlyDictionary<Guid, TimelineActorEntity>? DirectorAliases { private get; set; }

    private AaaMirrorActorReceiver(TimelineController editor, MirrorActorSubscriberSession subscriber,
        Dictionary<Guid, Binding> bindings, Func<Guid, ActorBinding?>? resolveOtherRole, Func<ushort, bool>? hasAnimation,
        TimeProvider? rootClock)
    {
        this.editor = editor;
        this.subscriber = subscriber;
        RoomId = subscriber.RoomId;
        this.bindings = bindings;
        this.resolveOtherRole = resolveOtherRole;
        this.hasAnimation = hasAnimation;
        this.rootClock = rootClock;
        subscriber.ActorRemoving += OnActorRemoving;
        subscriber.ActorDeleted += OnActorDeleted;
        subscriber.ActorRemoved += OnActorRemoved;
    }

    internal readonly record struct TargetMetrics(long RootWrites, float? RootErrorUnits, long AnimationStarts, long SameAnimationRestarts);
    internal MirrorActorSubscriberSession DiagnosticsSubscriber => subscriber;
    internal TargetMetrics ReadTargetMetrics(Guid role, bool measureRoot)
    {
        if (!bindings.TryGetValue(role, out var binding) || !IsBindingCurrent(role, binding)) return default;
        var target = binding.Target;
        var (starts, repeats) = target.ReadAnimationCounts();
        float? error = measureRoot && target.WrittenRoot is { } applied && target.ReadNativeRoot() is { } actual &&
            ActorRootKeyframe.IsFinitePosition(actual.Position) ? System.Numerics.Vector3.Distance(applied.Position, actual.Position) : null;
        return new(target.RootWrite.Count, error, starts, repeats);
    }

    public MirrorReplicaView View => subscriber.View;
    public Guid? RoomId { get; }
    public Exception? Fault => subscriber.Fault;
    public Task Completion => subscriber.Completion;

    public (TimelineActorEntity Actor, bool Paused)? GetBinding(Guid role) =>
        bindings.TryGetValue(role, out var binding) && IsBindingCurrent(role, binding) ? (binding.Actor, binding.Paused) : null;

    public Task<bool> FollowRolesAsync(IEnumerable<Guid> roles, CancellationToken cancellation = default) =>
        subscriber.FollowRolesAsync(roles, cancellation);

    internal Task<IReadOnlyDictionary<Guid, long>?> FollowApprovedRolesAsync(IReadOnlyDictionary<Guid, long>? previous,
        CancellationToken cancellation) => subscriber.FollowApprovedRolesAsync(previous, cancellation);

    public static Task<AaaMirrorActorReceiver> OpenAsync(TimelineController editor, Uri relay, string pairCode,
        IEnumerable<Guid>? roles = null, Func<Guid, ActorBinding?>? resolveOtherRole = null, Func<ushort, bool>? hasAnimation = null,
        TimeProvider? rootClock = null, CancellationToken cancellation = default) =>
        OpenAsync(editor, open: (target, enabled) => MirrorActorSubscriberSession.OpenAsync(relay, pairCode, target,
            roles, cancellation, enabled), resolveOtherRole, hasAnimation, rootClock);

    public static Task<AaaMirrorActorReceiver> OpenRoomAsync(TimelineController editor, MirrorRoomMember member,
        IEnumerable<Guid> roles, Func<Guid, ActorBinding?>? resolveOtherRole = null, Func<ushort, bool>? hasAnimation = null,
        TimeProvider? rootClock = null, CancellationToken cancellation = default) =>
        OpenAsync(editor, open: (target, enabled) => MirrorActorSubscriberSession.OpenRoomAsync(member, target,
            roles, cancellation, enabled), resolveOtherRole, hasAnimation, rootClock);

    private static async Task<AaaMirrorActorReceiver> OpenAsync(TimelineController editor,
        Func<Func<Guid, IMirrorActorTarget?>, Func<Guid, bool>, Task<MirrorActorSubscriberSession>> open,
        Func<Guid, ActorBinding?>? resolveOtherRole, Func<ushort, bool>? hasAnimation, TimeProvider? rootClock)
    {
        var bindings = new Dictionary<Guid, Binding>();
        AaaMirrorActorTarget? Target(Guid role) => bindings.TryGetValue(role, out var binding) &&
            !binding.Paused && binding.Target.BindingIsCurrent ? binding.Target : null;
        var subscriber = await open(Target, role => Target(role) != null).ConfigureAwait(false);
        return new(editor, subscriber, bindings, resolveOtherRole, hasAnimation, rootClock);
    }

    public bool TryBind(Guid role, TimelineActorEntity actor, Func<string> readLocalRig) =>
        TryBind(role, actor, readLocalRig, false);

    internal void SetPreviewDisplay(Guid role, MirrorRootDisplay display)
    {
        if (bindings.TryGetValue(role, out var binding) && binding.Preview) binding.Target.SetOwnRootDisplay(display);
    }

    internal bool TryBind(Guid role, TimelineActorEntity actor, Func<string> readLocalRig, bool preview)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Completion.IsCompleted || !View.Actors.TryGetValue(role, out var remote) || !HasCompatibleAppearance(remote.Profile)) return false;
        if (RoomId.HasValue && !remote.Profile.OwnerId.HasValue) return false;
        if (bindings.TryGetValue(role, out var previous) && !IsBindingCurrent(role, previous))
        {
            Unbind(role);
            previous = null;
        }
        if (previous?.Actor == actor) return true;
        var replacement = new AaaMirrorActorTarget(editor, actor, readLocalRig, ResolveRole, hasAnimation, rootClock);
        if (!replacement.TryReserve()) return false;

        bool paused = previous?.Paused ?? false;
        if (!preview && RoomId is { } room && remote.Profile.OwnerId is { } owner)
        {
            if (previous is null && actor.MirrorAssignment is { } saved && saved.Matches(room, owner, role))
                paused = saved.Paused;
            foreach (var older in editor.ActorWorkspaceEntries)
                if (older != actor && older.MirrorAssignment?.Matches(room, owner, role) == true)
                    older.MirrorAssignment = null;
            actor.MirrorAssignment = new MirrorRoleAssignment(room, owner, role, paused);
        }
        bindings[role] = new(actor, replacement, paused, preview);
        UpdateActorName(actor, remote.Profile.Data);
        try { subscriber.RefreshTarget(role); }
        finally { previous?.Target.ReleaseReservation(); }
        return true;
    }

    public IReadOnlyList<AaaMirrorImportResult> ImportApprovedRoles(IEnumerable<Guid> approvedRoles, string? currentLayout,
        Func<TimelineActorEntity, string> readLocalRig) => ImportApprovedRoles(approvedRoles, currentLayout, readLocalRig, null);

    internal IReadOnlyList<AaaMirrorImportResult> ImportApprovedRoles(IEnumerable<Guid> approvedRoles, string? currentLayout,
        Func<TimelineActorEntity, string> readLocalRig, TimelineActorEntity? preferredActor, bool transient = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(approvedRoles);
        ArgumentNullException.ThrowIfNull(readLocalRig);
        return approvedRoles.Distinct().ToArray().Select(Import).ToArray();

        AaaMirrorImportResult Import(Guid role)
        {
            if (Completion.IsCompleted || !View.Actors.TryGetValue(role, out var remote) ||
                remote.Profile.Data.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                return new(role, AaaMirrorImportStatus.RoleUnavailable);
            if (GetBinding(role) is { } existing) return new(role, AaaMirrorImportStatus.Reused, existing.Actor);
            if (string.IsNullOrWhiteSpace(currentLayout) ||
                !remote.Profile.Data.TryGetProperty("layoutId", out var layout) || layout.ValueKind != JsonValueKind.String ||
                layout.GetString() != currentLayout) return new(role, AaaMirrorImportStatus.WaitingForLayout);
            if (!HasCompatibleAppearance(remote.Profile)) return new(role, AaaMirrorImportStatus.AppearanceUnavailable);
            if (preferredActor != null)
                return Bind(preferredActor) ? new(role, AaaMirrorImportStatus.Reused, preferredActor)
                    : new(role, AaaMirrorImportStatus.SavedActorUnavailable);

            if (RoomId is { } room)
            {
                if (remote.Profile.OwnerId is not { } owner) return new(role, AaaMirrorImportStatus.RoleUnavailable);
                var savedActors = editor.ActorWorkspaceEntries.Where(actor => (!transient || editor.IsRetainedRoomActor(actor)) &&
                    actor.MirrorAssignment?.Matches(room, owner, role) == true)
                    .Take(2).ToArray();
                if (savedActors.Length != 0)
                {
                    if (savedActors.Length == 1 && Bind(savedActors[0]))
                    {
                        if (transient) editor.MarkTransientRoomActor(savedActors[0]);
                        return new(role, AaaMirrorImportStatus.Reused, savedActors[0]);
                    }
                    if (!transient) return new(role, AaaMirrorImportStatus.SavedActorUnavailable);
                }
            }
            else if (!transient && importedActorIds.TryGetValue(role, out string? id) &&
                editor.ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == id) is { } prior && Bind(prior))
                return new(role, AaaMirrorImportStatus.Reused, prior);
            string? name = remote.Profile.Data.TryGetProperty("displayName", out var label) && label.ValueKind == JsonValueKind.String
                ? label.GetString() : null;
            if (editor.SpawnMirrorVirtualActor(Bind, name) is not { } created) return new(role, AaaMirrorImportStatus.CreationFailed);
            if (transient) editor.MarkTransientRoomActor(created);
            else if (RoomId is null) importedActorIds[role] = created.Id;
            return new(role, AaaMirrorImportStatus.Created, created);

            bool Bind(TimelineActorEntity actor) => TryBind(role, actor, () => readLocalRig(actor));
        }
    }

    private static bool HasCompatibleAppearance(MirrorProfile profile)
    {
        if (!profile.Data.TryGetProperty("appearance", out var appearance)) return false;
        try { AaaMirrorPayloads.ReadAppearance(appearance); return true; }
        catch (Exception error) when (error is InvalidDataException or JsonException) { return false; }
    }

    public bool SetPaused(Guid role, bool paused)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!bindings.TryGetValue(role, out var binding) || !IsBindingCurrent(role, binding) || Completion.IsCompleted) return false;
        if (binding.Paused != paused)
        {
            bindings[role] = binding with { Paused = paused };
            if (RoomId.HasValue && binding.Actor.MirrorAssignment is { } saved)
                binding.Actor.MirrorAssignment = saved with { Paused = paused };
            subscriber.RefreshTarget(role);
        }
        return true;
    }

    internal void TakeControl(Guid role)
    {
        if (bindings.TryGetValue(role, out var binding))
            binding.Target.TakeControl();
        Unbind(role);
    }

    public bool Unbind(Guid role)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!bindings.Remove(role, out var binding)) return false;
        try { subscriber.RefreshTarget(role); }
        finally { binding.Target.ReleaseReservation(); }
        return true;
    }

    public IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime, string? loadedLayout)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        this.loadedLayout = loadedLayout;
        foreach (var (role, binding) in bindings.ToArray())
        {
            if (!IsBindingCurrent(role, binding)) Unbind(role);
            else if (View.Actors.TryGetValue(role, out var remote)) UpdateActorName(binding.Actor, remote.Profile.Data);
        }
        var status = subscriber.Advance(relayTime, loadedLayout);
        withdrawnRoles.RemoveWhere(role => View.Actors.ContainsKey(role));
        if (status.Count == 0 && Completion.IsCompleted) ReleaseReservations();
        return status;
    }

    private void UpdateActorName(TimelineActorEntity actor, JsonElement profile)
    {
        if (profile.TryGetProperty("displayName", out var displayName) && displayName.ValueKind == JsonValueKind.String &&
            displayName.GetString() is { } name && name != actor.DisplayName)
            editor.RenameActorWorkspaceEntry(actor.Id, name);
    }

    private ActorBinding? ResolveRole(Guid role)
    {
        if (withdrawnRoles.Contains(role)) return null;
        return resolveOtherRole?.Invoke(role) ?? ResolveEffectActor(role)?.Binding;
    }

    private TimelineActorEntity? ResolveEffectActor(Guid role) => DirectorAliases?.GetValueOrDefault(role) ?? (
        View.Actors.TryGetValue(role, out var remote) && bindings.TryGetValue(role, out var binding) &&
        IsBindingCurrent(role, binding) && !binding.Paused &&
        binding.Target.CanReceiveLinkedEffects(loadedLayout, remote.Profile.Revision) ? binding.Actor : null);

    internal IEnumerable<(Guid Role, TimelineActorEntity Actor)> ReadSceneEffectActors(bool includeDirectorAliases = false)
    {
        foreach (var role in bindings.Keys)
            if (ResolveEffectActor(role) is { } actor) yield return (role, actor);
        if (includeDirectorAliases && DirectorAliases != null)
            foreach (var (role, actor) in DirectorAliases)
                if (!bindings.ContainsKey(role)) yield return (role, actor);
    }

    internal Guid? ResolveBoundRole(ulong nativeId)
    {
        var matches = ReadSceneEffectActors(includeDirectorAliases: true)
            .Where(entry => editor.MatchesMirrorActorTarget(entry.Actor.Binding, nativeId))
            .Select(entry => entry.Role).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private bool IsBindingCurrent(Guid role, Binding binding) => binding.Target.BindingIsCurrent &&
        (binding.Preview || RoomId is not { } room || (View.Actors.GetValueOrDefault(role)?.Profile.OwnerId is { } owner &&
            binding.Actor.MirrorAssignment?.Matches(room, owner, role) == true));

    private void OnActorRemoving(Guid role)
    {
        if (KeepRemoteActors) KeepActor(role);
    }

    private void OnActorDeleted(Guid role, Guid owner)
    {
        if (RoomId is not { } room || resolveOtherRole?.Invoke(role) != null) return;
        var replicas = editor.ActorWorkspaceEntries.Where(actor =>
            (editor.IsTransientRoomActor(actor) || editor.IsRetainedRoomActor(actor)) &&
            actor.MirrorAssignment?.Matches(room, owner, role) == true).ToArray();
        foreach (var actor in replicas)
        {
            if (bindings.TryGetValue(role, out var binding) && binding.Actor == actor) Unbind(role);
            editor.RemoveMirrorVirtualActor(actor);
        }
    }

    internal void KeepActor(Guid role)
    {
        if (AutoRemoveDespawnedActors && View.Actors.TryGetValue(role, out var remote) &&
            remote.Profile.Data.TryGetProperty("nativeKind", out var kind) &&
            kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out var classification) &&
            classification is (int)MirrorNativeActorKind.Npc or (int)MirrorNativeActorKind.Hostile) return;
        if (bindings.TryGetValue(role, out var binding) && !binding.Preview &&
            editor.IsTransientRoomActor(binding.Actor) && binding.Target.TryRetain())
            editor.MarkRetainedRoomActor(binding.Actor);
    }

    private void OnActorRemoved(Guid role)
    {
        if (resolveOtherRole?.Invoke(role) != null) withdrawnRoles.Add(role);
        if (bindings.Remove(role, out var binding)) binding.Target.ReleaseReservation();
    }

    private void ReleaseReservations()
    {
        foreach (var binding in bindings.Values) binding.Target.ReleaseReservation();
        bindings.Clear();
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        subscriber.ActorRemoving -= OnActorRemoving;
        subscriber.ActorDeleted -= OnActorDeleted;
        subscriber.ActorRemoved -= OnActorRemoved;
        importedActorIds.Clear();
        DirectorAliases = null;
        try { return subscriber.DisposeAsync(); }
        finally { ReleaseReservations(); }
    }
}
