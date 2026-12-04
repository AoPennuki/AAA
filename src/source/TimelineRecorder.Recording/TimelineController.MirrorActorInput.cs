#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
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
    internal bool LocalMirrorPlayerPending { get; set; }
    private readonly List<TimelineActorEntity> observedRoomTargets = [];
    internal IEnumerable<TimelineActorEntity> ObservedRoomTargets => observedRoomTargets;
    internal void ClearObservedRoomTargets() => observedRoomTargets.Clear();

    internal static bool SameRoomModel(ActorBinding a, ActorBinding b) =>
        a.ObjectIndex == b.ObjectIndex && a.GameObjectId == b.GameObjectId && a.EntityId == b.EntityId &&
        a.DataId == b.DataId && a.ObjectKind == b.ObjectKind &&
        (a.NativeAddress == 0 || b.NativeAddress == 0 || a.NativeAddress == b.NativeAddress);

    internal bool IsObservableRoomModel(ActorBinding binding) =>
        binding.ObjectKind is "Player" or "BattleNpc" or "EventNpc" && !IsRoomTrainingDummy(binding) &&
        IsNativeRoomSourcePresent(binding);

    internal bool IsNativeRoomSourcePresent(ActorBinding binding) => actorBindingObjects == null
        ? NativeRoomSourcePresentFixture?.Invoke(binding) ?? true
        : NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) != null;

    internal Func<ActorBinding, bool>? NativeRoomSourcePresentFixture { get; set; }

    private static bool IsRoomTrainingDummy(ActorBinding binding) =>
        binding.ObjectKind == "BattleNpc" && (binding.Name.Trim() is "木人" or "训练木人" or "訓練木人" or "训练用木人" ||
            binding.Name.Trim().Equals("Striking Dummy", StringComparison.OrdinalIgnoreCase));

    internal void ObserveRoomTarget(ActorBinding? target)
    {
        observedRoomTargets.RemoveAll(a => !IsObservableRoomModel(a.Binding));
        if (target == null || !IsObservableRoomModel(target) ||
            (LocalMirrorPlayerSource is { } player && SameRoomModel(player.Binding, target)) ||
            ActorWorkspaceEntries.Any(a => SameRoomModel(a.Binding, target)) ||
            observedRoomTargets.Any(a => SameRoomModel(a.Binding, target)) ||
            actorSpawnDriver?.Owns(target) == true) return;
        var label = string.IsNullOrWhiteSpace(target.Name) ? $"场景目标 {target.ObjectIndex}" : target.Name;
        observedRoomTargets.Add(new(label) { Binding = target });
    }

    internal bool HasMirrorSource(TimelineActorEntity actor) =>
        ReferenceEquals(actor, LocalMirrorPlayerSource) || observedRoomTargets.Contains(actor) || ActorWorkspaceEntries.Contains(actor);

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
        if (OwnsMirrorVirtualActor(actor)) return MirrorNativeActorKind.None;
        if (actorBindingObjects != null) return NativeRoomObjectIdentity.Classify(actorBindingObjects, actor.Binding);
        // Controller fixtures have no native table. They can represent ordinary player and NPC bindings.
        return ReadNativeKindFixture?.Invoke(actor.Binding) ?? (actor.Binding.ObjectKind switch
        {
            "Player" => MirrorNativeActorKind.Player,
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
            internal bool AnimationObserved { get; init; }
            internal ushort? MountId { get; init; }
            internal ActorMountFrame? Mount { get; init; }
        }
        public readonly record struct VfxDispatch(string Instance, string Path, uint DisplayId, ulong? TargetId, bool Started,
            bool Native = false);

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
            observe(new(change.Instance, change.Path, change.DisplayId, targetId, change.Started, change.Native));
        }

        public bool BindingIsCurrent => !disposed && editor.HasMirrorSource(actor) &&
            SameRoomModel(binding, actor.Binding) &&
            (editor.actorBindingObjects == null || NativeRoomObjectIdentity.ResolveSlot(editor.actorBindingObjects, binding) != null);

        internal MirrorActorReadStatus LastReadStatus { get; private set; }
        internal bool HasBinding => ActorResolver.IsLiveId(binding.GameObjectId) || ActorResolver.IsLiveId(binding.EntityId) ||
            !string.IsNullOrWhiteSpace(binding.ObjectKind);

        internal bool TryReadGazePoint(ulong target, out Vector3 position) =>
            editor.actorGazeDriver.TryGetTargetWorldPosition(target, out position);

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

        internal bool IsNativeOneShot(ushort timeline)
        {
            if (Brio.Resources.GameDataProvider.Instance?.ActionTimelines.TryGetRow(timeline, out var row) == true &&
                (row.Resident || row.IsLoop))
                return false;
            return editor.actorAnimationDriver.TryGetClipTiming(binding, timeline, out var timing) &&
                timing is { Loop: false, Duration: > 0 } && float.IsFinite(timing.Duration);
        }

        public bool TryRead([NotNullWhen(true)] out Sample? sample) => TryRead(out sample, allowMissingAnimation: false);

        internal bool TryRead([NotNullWhen(true)] out Sample? sample, bool allowMissingAnimation)
        {
            sample = null;
            if (!Record(Readiness())) return false;
            if (!editor.actorDriver.TryReadActor(binding, out var liveRoot)) return Record(MirrorActorReadStatus.RootRead);
            if (!ActorRootKeyframe.IsFinitePosition(liveRoot.Position) || !float.IsFinite(liveRoot.Rotation))
                return Record(MirrorActorReadStatus.InvalidRoot);
            var position = Vector3.Abs(liveRoot.Position);
            if (position.X > 100_000 || position.Y > 100_000 || position.Z > 100_000)
                return Record(MirrorActorReadStatus.InvalidRoot);
            bool animationObserved = editor.actorAnimationDriver.TryReadAll(binding, out var liveClips);
            if (animationObserved)
                lastClips = liveClips;
            else if (allowMissingAnimation || ReferenceEquals(editor.LocalMirrorPlayerSource, actor))
                liveClips = lastClips;
            else return Record(MirrorActorReadStatus.AnimationRead);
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
            var clips = liveClips.Where(clip => clip.Slot <= ActorAnimationSlots.MaxSlot && float.IsFinite(clip.Speed))
                .Select(clip => new ActorAnimationKeyframe
                {
                    Id = string.Empty, Slot = clip.Slot, ActionTimelineId = clip.ActionTimelineId,
                    Speed = Math.Clamp(clip.Speed, 0, 8), Interrupt = clip.Interrupt, Blend = clip.Blend
                }).ToArray();
            var phases = new List<ActorAnimationPhase>();
            foreach (var clip in clips)
                if (animationObserved && clip.ActionTimelineId != 0 &&
                    editor.actorAnimationDriver.TryReadPlaybackSample(binding, clip.Slot, out var playback) &&
                    playback.HasScheduler && playback.TimelineId == clip.ActionTimelineId &&
                    float.IsFinite(playback.Timestamp) && playback.Timestamp >= 0)
                    phases.Add(new(clip.Slot, clip.ActionTimelineId, playback.Timestamp, clip.Blend));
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
            sample = new(root, clips, values, actor.Visible && actor.GroupVisible, weapons, eyeFrame, gaze, phases)
                { AnimationObserved = animationObserved, MountId = mount?.Id, Mount = mount };
            return true;
        }

        private NativeEyeKeyframe? ReadEyes()
        {
            eyes ??= editor.nativeEyeDriver.CreatePlaybackSibling();
            if (eyes == null) return null;
            eyes.SetBinding(binding);
            return eyes.TryRead(out var observed) ? new NativeEyeKeyframe
            {
                Id = string.Empty, Tracking = observed.Tracking, TrackingIntensity = observed.TrackingIntensity,
                ManualOpening = observed.ManualOpening, LeftOpening = observed.LeftOpening, RightOpening = observed.RightOpening
            } : null;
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
