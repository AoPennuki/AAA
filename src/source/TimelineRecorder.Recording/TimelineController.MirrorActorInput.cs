#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.ClientState.Objects.SubKinds;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

internal enum MirrorActorReadStatus
{
    NotRead, BindingChanged, NoBinding, MirrorOutput, Redrawing, NoAppearanceDriver, AppearanceRead,
    InvalidAppearance, RootRead, InvalidRoot, AnimationRead, Ready
}

public sealed partial class TimelineController
{
    private event Action<ActorBinding, ActorAnimationKeyframe?>? mirrorAnimationDispatched;
    private readonly HashSet<TimelineActorEntity> mirrorSourceReservations = [];

    internal TimelineActorEntity? FindMirrorPlayerWorkspaceSource(ActorBinding binding) =>
        ActorWorkspaceEntries.FirstOrDefault(actor => SameRoomModel(actor.Binding, binding));

    internal ActorBinding? ReadMirrorPlayerBinding()
    {
        if (actorBindingObjects?.LocalPlayer is not { Address: not 0 } player) return null;
        var source = ActorResolver.Snapshot(player);
        if (actorBindingClient?.IsGPosing != true) return source;
        if (player.ObjectIndex is >= 201 and <= 439) return source;
        var model = FindModeCounterpart(source, gpose: true, actorBindingObjects, owned: b => actorSpawnDriver?.Owns(b) == true);
        return model != null ? ActorResolver.Snapshot(model) : null;
    }

    internal TimelineActorEntity? LocalMirrorPlayerSource { get; set; }
    internal string? RoomPlayerDisplayAlias { get; set; }
    internal IReadOnlyList<Guid>? RoomPlayerHostilePeers { get; set; }
    internal bool LocalMirrorPlayerPending { get; set; }
    private readonly HashSet<TimelineActorEntity> dutyRoomSources = [];
    internal ushort? MirrorDutyContent { get; set; }
    internal Func<IEnumerable<ActorBinding>>? ReadDutyRoomActorsFixture { get; set; }
    internal Func<ActorBinding, uint?>? ReadDutyPlayerWorldFixture { get; set; }

    internal bool IsDutyRoomSource(TimelineActorEntity actor) => dutyRoomSources.Contains(actor);
    internal bool CanReadDutyRoomModel(ActorBinding binding) => appearanceDriver?.IsModelAvailable(binding) == true;
    internal void RegisterDutyRoomSource(TimelineActorEntity actor) => dutyRoomSources.Add(actor);
    internal void UnregisterDutyRoomSource(TimelineActorEntity actor) => dutyRoomSources.Remove(actor);

    internal IEnumerable<ActorBinding> ReadDutyRoomActors()
    {
        if (ReadDutyRoomActorsFixture is { } fixture) return fixture();
        if (actorBindingObjects == null || actorBindingClient?.IsGPosing == true) return [];
        var table = actorBindingObjects;
        return table.OfType<ICharacter>()
            .Where(actor => actor.Address != 0 && IsRoomSceneObject(actor) &&
                actor.ObjectKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc
                    or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc
                    or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
            .Where(actor => actor.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc ||
                actor.EntityId is > 0 and < 0xE0000000 && table.SearchByEntityId(actor.EntityId)?.Address == actor.Address)
            .Select(ActorResolver.Snapshot)
            .Where(binding => IsObservableRoomModel(binding) &&
                actorSpawnDriver?.Owns(binding) != true && !OwnsNativeRoomEntity(binding));
    }

    private static unsafe bool IsRoomSceneObject(IGameObject actor)
    {
        if (IsModeObject(actor, gpose: false)) return true;
        return actor is IBattleNpc && actor.EntityId is > 0 and < 0xE0000000 &&
            NativeRoomObjectIdentity.TryReadRegistered(
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address, out var id) && id.Id == actor.GameObjectId;
    }

    internal Func<ActorBinding, bool>? NativeRoomVisibilityFixture { get; set; }

    private bool ReadDutyRoomVisibility(ActorBinding binding) => ReadNativeSceneVisibility(binding) == true;

    private unsafe bool? ReadNativeSceneVisibility(ActorBinding binding)
    {
        if (actorBindingObjects == null) return NativeRoomVisibilityFixture?.Invoke(binding) ?? true;
        if (NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) is not { } actor) return false;
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
        if ((native->RenderFlags & FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags.Model) != 0) return false;
        var draw = native->DrawObject;
        return draw != null && draw->LoadState == 3 ? draw->IsVisible : null;
    }

    internal bool IsReloadingNearbyEnemy(ActorBinding binding) =>
        IsNativeRoomSourcePresent(binding) && ReadNativeSceneVisibility(binding) == null;


    internal uint? ReadDutyPlayerWorld(ActorBinding binding) =>
        actorBindingObjects == null ? ReadDutyPlayerWorldFixture?.Invoke(binding) :
        NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) is IPlayerCharacter player &&
        player.HomeWorld.RowId is > 0 and var world ? world : null;

    internal ActorBinding? FindNativeDutyActor(MirrorDutyActor identity, MirrorNativeActorKind kind)
    {
        if (MirrorDutyContent != identity.ContentId || identity.EntityId is 0 or >= 0xE0000000) return null;
        ActorBinding? binding;
        if (actorBindingObjects != null)
        {
            if (actorBindingObjects.SearchByEntityId(identity.EntityId) is not ICharacter { Address: not 0 } actor ||
                !IsModeObject(actor, gpose: false)) return null;
            binding = ActorResolver.Snapshot(actor);
        }
        else
        {
            var matches = (ReadDutyRoomActorsFixture?.Invoke() ?? [])
                .Where(candidate => candidate.EntityId == identity.EntityId).Take(2).ToArray();
            binding = matches.Length == 1 ? matches[0] : null;
        }
        if (binding == null || binding.EntityId != identity.EntityId || !IsNativeRoomSourcePresent(binding) ||
            actorSpawnDriver?.Owns(binding) == true || OwnsNativeRoomEntity(binding)) return null;
        if (kind == MirrorNativeActorKind.Player)
            return IsNativePlayerBinding(binding) && (identity.HomeWorldId == null || ReadDutyPlayerWorld(binding) == identity.HomeWorldId)
                ? binding : null;
        return binding.ObjectKind is "BattleNpc" or "EventNpc" && binding.DataId == identity.BaseId ? binding : null;
    }

    internal static bool SameRoomModel(ActorBinding a, ActorBinding b) =>
        a.ObjectIndex == b.ObjectIndex && a.GameObjectId == b.GameObjectId && a.EntityId == b.EntityId &&
        a.DataId == b.DataId && a.ObjectKind == b.ObjectKind &&
        (a.NativeAddress == 0 || b.NativeAddress == 0 || a.NativeAddress == b.NativeAddress);

    internal static bool IsNativePlayerBinding(ActorBinding binding) => binding.ObjectKind is "Pc" or "Player";

    internal bool IsObservableRoomModel(ActorBinding binding) =>
        (IsNativePlayerBinding(binding) || binding.ObjectKind is "BattleNpc" or "EventNpc") && !IsRoomTrainingDummy(binding) &&
        IsNativeRoomSourcePresent(binding);

    internal bool IsNativeRoomSourcePresent(ActorBinding binding) => actorBindingObjects == null
        ? NativeRoomSourcePresentFixture?.Invoke(binding) ?? true
        : NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) != null;

    internal Func<ActorBinding, bool>? NativeRoomSourcePresentFixture { get; set; }

    private static bool IsRoomTrainingDummy(ActorBinding binding) =>
        binding.ObjectKind == "BattleNpc" && (binding.Name.Trim() is "木人" or "训练木人" or "訓練木人" or "训练用木人" ||
            binding.Name.Trim().Equals("Striking Dummy", StringComparison.OrdinalIgnoreCase));

    private readonly HashSet<TimelineActorEntity> nearbyRoomSources = [];

    internal void SetNearbyRoomSource(TimelineActorEntity actor, bool active)
    {
        if (active) nearbyRoomSources.Add(actor);
        else nearbyRoomSources.Remove(actor);
    }

    internal unsafe bool IsVisibleRoomEnemy(ActorBinding binding)
    {
        if (actorBindingObjects == null)
            return ReadNativeKindFixture?.Invoke(binding) == MirrorNativeActorKind.Hostile &&
                IsNativeRoomSourcePresent(binding);
        if (NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) is not { } actor) return false;
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)actor.Address;
        return NativeRoomObjectIdentity.Classify(native) == MirrorNativeActorKind.Hostile &&
            ReadDutyRoomVisibility(binding);
    }

    internal IEnumerable<ActorBinding> ReadNearbyRoomEnemies()
    {
        var player = actorBindingObjects?.LocalPlayer;
        if (player == null && actorBindingObjects != null) return [];
        return ReadDutyRoomActors().Where(binding => binding.ObjectKind == "BattleNpc" && IsVisibleRoomEnemy(binding))
            .Where(binding => player == null || NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects!, binding) is { } enemy &&
                Vector3.DistanceSquared(player.Position, enemy.Position) <= 80 * 80);
    }

    internal bool HasMirrorSource(TimelineActorEntity actor) =>
        ReferenceEquals(actor, LocalMirrorPlayerSource) || IsDutyRoomSource(actor) ||
        nearbyRoomSources.Contains(actor) || ActorWorkspaceEntries.Contains(actor);

    public bool TryReserveMirrorSource(TimelineActorEntity actor) =>
        HasMirrorSource(actor) && !activeMirrorOutputs.ContainsKey(actor) &&
        !(mirrorTargetReservations.TryGetValue(actor, out var target) && target.BindingIsCurrent) &&
        mirrorSourceReservations.Add(actor);

    public void ReleaseMirrorSource(TimelineActorEntity actor) => mirrorSourceReservations.Remove(actor);

    internal bool OwnsMirrorVirtualActor(TimelineActorEntity actor) => actorSpawnDriver?.Owns(actor.Binding) == true;

    public bool CanSelectMirrorTarget(TimelineActorEntity actor) =>
        ActorWorkspaceEntries.Contains(actor) && OwnsMirrorVirtualActor(actor) &&
        !mirrorSourceReservations.Contains(actor);

    public bool MatchesMirrorActorTarget(ActorBinding binding, ulong nativeId) =>
        actorGazeDriver.TryGetTargetId(binding, out var registered) && registered == nativeId;

    internal MirrorNativeActorKind ClassifyRoomSource(TimelineActorEntity actor)
    {
        var generated = ClassifyLocalRoomNpc(actor.Binding);
        if (generated != MirrorNativeActorKind.None) return generated;
        if (OwnsMirrorVirtualActor(actor) || OwnsNativeRoomEntity(actor.Binding)) return MirrorNativeActorKind.None;
        if (actorBindingObjects != null) return NativeRoomObjectIdentity.Classify(actorBindingObjects, actor.Binding);
        // Controller fixtures have no native table. They can represent ordinary player and NPC bindings.
        return ReadNativeKindFixture?.Invoke(actor.Binding) ?? (actor.Binding.ObjectKind switch
        {
            "Pc" or "Player" => MirrorNativeActorKind.Player,
            "EventNpc" or "BattleNpc" => MirrorNativeActorKind.Npc,
            _ => MirrorNativeActorKind.None
        });
    }
    internal Func<ActorBinding, MirrorNativeActorKind>? ReadNativeKindFixture { get; set; }

    private bool ObserveMirrorAnimation(ActorBinding binding, ActorAnimationKeyframe? frame, bool applied)
    {
        if (applied) mirrorAnimationDispatched?.Invoke(binding, frame);
        return applied;
    }

    public MirrorActorInput CreateMirrorActorInput(TimelineActorEntity actor) => new(this, actor);

    // Keep the mutable native eye reader bound to the publisher for the lifetime of the input.
    public sealed class MirrorActorInput : IDisposable
    {
        public sealed record Sample(ActorRootKeyframe Root, IReadOnlyList<ActorAnimationKeyframe> Animations,
            IReadOnlyList<ActorParameterKeyframe> Parameters, bool Visible, ActorWeaponVisibility? Weapons,
            NativeEyeKeyframe? Eyes, ActorGazePose? Gaze, IReadOnlyList<ActorAnimationPhase> AnimationPhases)
        {
            internal ushort? MountId { get; init; }
            internal ActorMountFrame? Mount { get; init; }
            internal TimelineStance? Stance { get; init; }
        }
        public readonly record struct VfxDispatch(string Instance, string Path, uint DisplayId, ulong? TargetId, bool Started,
            bool Native = false, long? NativeTimestamp = null, bool NativeSelfAttachment = false)
        {
            internal ActorBinding? TargetBinding { get; init; }
        }

        private static readonly ActorParameterChannel[] ParameterChannels = Enum.GetValues<ActorParameterChannel>();
        private readonly TimelineController editor;
        private readonly TimelineActorEntity actor;
        private readonly ActorBinding binding;
        private readonly OwnedActorVfxDriver? ownedVfx;
        private readonly OwnedActorVfxDriver.ActorLifetime vfxCaster;
        private NativeActorVfxCapture.Watch? nativeVfx;
        private NativeEyeDriver? eyes;
        private bool disposed;
        private IReadOnlyList<ActorAnimationKeyframe> lastClips = [];

        internal MirrorActorInput(TimelineController editor, TimelineActorEntity actor)
        {
            this.editor = editor;
            this.actor = actor;
            binding = CloneBinding(actor.Binding);
            editor.mirrorAnimationDispatched += OnAnimationDispatched;
            ownedVfx = editor.actorVfxDriver as OwnedActorVfxDriver;
            vfxCaster = OwnedActorVfxDriver.ActorLifetime.From(binding);
            if (ownedVfx != null) ownedVfx.LocalEffectChanged += OnLocalVfxChanged;
        }

        public event Action<ActorAnimationKeyframe?>? AnimationDispatched;
        public event Action<VfxDispatch>? VfxChanged;

        public void ReadActiveVfx()
        {
            if (VfxChanged != null && CanRead) ownedVfx?.ReadLocalEffects(vfxCaster, OnLocalVfxChanged);
        }

        private void OnAnimationDispatched(ActorBinding target, ActorAnimationKeyframe? frame)
        {
            if (AnimationDispatched is { } observe && SameSceneBinding(binding, target) && CanRead)
                observe(frame == null ? null : CloneActorAnimationFrame(frame));
        }

        private void OnLocalVfxChanged(OwnedActorVfxDriver.LocalEffectChange change)
        {
            if (VfxChanged is not { } observe || change.Caster != vfxCaster || (change.Started && !CanRead)) return;
            ulong? targetId = null;
            if (change.OtherTarget is { } target)
            {
                if (editor.actorGazeDriver.TryGetTargetId(target, out ulong nativeId) && nativeId != 0) targetId = nativeId;
                else if (change.Started) return;
            }
            observe(new(change.Instance, change.Path, change.DisplayId, targetId, change.Started, change.Native,
                change.NativeTimestamp, change.NativeSelfAttachment) { TargetBinding = change.OtherTarget });
        }

        internal bool IsVfxTargetCurrent(ActorBinding target, ulong id) =>
            editor.IsNativeRoomSourcePresent(target) && editor.MatchesMirrorActorTarget(target, id);

        public bool BindingIsCurrent => !disposed && editor.HasMirrorSource(actor) &&
            binding.LocalEntityGeneration == actor.Binding.LocalEntityGeneration && SameRoomModel(binding, actor.Binding) &&
            (editor.actorBindingObjects == null || NativeRoomObjectIdentity.ResolveSlot(editor.actorBindingObjects, binding) != null);

        internal MirrorActorReadStatus LastReadStatus { get; private set; }
        internal bool HasBinding => ActorResolver.IsLiveId(binding.GameObjectId) || ActorResolver.IsLiveId(binding.EntityId) ||
            !string.IsNullOrWhiteSpace(binding.ObjectKind);

        internal void ReleaseNativeVfx()
        {
            nativeVfx?.Dispose();
            nativeVfx = null;
        }

        private bool CanRead => Readiness() == MirrorActorReadStatus.Ready;

        private MirrorActorReadStatus Readiness()
        {
            if (!BindingIsCurrent) return MirrorActorReadStatus.BindingChanged;
            if (editor.LocalMirrorPlayerPending && ReferenceEquals(editor.LocalMirrorPlayerSource, actor))
                return MirrorActorReadStatus.Redrawing;
            if (!HasBinding) return MirrorActorReadStatus.NoBinding;
            if (editor.activeMirrorOutputs.ContainsKey(actor) ||
                editor.mirrorTargetReservations.TryGetValue(actor, out var reservation) && reservation.BindingIsCurrent)
                return MirrorActorReadStatus.MirrorOutput;
            return editor.appearanceDriver?.IsRedrawing(binding) == true
                ? MirrorActorReadStatus.Redrawing : MirrorActorReadStatus.Ready;
        }

        private bool Record(MirrorActorReadStatus status)
        {
            LastReadStatus = status;
            return status == MirrorActorReadStatus.Ready;
        }

        internal ActorModelReadback? ReadReadyModel() => CanRead ? editor.appearanceDriver?.ReadReadyModel(binding) : null;

        private bool TracksSceneVisibility => editor.IsDutyRoomSource(actor) || editor.nearbyRoomSources.Contains(actor) ||
            binding.ObjectKind == "BattleNpc" && binding.LocalEntityGeneration == 0 && !editor.OwnsMirrorVirtualActor(actor);

        internal bool IsNativeSceneActorHidden => TracksSceneVisibility && !editor.ReadDutyRoomVisibility(binding);

        public bool TryReadAppearance([NotNullWhen(true)] out ActorAppearanceArchive? archive)
        {
            archive = null;
            if (!Record(Readiness())) return false;
            if (editor.appearanceDriver is not { } driver) return Record(MirrorActorReadStatus.NoAppearanceDriver);
            if (!driver.IsModelAvailable(binding) || !driver.TryRead(binding, out var appearance))
                return Record(MirrorActorReadStatus.AppearanceRead);
            var observed = ActorAppearanceArchive.FromAppearance(appearance);
            if (driver.TryReadShaders(binding, out var shaders)) observed.Shaders = shaders;
            if (driver.TryReadDataPath(binding, out var path)) observed.DataPath = path;
            if (!observed.IsValid) return Record(MirrorActorReadStatus.InvalidAppearance);
            if (!Record(Readiness())) return false;
            archive = observed;
            return true;
        }

        internal bool UsesNativeAnimationDetection => binding.ObjectKind == "BattleNpc";

        internal bool IsDetectedOneShot(ushort timeline) =>
            Brio.Resources.GameDataProvider.Instance?.ActionTimelines.TryGetRow(timeline, out var row) == true
                ? !ActorAnimationDriver.IsContinuousTimeline(row) : IsNativeOneShot(timeline);

        internal bool IsNativeOneShot(ushort timeline)
        {
            if (Brio.Resources.GameDataProvider.Instance?.ActionTimelines.TryGetRow(timeline, out var row) == true &&
                ActorAnimationDriver.IsContinuousTimeline(row))
                return false;
            return editor.actorAnimationDriver.TryGetClipTiming(binding, timeline, out var timing) &&
                timing is { Loop: false, Duration: > 0 } && float.IsFinite(timing.Duration);
        }

        internal sealed record AnimationSample(IReadOnlyList<ActorAnimationKeyframe> Clips,
            IReadOnlyList<ActorAnimationPhase> Phases);

        internal AnimationSample? ReadAnimation()
        {
            if (!CanRead || !editor.actorAnimationDriver.TryReadAll(binding, out var liveClips)) return null;
            lastClips = NormalizeClips(liveClips);
            if (editor.actorAnimationDriver is ActorAnimationDriver native)
                return new(lastClips, native.ReadMirrorPhases(binding, lastClips));
            var phases = new List<ActorAnimationPhase>();
            foreach (var clip in lastClips)
                if (clip.ActionTimelineId != 0 &&
                    editor.actorAnimationDriver.TryReadPlaybackSample(binding, clip.Slot, out var playback) &&
                    playback.HasScheduler && playback.TimelineId == clip.ActionTimelineId &&
                    float.IsFinite(playback.Timestamp) && playback.Timestamp >= 0)
                    phases.Add(new(clip.Slot, clip.ActionTimelineId, playback.Timestamp, clip.Blend));
            return new(lastClips, phases);
        }

        private static IReadOnlyList<ActorAnimationKeyframe> NormalizeClips(IReadOnlyList<ActorAnimationKeyframe> clips) =>
            clips.Where(clip => clip.Slot <= ActorAnimationSlots.MaxSlot && float.IsFinite(clip.Speed))
                .Select(clip => new ActorAnimationKeyframe
                {
                    Id = string.Empty, Slot = clip.Slot, ActionTimelineId = clip.ActionTimelineId,
                    Speed = Math.Clamp(clip.Speed, 0, 8), Interrupt = clip.Interrupt, Blend = clip.Blend
                }).ToArray();

        public bool TryRead([NotNullWhen(true)] out Sample? sample) => TryRead(out sample, allowMissingAnimation: false);

        internal bool TryRead([NotNullWhen(true)] out Sample? sample, bool allowMissingAnimation,
            AnimationSample? animation = null, bool animationSampled = false)
        {
            sample = null;
            if (!Record(Readiness())) return false;
            if (!editor.actorDriver.TryReadActor(binding, out var liveRoot)) return Record(MirrorActorReadStatus.RootRead);
            if (!ActorRootKeyframe.IsFinitePosition(liveRoot.Position) || !float.IsFinite(liveRoot.Rotation))
                return Record(MirrorActorReadStatus.InvalidRoot);
            var position = Vector3.Abs(liveRoot.Position);
            if (position.X > 100_000 || position.Y > 100_000 || position.Z > 100_000)
                return Record(MirrorActorReadStatus.InvalidRoot);
            if (!animationSampled) animation = ReadAnimation();
            if (animation == null && !allowMissingAnimation && !ReferenceEquals(editor.LocalMirrorPlayerSource, actor))
                return Record(MirrorActorReadStatus.AnimationRead);
            if (VfxChanged != null && ownedVfx != null)
            {
                nativeVfx ??= ownedVfx.ObserveNativeActor(binding);
                ownedVfx.PollLocalEffects(vfxCaster);
                if (nativeVfx != null) ownedVfx.PollNativeEffects(vfxCaster, nativeVfx);
            }

            var root = new ActorRootKeyframe
            {
                Position = liveRoot.Position,
                Rotation = MathF.IEEERemainder(liveRoot.Rotation, MathF.Tau),
                ModelRotation = liveRoot.ModelRotation is { } rotation && ActorRootKeyframe.IsValidRotation(rotation)
                    ? Quaternion.Normalize(rotation) : null
            };
            var values = new List<ActorParameterKeyframe>();
            if (editor.parameterDriver is { } parameters)
                foreach (var channel in ParameterChannels)
                    if (parameters.TryRead(binding, channel, out var frame) && frame.Channel == channel && ActorParameterDriver.Valid(frame))
                        values.Add(new ActorParameterKeyframe { Id = string.Empty, Channel = channel, Value = frame.Value });
            ActorWeaponVisibility? weapons = editor.appearanceDriver?.TryReadWeaponVisibility(binding, out var flags) == true
                ? flags : null;
            ActorGazePose? gaze = editor.actorGazeDriver.TryRead(binding, out var liveGaze) ? liveGaze : null;
            var eyeFrame = ReadEyes();
            if (!Record(Readiness())) return false;
            var mount = editor.actorSpawnDriver?.ReadMountFrame(binding);
            bool visible = actor.Visible && actor.GroupVisible && !IsNativeSceneActorHidden;
            sample = new(root, animation?.Clips ?? lastClips, values, visible, weapons, eyeFrame, gaze, animation?.Phases ?? [])
                {
                    MountId = mount?.Id, Mount = mount,
                    Stance = UsesNativeAnimationDetection ? editor.actorAnimationDriver.ReadTimelineStance(binding) : null
                };
            return true;
        }

        private NativeEyeKeyframe? lastEyeOverride;
        private long lastEyeReadAt;

        private NativeEyeKeyframe? ReadEyes()
        {
            eyes ??= editor.nativeEyeDriver.CreatePlaybackSibling();
            if (eyes == null) return null;
            eyes.SetBinding(binding);
            long now = Environment.TickCount64;
            if (eyes.TryRead(out var observed))
            {
                lastEyeReadAt = now;
                string key = NativeEyeDriver.PlaybackKey(binding);
                bool authoredTracking = editor.nativeEyeDriver.OwnsTrackingOverride(key) ||
                    editor.nativeEyePlaybackDrivers.TryGetValue(key, out var playback) && playback.OwnsTrackingOverride(key);
                lastEyeOverride = observed.CopyLiveOverride(authoredTracking);
            }
            else if (now - lastEyeReadAt >= 500) lastEyeOverride = null;
            return lastEyeOverride;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            editor.mirrorAnimationDispatched -= OnAnimationDispatched;
            if (ownedVfx != null) ownedVfx.LocalEffectChanged -= OnLocalVfxChanged;
            ReleaseNativeVfx();
            eyes?.Dispose();
            eyes = null;
        }
    }
}
