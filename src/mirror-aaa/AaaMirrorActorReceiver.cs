#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public enum AaaMirrorImportStatus
{
    Created, Reused, RoleUnavailable, WaitingForLayout, AppearanceUnavailable, CreationFailed, SavedActorUnavailable,
    NativeBackendUnavailable, NativeActorPresent,
}
public sealed record AaaMirrorImportResult(Guid Role, AaaMirrorImportStatus Status, TimelineActorEntity? Actor = null)
{
    internal string? Detail { get; init; }
}

// Binding, explicit imports, and playback operations run on the controller thread.
public sealed class AaaMirrorActorReceiver : IAsyncDisposable
{
    private sealed record Binding(TimelineActorEntity Actor, AaaMirrorActorTarget Target, bool Paused = false, bool Preview = false);

    private readonly TimelineController editor;
    private readonly MirrorActorSubscriberSession subscriber;
    private readonly Dictionary<Guid, Binding> bindings;
    private readonly Dictionary<Guid, string> importedActorIds = [];
    private readonly Dictionary<Guid, (Guid Owner, LocalRoomEntityDriver.RemoteNameplatePreferences Preferences)> nativeNameplates = [];
    private readonly HashSet<Guid> withdrawnRoles = [];
    private readonly Func<Guid, ActorBinding?>? resolveOtherRole;
    private readonly Func<ushort, bool>? hasAnimation;
    private readonly TimeProvider? rootClock;
    private readonly Guid? localMember;
    private string? loadedLayout;
    private string? previewLayout;
    private bool disposed;
    internal bool KeepRemoteActors { get; set; }
    internal bool AutoRemoveDespawnedActors { get; set; } = true;
    internal bool UsesNativeCarriers { get; }
    internal IReadOnlyDictionary<Guid, TimelineActorEntity>? DirectorAliases { private get; set; }

    private AaaMirrorActorReceiver(TimelineController editor, MirrorActorSubscriberSession subscriber,
        Dictionary<Guid, Binding> bindings, Func<Guid, ActorBinding?>? resolveOtherRole, Func<ushort, bool>? hasAnimation,
        TimeProvider? rootClock, Guid? localMember)
    {
        this.editor = editor;
        UsesNativeCarriers = editor.LocalRoomEntities?.RemotePresentationEnabled == true;
        this.subscriber = subscriber;
        RoomId = subscriber.RoomId;
        this.bindings = bindings;
        this.resolveOtherRole = resolveOtherRole;
        this.hasAnimation = hasAnimation;
        this.rootClock = rootClock;
        this.localMember = localMember;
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
            roles, cancellation, enabled), resolveOtherRole, hasAnimation, rootClock, localMember: null);

    public static Task<AaaMirrorActorReceiver> OpenRoomAsync(TimelineController editor, MirrorRoomMember member,
        IEnumerable<Guid> roles, Func<Guid, ActorBinding?>? resolveOtherRole = null, Func<ushort, bool>? hasAnimation = null,
        TimeProvider? rootClock = null, CancellationToken cancellation = default) =>
        OpenAsync(editor, open: (target, enabled) => MirrorActorSubscriberSession.OpenRoomAsync(member, target,
            roles, cancellation, enabled), resolveOtherRole, hasAnimation, rootClock, member.Id);

    private static async Task<AaaMirrorActorReceiver> OpenAsync(TimelineController editor,
        Func<Func<Guid, IMirrorActorTarget?>, Func<Guid, bool>, Task<MirrorActorSubscriberSession>> open,
        Func<Guid, ActorBinding?>? resolveOtherRole, Func<ushort, bool>? hasAnimation, TimeProvider? rootClock, Guid? localMember)
    {
        var bindings = new Dictionary<Guid, Binding>();
        AaaMirrorActorTarget? Target(Guid role) => bindings.TryGetValue(role, out var binding) &&
            !binding.Paused && binding.Target.BindingIsCurrent ? binding.Target : null;
        var subscriber = await open(Target, role => Target(role) != null).ConfigureAwait(false);
        return new(editor, subscriber, bindings, resolveOtherRole, hasAnimation, rootClock, localMember);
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
        if (Completion.IsCompleted || dutyPlayerAliases.ContainsKey(role) ||
            !View.Actors.TryGetValue(role, out var remote) || !HasCompatibleAppearance(remote.Profile)) return false;
        if (RoomId.HasValue && !remote.Profile.OwnerId.HasValue) return false;
        if (bindings.TryGetValue(role, out var previous) && !IsBindingCurrent(role, previous))
        {
            Unbind(role);
            previous = null;
        }
        if (previous?.Actor == actor) return true;
        bool projection = IsDutyProjection(remote.Profile);
        if (!MatchesCarrierMode(remote.Profile, actor) || projection && preview) return false;
        bool native = !preview && RequiresNativeCarrier(remote.Profile);
        if (native &&
            editor.LocalRoomEntities?.OwnsRemotePresentation(actor.Binding) != true) return false;
        var replacement = new AaaMirrorActorTarget(editor, actor, readLocalRig, ResolveRole, hasAnimation, rootClock)
        {
            VerifyRemoteRole = native ? () => bindings.TryGetValue(role, out var current) &&
                current.Actor == actor && !current.Paused && MatchesAssignedOwner(role, actor) : null,
        };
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
            if (native && editor.LocalRoomEntities is { } nativeDriver)
            {
                if (!nativeNameplates.TryGetValue(role, out var nameplate) || nameplate.Owner != owner)
                    nativeNameplates[role] = nameplate = (owner, new());
                nativeDriver.BindRemoteNameplatePreferences(actor.Binding, nameplate.Preferences);
            }
        }
        bindings[role] = new(actor, replacement, paused, preview);
        UpdateActorName(actor, remote.Profile.Data);
        try { subscriber.RefreshTarget(role); }
        finally { if (previous != null) ReleaseBinding(previous); }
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
            var duty = ReadDutyIdentity(remote.Profile.Data);
            if (duty is { Environment: true } && remote.Profile.OwnerId != Guid.Empty)
                return new(role, AaaMirrorImportStatus.RoleUnavailable);
            if (dutyPlayerAliases.ContainsKey(role) || ResolveExistingDutyActor(remote.Profile, currentLayout) != null)
                return new(role, AaaMirrorImportStatus.NativeActorPresent);
            if (!HasCompatibleAppearance(remote.Profile)) return new(role, AaaMirrorImportStatus.AppearanceUnavailable);
            var nativeKind = ReadNativeKind(remote.Profile.Data);
            if (RequiresNativeCarrier(remote.Profile))
            {
                if (editor.LocalRoomEntities is not { CanUseNativeRoomBackend: true } nativeDriver)
                    return new(role, AaaMirrorImportStatus.NativeBackendUnavailable)
                        { Detail = editor.LocalRoomEntities?.CreationStatus ?? "原生载体后端不可用。" };
                if (preferredActor != null && nativeDriver.OwnsRemotePresentation(preferredActor.Binding) && Bind(preferredActor))
                    return new(role, AaaMirrorImportStatus.Reused, preferredActor);
                MirrorNativeNpc? npc = null;
                if (nativeKind != MirrorNativeActorKind.Player)
                {
                    if (remote.Profile.Data.TryGetProperty("nativeNpc", out var template) &&
                        template.ValueKind == JsonValueKind.Object &&
                        template.TryGetProperty("baseId", out var baseId) && baseId.ValueKind == JsonValueKind.Number &&
                        template.TryGetProperty("nameId", out var nameId) && nameId.ValueKind == JsonValueKind.Number &&
                        baseId.TryGetUInt32(out var b) && b != 0 && nameId.TryGetUInt32(out var n) && n != 0)
                        npc = new(b, n);
                }
                string nativeName = remote.Profile.Data.TryGetProperty("displayName", out var nativeLabel) &&
                    nativeLabel.ValueKind == JsonValueKind.String ? nativeLabel.GetString() ?? "AAA 模拟单位" : "AAA 模拟单位";
                if (remote.State is not { } initialState || initialState.ProfileRevision != remote.Profile.Revision)
                    return new(role, AaaMirrorImportStatus.RoleUnavailable);
                MirrorActorRoot root;
                try
                {
                    var actorProfile = MirrorActorPackets.ReadProfile(remote.Profile.Data);
                    root = MirrorActorPackets.ReadFrame(initialState.Data, actorProfile).Root;
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    return new(role, AaaMirrorImportStatus.RoleUnavailable);
                }
                if (editor.SpawnLocalRoomEntity(nativeKind == MirrorNativeActorKind.None ? MirrorNativeActorKind.Player : nativeKind,
                    npc, nativeName, new ActorRootKeyframe { Position = root.Position, Rotation = root.Yaw, ModelRotation = root.Rotation },
                    Bind, remotePresentation: true,
                    dutyHostile: nativeKind == MirrorNativeActorKind.Hostile && duty is { Environment: true }) is not { } simulated)
                    return new(role, AaaMirrorImportStatus.NativeBackendUnavailable) { Detail = nativeDriver.Status };
                return new(role, AaaMirrorImportStatus.Created, simulated);
            }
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
            if (editor.SpawnMirrorVirtualActor(Bind, name, presentationOnly: IsDutyProjection(remote.Profile)) is not { } created) return new(role, AaaMirrorImportStatus.CreationFailed);
            if (transient) editor.MarkTransientRoomActor(created);
            else if (RoomId is null) importedActorIds[role] = created.Id;
            return new(role, AaaMirrorImportStatus.Created, created);

            bool Bind(TimelineActorEntity actor) => TryBind(role, actor, () => readLocalRig(actor));
        }
    }

    internal static bool IsDutyProjection(MirrorProfile profile) =>
        profile.Data.TryGetProperty("layoutId", out var layout) && layout.ValueKind == JsonValueKind.String &&
        DutyProjectionLayout.IsProjection(layout.GetString());

    internal bool RequiresNativeCarrier(MirrorProfile profile) =>
        UsesNativeCarriers && (profile.OwnerId != localMember || RoomId == null);

    internal bool MatchesCarrierMode(MirrorProfile profile, TimelineActorEntity actor) =>
        IsDutyProjection(profile) && RequiresNativeCarrier(profile)
            ? editor.LocalRoomEntities?.OwnsRemotePresentation(actor.Binding) == true
            : IsDutyProjection(profile) == editor.IsPresentationOnlyActor(actor);

    internal static MirrorDutyActor? ReadDutyIdentity(JsonElement profile)
    {
        if (!profile.TryGetProperty("dutyActor", out var duty) || duty.ValueKind != JsonValueKind.Object ||
            !duty.TryGetProperty("contentId", out var content) || content.ValueKind != JsonValueKind.Number ||
            !content.TryGetUInt16(out ushort contentId) || contentId == 0 ||
            !duty.TryGetProperty("entityId", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetUInt32(out uint entityId) || entityId >= 0xE0000000 ||
            !duty.TryGetProperty("baseId", out var npc) || npc.ValueKind != JsonValueKind.Number ||
            !npc.TryGetUInt32(out uint baseId) || !duty.TryGetProperty("environment", out var environment) ||
            environment.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        uint? homeWorld = null;
        if (duty.TryGetProperty("homeWorldId", out var rawWorld))
        {
            if (rawWorld.ValueKind != JsonValueKind.Number || !rawWorld.TryGetUInt32(out uint world) || world == 0) return null;
            homeWorld = world;
        }
        bool localPlayer = profile.TryGetProperty("localPlayer", out var player) && player.ValueKind == JsonValueKind.True;
        var identity = new MirrorDutyActor(contentId, entityId, baseId, environment.GetBoolean()) { HomeWorldId = homeWorld };
        return MirrorActorPackets.IsDutyActorValid(identity, ReadNativeKind(profile), localPlayer) ? identity : null;
    }

    internal ActorBinding? ResolveExistingDutyActor(MirrorProfile profile, string? layout) =>
        layout != null && MatchesDutyLayout(profile, layout) &&
        ReadDutyIdentity(profile.Data) is { } duty && (!duty.Environment || profile.OwnerId == Guid.Empty)
        ? editor.FindNativeDutyActor(duty, ReadNativeKind(profile.Data)) : null;

    internal static bool MatchesDutyLayout(MirrorProfile profile, string layout) =>
        profile.Data.TryGetProperty("layoutId", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() == layout;

    internal readonly record struct DutyPlayerIdentity(ushort ContentId, uint EntityId, uint HomeWorldId);
    private readonly Dictionary<Guid, Guid> dutyPlayerAliases = [];

    internal Dictionary<DutyPlayerIdentity, Guid> ReadDirectDutyPlayers(string layout) =>
        View.Actors.Where(entry => entry.Value.Profile.OwnerId.HasValue &&
                entry.Value.State?.ProfileRevision == entry.Value.Profile.Revision && MatchesDutyLayout(entry.Value.Profile, layout))
            .Select(entry => (entry.Key, Duty: ReadDutyIdentity(entry.Value.Profile.Data)))
            .Where(entry => entry.Duty is { Environment: false, HomeWorldId: not null })
            .GroupBy(entry => new DutyPlayerIdentity(entry.Duty!.ContentId, entry.Duty.EntityId, entry.Duty.HomeWorldId!.Value))
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Key);

    internal IReadOnlyDictionary<Guid, Guid> UpdateDutyPlayerAliases(string? layout)
    {
        dutyPlayerAliases.Clear();
        if (layout == null) return dutyPlayerAliases;
        var direct = ReadDirectDutyPlayers(layout);
        if (direct.Count == 0) return dutyPlayerAliases;
        foreach (var (role, actor) in View.Actors)
            if (actor.Profile.OwnerId == Guid.Empty && MatchesDutyLayout(actor.Profile, layout) &&
                ReadDutyIdentity(actor.Profile.Data) is { Environment: true, HomeWorldId: { } world } duty &&
                direct.TryGetValue(new(duty.ContentId, duty.EntityId, world), out var ownerRole))
                dutyPlayerAliases.Add(role, ownerRole);
        return dutyPlayerAliases;
    }

    internal Guid CanonicalDutyRole(Guid role) => dutyPlayerAliases.GetValueOrDefault(role, role);

    private static MirrorNativeActorKind ReadNativeKind(JsonElement profile) =>
        profile.TryGetProperty("nativeKind", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int kind) && kind is >= 1 and <= 3 ? (MirrorNativeActorKind)kind : MirrorNativeActorKind.None;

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
        Unbind(role, retireCarrier: false);
    }

    public bool Unbind(Guid role) => Unbind(role, retireCarrier: true);

    private bool Unbind(Guid role, bool retireCarrier)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!bindings.Remove(role, out var binding)) return false;
        try { subscriber.RefreshTarget(role); }
        finally { ReleaseBinding(binding, retireCarrier); }
        return true;
    }

    public IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime, string? loadedLayout) =>
        Advance(relayTime, loadedLayout, loadedLayout);

    internal IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime,
        string? loadedLayout, string? localLayout, string? projectionLayout = null,
        MirrorActorSubscriberSession.ScenePresentation? preparedDutyScene = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        this.loadedLayout = loadedLayout;
        previewLayout = localLayout;
        foreach (var (role, binding) in bindings.ToArray())
        {
            if (!IsBindingCurrent(role, binding)) Unbind(role);
            else if (View.Actors.TryGetValue(role, out var remote)) UpdateActorName(binding.Actor, remote.Profile.Data);
        }
        var status = subscriber.Advance(relayTime, loadedLayout, role =>
        {
            if (!bindings.TryGetValue(role, out var binding)) return loadedLayout;
            if (!View.Actors.TryGetValue(role, out var stream) || !MatchesCarrierMode(stream.Profile, binding.Actor))
                return null;
            return IsDutyProjection(stream.Profile) ? projectionLayout : binding.Preview ? localLayout : loadedLayout;
        }, preparedDutyScene, role => AaaMirrorRoomSession.FollowsDutyClock(View, role, loadedLayout));
        if (UsesNativeCarriers)
        {
            foreach (var (role, binding) in bindings.ToArray())
                if (binding.Target.IsRemoteCarrier && (!IsBindingCurrent(role, binding) ||
                    !View.Actors.TryGetValue(role, out var remote) ||
                    !remote.Profile.Data.TryGetProperty("layoutId", out var layout) ||
                    layout.ValueKind != JsonValueKind.String ||
                    layout.GetString() != (IsDutyProjection(remote.Profile) ? projectionLayout : loadedLayout)))
                    Unbind(role);
        }
        withdrawnRoles.RemoveWhere(role => View.Actors.ContainsKey(role));
        if (status.Count == 0 && Completion.IsCompleted) ReleaseReservations();
        return status;
    }

    private void UpdateActorName(TimelineActorEntity actor, JsonElement profile)
    {
        if (profile.TryGetProperty("displayName", out var displayName) && displayName.ValueKind == JsonValueKind.String &&
            displayName.GetString() is { } name)
            editor.UpdateRoomCarrierName(actor, name);
    }

    private ActorBinding? ResolveRole(Guid role)
    {
        role = CanonicalDutyRole(role);
        if (withdrawnRoles.Contains(role)) return null;
        return resolveOtherRole?.Invoke(role) ?? ResolveEffectActor(role)?.Binding ??
            (View.Actors.TryGetValue(role, out var remote) ? ResolveExistingDutyActor(remote.Profile, loadedLayout) : null);
    }

    private TimelineActorEntity? ResolveEffectActor(Guid role) => DirectorAliases?.GetValueOrDefault(role) ?? (
        View.Actors.TryGetValue(role, out var remote) && bindings.TryGetValue(role, out var binding) &&
        IsBindingCurrent(role, binding) && !binding.Paused &&
        binding.Target.CanReceiveLinkedEffects(binding.Preview ? previewLayout : loadedLayout, remote.Profile.Revision)
            ? binding.Actor : null);

    internal IEnumerable<(Guid Role, TimelineActorEntity Actor)> ReadSceneEffectActors(bool includeDirectorAliases = false)
    {
        foreach (var role in bindings.Keys)
            if (ResolveEffectActor(role) is { } actor) yield return (role, actor);
        if (includeDirectorAliases && DirectorAliases != null)
            foreach (var (role, actor) in DirectorAliases)
                if (!bindings.ContainsKey(role)) yield return (role, actor);
    }

    internal IEnumerable<(Guid Owner, long Generation)> ReadRoomFactionActors(bool playersOnly = false)
    {
        foreach (var (role, binding) in bindings)
        {
            if (!binding.Preview && binding.Target.IsRemoteCarrier && IsBindingCurrent(role, binding) &&
                View.Actors.GetValueOrDefault(role)?.Profile is { OwnerId: { } owner } profile &&
                (!playersOnly || profile.Data.TryGetProperty("localPlayer", out var flag) && flag.ValueKind == JsonValueKind.True))
                yield return (owner, binding.Actor.Binding.LocalEntityGeneration);
        }
    }

    internal Guid? ResolveBoundRole(ulong nativeId, bool forGaze = false)
    {
        // A selectable, registered target can be looked at while its VFX renderer is still becoming ready.
        var renderBindings = forGaze
            ? bindings.Where(pair => !pair.Value.Preview && !pair.Value.Paused && IsBindingCurrent(pair.Key, pair.Value))
                .Select(pair => (Role: pair.Key, pair.Value.Actor))
                .Concat(ReadSceneEffectActors(includeDirectorAliases: true))
            : ReadSceneEffectActors(includeDirectorAliases: true);
        var rendered = renderBindings
            .Where(entry => editor.MatchesMirrorActorTarget(entry.Actor.Binding, nativeId))
            .Select(entry => entry.Role);
        var native = View.Actors.Where(entry => !withdrawnRoles.Contains(entry.Key) &&
            ResolveExistingDutyActor(entry.Value.Profile, loadedLayout) is { } binding &&
            editor.MatchesMirrorActorTarget(binding, nativeId)).Select(entry => entry.Key);
        var matches = rendered.Concat(native).Select(CanonicalDutyRole).Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private bool IsBindingCurrent(Guid role, Binding binding) => binding.Target.BindingIsCurrent &&
        (!binding.Target.IsRemoteCarrier || editor.LocalRoomEntities?.TracksRemotePresentation(binding.Actor.Binding) == true) &&
        (binding.Preview || MatchesAssignedOwner(role, binding.Actor));

    private bool MatchesAssignedOwner(Guid role, TimelineActorEntity actor) => RoomId is not { } room ||
        (View.Actors.GetValueOrDefault(role)?.Profile.OwnerId is { } owner &&
            actor.MirrorAssignment?.Matches(room, owner, role) == true);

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
        if (!bindings.TryGetValue(role, out var binding) || binding.Preview || !editor.IsTransientRoomActor(binding.Actor)) return;
        // A removal notification can arrive after the subscriber replaces its actor view.
        var applied = binding.Target.AppliedProfile;
        if (DutyProjectionLayout.IsProjection(applied?.LayoutId) ||
            View.Actors.TryGetValue(role, out var projected) && IsDutyProjection(projected.Profile)) return;
        var (duty, kind) = View.Actors.TryGetValue(role, out var remote)
            ? (ReadDutyIdentity(remote.Profile.Data), ReadNativeKind(remote.Profile.Data))
            : (applied?.DutyActor, applied?.NativeKind ?? MirrorNativeActorKind.None);
        if (duty != null || AutoRemoveDespawnedActors && kind is MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile) return;
        if (binding.Target.TryRetain())
            editor.MarkRetainedRoomActor(binding.Actor);
    }

    private void OnActorRemoved(Guid role)
    {
        nativeNameplates.Remove(role);
        if (resolveOtherRole?.Invoke(role) != null) withdrawnRoles.Add(role);
        if (bindings.Remove(role, out var binding)) ReleaseBinding(binding);
    }

    private void ReleaseBinding(Binding binding, bool retireCarrier = true)
    {
        binding.Target.ReleaseReservation();
        // The target remembers its exact workspace binding even after the game drops the native slot.
        if (retireCarrier && !binding.Preview && binding.Target.IsRemoteCarrier && binding.Target.BindingIsCurrent)
            editor.RemoveMirrorVirtualActor(binding.Actor);
    }

    private void ReleaseReservations()
    {
        var targets = bindings.Values.ToArray();
        bindings.Clear();
        foreach (var binding in targets) ReleaseBinding(binding);
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        subscriber.ActorRemoving -= OnActorRemoving;
        subscriber.ActorDeleted -= OnActorDeleted;
        subscriber.ActorRemoved -= OnActorRemoved;
        importedActorIds.Clear();
        nativeNameplates.Clear();
        DirectorAliases = null;
        try { return subscriber.DisposeAsync(); }
        finally { ReleaseReservations(); }
    }
}
