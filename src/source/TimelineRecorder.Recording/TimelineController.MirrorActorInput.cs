#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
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
        ActorWorkspaceEntries.FirstOrDefault(actor => SameSceneBinding(actor.Binding, binding));

    internal TimelineActorEntity? LocalMirrorPlayerSource { get; set; }
    internal bool HasMirrorSource(TimelineActorEntity actor) =>
        ReferenceEquals(actor, LocalMirrorPlayerSource) || ActorWorkspaceEntries.Contains(actor);

    public bool TryReserveMirrorSource(TimelineActorEntity actor) =>
        HasMirrorSource(actor) && !activeMirrorOutputs.ContainsKey(actor) &&
        !(mirrorTargetReservations.TryGetValue(actor, out var target) && target.BindingIsCurrent) &&
        mirrorSourceReservations.Add(actor);

    public void ReleaseMirrorSource(TimelineActorEntity actor) => mirrorSourceReservations.Remove(actor);

    internal bool OwnsMirrorVirtualActor(TimelineActorEntity actor) => actorSpawnDriver?.Owns(actor.Binding) == true;

    public bool CanSelectMirrorTarget(TimelineActorEntity actor) =>
        ActorWorkspaceEntries.Contains(actor) && OwnsMirrorVirtualActor(actor) &&
        !mirrorSourceReservations.Contains(actor);

    public bool MatchesMirrorActorTarget(ActorBinding binding, ulong nativeId) => GazeTargetMatches(binding, nativeId);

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
            NativeEyeKeyframe? Eyes, ActorGazePose? Gaze, IReadOnlyList<ActorAnimationPhase> AnimationPhases);
        public readonly record struct VfxDispatch(string Instance, string Path, uint DisplayId, ulong? TargetId, bool Started);

        private static readonly ActorParameterChannel[] ParameterChannels = Enum.GetValues<ActorParameterChannel>();
        private readonly TimelineController editor;
        private readonly TimelineActorEntity actor;
        private readonly ActorBinding binding;
        private readonly OwnedActorVfxDriver? ownedVfx;
        private readonly OwnedActorVfxDriver.ActorLifetime vfxCaster;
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
                if (!editor.actorGazeDriver.TryGetTargetId(target, out ulong nativeId) || nativeId == 0) return;
                targetId = nativeId;
            }
            observe(new(change.Instance, change.Path, change.DisplayId, targetId, change.Started));
        }

        public bool BindingIsCurrent => !disposed && editor.HasMirrorSource(actor) &&
            SameSceneBinding(binding, actor.Binding);

        internal MirrorActorReadStatus LastReadStatus { get; private set; }
        internal bool HasBinding => ActorResolver.IsLiveId(binding.GameObjectId) || ActorResolver.IsLiveId(binding.EntityId) ||
            !string.IsNullOrWhiteSpace(binding.ObjectKind);

        private bool CanRead => Readiness() == MirrorActorReadStatus.Ready;

        private MirrorActorReadStatus Readiness()
        {
            if (!BindingIsCurrent) return MirrorActorReadStatus.BindingChanged;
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
            if (!driver.TryRead(binding, out var appearance)) return Record(MirrorActorReadStatus.AppearanceRead);
            var observed = ActorAppearanceArchive.FromAppearance(appearance);
            if (driver.TryReadShaders(binding, out var shaders)) observed.Shaders = shaders;
            if (driver.TryReadDataPath(binding, out var path)) observed.DataPath = path;
            if (!observed.IsValid) return Record(MirrorActorReadStatus.InvalidAppearance);
            if (!Record(Readiness())) return false;
            archive = observed;
            return true;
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
            if (editor.actorAnimationDriver.TryReadAll(binding, out var liveClips))
                lastClips = liveClips;
            else if (allowMissingAnimation || ReferenceEquals(editor.LocalMirrorPlayerSource, actor))
                liveClips = lastClips;
            else return Record(MirrorActorReadStatus.AnimationRead);
            if (VfxChanged != null) ownedVfx?.PollLocalEffects(vfxCaster);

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
                if (clip.ActionTimelineId != 0 &&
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
            sample = new(root, clips, values, actor.Visible && actor.GroupVisible, weapons, eyeFrame, gaze, phases);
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
            eyes?.Dispose();
            eyes = null;
        }
    }
}
