#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private readonly Dictionary<TimelineActorEntity, MirrorActorOutput> activeMirrorOutputs = new();
    private readonly Dictionary<TimelineActorEntity, MirrorActorOutput> mirrorTargetReservations = new();
    internal bool IsMirrorActorPinned(TimelineActorEntity actor) =>
        mirrorTargetReservations.TryGetValue(actor, out var mirror) && mirror.BindingIsCurrent;

    private bool IsMirrorBindingReserved(ActorBinding? binding) => binding != null &&
        mirrorTargetReservations.Any(pair => SameSceneBinding(pair.Key.Binding, binding) && pair.Value.BindingIsCurrent);

    private ActorBinding[] ReservedMirrorBindings() => mirrorTargetReservations
        .Where(pair => pair.Value.BindingIsCurrent).Select(pair => pair.Key.Binding).ToArray();

    private void ResetLocalActorAnimations(IReadOnlyCollection<ActorBinding>? preserved = null)
    {
        var mirrors = ReservedMirrorBindings();
        if (mirrors.Length == 0 && preserved == null) actorAnimationDriver.ResetAll();
        else actorAnimationDriver.ResetAllExcept(preserved == null ? mirrors : preserved.Concat(mirrors).ToArray());
    }

    private void ResetLocalActorParameters()
    {
        if (parameterDriver == null) return;
        var mirrors = ReservedMirrorBindings();
        if (mirrors.Length == 0) parameterDriver.ResetAll();
        else parameterDriver.ResetAllExcept(mirrors);
    }

    private void ReleaseLocalPlaybackGaze()
    {
        var mirrors = ReservedMirrorBindings();
        if (mirrors.Length == 0) ReleasePlaybackGaze();
        else if (actorGazeDriver is IActorGazePlaybackDriver playback) playback.ReleasePlaybackExcept(mirrors);
        else foreach (var actor in ActorWorkspaceEntries)
            if (!IsMirrorActorPinned(actor)) actorGazeDriver.Reset(actor.Binding);
    }

    private readonly Dictionary<TimelineActorEntity, AaaMappedFrame> roomActorFrames = new();
    internal AaaMappedFrame? ReadRoomActorFrame(TimelineActorEntity actor) => roomActorFrames.GetValueOrDefault(actor);
    internal void SetRoomActorFrame(TimelineActorEntity actor, AaaMappedFrame? frame)
    {
        if (frame == null) roomActorFrames.Remove(actor);
        else roomActorFrames[actor] = frame;
    }

    internal (ActorTimeline Root, ActorAnimationTimeline Animation) CaptureAuthoredRoomTracks(TimelineActorEntity actor)
    {
        var (root, animation) = GroupActorTimelines(actor);
        return (AuthoredRootClone(root), AuthoredAnimationClone(animation));
    }

    internal void RestoreRetainedRoomTracks(TimelineActorEntity actor,
        ActorTimeline? root, ActorAnimationTimeline? animation)
    {
        if (!ActorWorkspaceEntries.Contains(actor)) return;
        if (root != null)
        {
            actor.RootTimeline = CloneActorTimeline(root);
            actor.RootTimeline.Binding = CloneBinding(actor.Binding);
        }
        if (animation != null)
        {
            actor.AnimationTimeline = CloneActorAnimationTimeline(animation);
            actor.AnimationTimeline.Binding = CloneBinding(actor.Binding);
        }
        if (SelectedActorWorkspaceEntry == actor)
        {
            RefreshCurrentEditorsFromSelectedWorkspace();
            SyncActorStateDuration();
            SyncActorAnimationStateDuration();
        }
        SyncActorWorkspaceDuration();
    }

    internal bool TryRetainRoomActor(TimelineActorEntity actor, ActorAppearanceArchive appearance)
    {
        if (!OwnsMirrorVirtualActor(actor) || !ActorWorkspaceEntries.Contains(actor) ||
            ReadRoomActorFrame(actor) is not { } frame) return false;
        actor.SavedAppearance = appearance.Clone();
        actor.Visible = frame.Visible;
        if (actor.RootTimeline.Keyframes.Count == 0)
        {
            var position = CloneActorFrame(frame.Root);
            position.Id = NewKeyframeId();
            position.Time = 0;
            actor.RootTimeline.Keyframes.Add(position);
            if (SelectedActorWorkspaceEntry == actor && ActorTimeline.Keyframes.Count == 0)
                ActorTimeline.Keyframes.Add(CloneActorFrame(position));
        }
        return true;
    }

    internal bool ApplySharedVirtualRoot(TimelineActorEntity actor, ActorRootKeyframe frame) =>
        actorSpawnDriver?.Owns(actor.Binding) == true && ActorWorkspaceEntries.Contains(actor) &&
        actorDriver.TryApply(actor.Binding, frame);
    internal bool TryReadSharedVirtualRoot(TimelineActorEntity actor, out ActorRootKeyframe frame) =>
        actorDriver.TryReadActor(actor.Binding, out frame);

    public MirrorActorOutput CreateMirrorActorOutput(TimelineActorEntity actor, Func<ushort, bool>? hasAnimation = null, TimeProvider? clock = null) =>
        new(this, actor, hasAnimation ?? (id => GameDataProvider.Instance?.ActionTimelines.TryGetRow(id, out _) == true),
            clock ?? TimeProvider.System);

    // Desktop or plugin hosts drive this output on the controller thread for a dedicated owned actor.
    public sealed class MirrorActorOutput
    {
        private const double MinimumRootBlendSeconds = .025;
        private const double MaximumRootBlendSeconds = .1;
        private const double RootGapSeconds = .25;
        private sealed record RootTransition(ActorRootKeyframe From, long StartedAt, double DurationSeconds);
        private readonly record struct PhaseAlignment(long StartedAt, long? LastAttempt = null, float? SourceSeconds = null);
        private readonly TimelineController editor;
        private readonly TimelineActorEntity actor;
        private readonly ActorBinding binding;
        private readonly Func<ushort, bool> hasAnimation;
        private readonly TimeProvider clock;
        private readonly ActorRootKeyframe interpolatedRoot = new();
        private readonly ActorRootKeyframe displayedRoot = new();
        private readonly ActorRootKeyframe lastWrittenRoot = new();
        private readonly ActorRootKeyframe lastLogicalRoot = new();
        private Vector3 appliedDisplayOffset;
        private MirrorRootDisplay rootDisplay = MirrorRootDisplay.Default;
        internal enum RootWriter { Snapshot, Interpolation, DisplayOffset }
        internal readonly record struct RootWriteEvidence(RootWriter Writer, long Sequence, long Timestamp, long Count);
        internal RootWriteEvidence LastRootWrite { get; private set; }
        internal long AnimationStarts { get; private set; }
        internal long SameAnimationRestarts { get; private set; }
        internal void SetRootDisplay(MirrorRootDisplay display) => rootDisplay = display;
        private ActorRootKeyframe? rootTarget;
        private RootTransition? rootTransition;
        private long rootSequence;
        private long rootFrameAt;
        private long rootWrittenAt;
        private readonly Dictionary<(uint Slot, bool Blend), ActorAnimationKeyframe> animations = new();
        private readonly Dictionary<(uint Slot, bool Blend), string> animationEvents = new();
        private readonly Dictionary<(uint Slot, bool Blend), PhaseAlignment> phaseAlignments = new();
        private readonly Dictionary<uint, (ushort Action, long StartedAt)> nativeOccurrences = new();
        private readonly Dictionary<ActorParameterChannel, Vector3> parameters = new();
        private NativeEyeDriver? eyes;
        private NativeEyeKeyframe? lastEyes;
        private ActorDataPath? pendingPath;
        private ModelShaderOverride? pendingShaders;
        private long nextAppearanceExtraAt;
        private ActorWeaponVisibility? originalWeapons;
        private ActorWeaponVisibility? appliedWeapons;
        private bool? appliedVisible;
        private bool appearanceApplied;
        private bool rootApplied;
        private bool animationApplied;
        private bool gazeApplied;
        private bool vfxApplied;

        internal MirrorActorOutput(TimelineController editor, TimelineActorEntity actor, Func<ushort, bool> hasAnimation, TimeProvider clock)
        {
            this.editor = editor;
            this.actor = actor;
            this.hasAnimation = hasAnimation;
            this.clock = clock;
            binding = CloneBinding(actor.Binding);
        }

        private IActorRootDriver Root => editor.actorDriver;
        internal ActorRootKeyframe? LastWrittenRoot => rootApplied ? lastWrittenRoot : null;
        internal ActorRootKeyframe? ReadNativeRoot() =>
            CanWrite && Root.TryReadActor(binding, out var frame) ? frame : null;
        private bool OwnsBinding => editor.actorSpawnDriver?.Owns(binding) == true;
        public bool BindingIsCurrent => editor.ActorWorkspaceEntries.Contains(actor) && SameSceneBinding(binding, actor.Binding);
        private bool CanWrite => OwnsBinding && BindingIsCurrent && editor.actorSpawnDriver!.IsReady(binding) &&
            editor.appearanceDriver != null && !editor.appearanceDriver.IsRedrawing(binding);

        private bool ReservedByAnother => editor.mirrorTargetReservations.TryGetValue(actor, out var reservation) &&
            !ReferenceEquals(reservation, this) && reservation.BindingIsCurrent;

        public bool TryReserveTarget()
        {
            if (!BindingIsCurrent || !OwnsBinding || ReservedByAnother || editor.mirrorSourceReservations.Contains(actor) ||
                editor.activeMirrorOutputs.TryGetValue(actor, out var active) && !ReferenceEquals(active, this)) return false;
            if (editor.IsMirrorActorPinned(actor)) return true;
            editor.StopGroupActorPlayback(actor.Id);
            editor.StopManualAnimationLoop(binding);
            editor.ReleaseActorKeyScrub(binding);
            editor.mirrorTargetReservations[actor] = this;
            editor.PublishBonePreview();
            return true;
        }

        public void ReleaseTargetReservation()
        {
            if (editor.mirrorTargetReservations.TryGetValue(actor, out var reservation) && ReferenceEquals(reservation, this))
                editor.mirrorTargetReservations.Remove(actor);
        }

        public bool TryBeginProfile(ActorAppearanceArchive appearance)
        {
            if (!CanWrite || ReservedByAnother || !appearance.IsValid ||
                editor.activeMirrorOutputs.TryGetValue(actor, out var owner) && !ReferenceEquals(owner, this)) return false;
            Release();
            if (!CanWrite || !editor.appearanceDriver!.TryApply(binding, appearance.ToAppearance(), AppearanceImportOptions.Default))
                return false;
            appearanceApplied = true;
            editor.activeMirrorOutputs[actor] = this;
            pendingPath = appearance.DataPath;
            pendingShaders = appearance.Shaders;
            return true;
        }

        public bool IsModelReady()
        {
            if (!appearanceApplied || !CanWrite) return false;
            var appearance = editor.appearanceDriver!;
            long now = Environment.TickCount64;
            if ((pendingPath.HasValue || pendingShaders != null) && now >= nextAppearanceExtraAt)
            {
                // These are optional overrides. Keep retrying at a bounded rate without
                // withholding the base appearance or the actor's independent playback.
                nextAppearanceExtraAt = now + 500;
                if (pendingPath is { } path && appearance.TryApplyDataPath(binding, path)) pendingPath = null;
                if (!appearance.IsRedrawing(binding) &&
                    pendingShaders is { } shaders && appearance.TryApplyShaders(binding, shaders)) pendingShaders = null;
            }
            return !appearance.IsRedrawing(binding) && appearance.IsModelAvailable(binding);
        }

        public ulong? ResolveGazeTarget(ActorBinding target) =>
            editor.actorGazeDriver.TryGetTargetId(target, out var id) ? id : null;

        public bool TryApplyState(ActorRootKeyframe root, IReadOnlyList<ActorAnimationKeyframe> clips,
            bool visible, IReadOnlyList<ActorParameterKeyframe> values, ActorWeaponVisibility? weapons,
            NativeEyeKeyframe? eyeFrame, IReadOnlyList<ActorGazeKeyframe> gaze, IReadOnlyList<ActorAnimationPhase>? phases = null,
            long frameSequence = 0) => TryApplyState(root, clips, visible, values, weapons, eyeFrame, gaze, phases,
                frameSequence, allowPartial: false);

        internal bool TryApplyState(ActorRootKeyframe root, IReadOnlyList<ActorAnimationKeyframe> clips,
            bool visible, IReadOnlyList<ActorParameterKeyframe> values, ActorWeaponVisibility? weapons,
            NativeEyeKeyframe? eyeFrame, IReadOnlyList<ActorGazeKeyframe> gaze, IReadOnlyList<ActorAnimationPhase>? phases,
            long frameSequence, bool allowPartial, ushort? mountId = null)
        {
            if (!IsModelReady() || !ApplyRootFrame(root, frameSequence)) return false;
            ApplyMount(mountId);
            bool ready = ApplyAnimationState(clips, phases);
            if (ready) RefreshAnimationPhases(phases);
            ready &= ApplyParameters(values);
            ready &= ApplyVisibility(visible, weapons);
            ready &= ApplyGaze(gaze);
            // A temporarily unsupported optional channel must not stop a live
            // frame, including its separate action and VFX events.
            ready &= ApplyEyes(eyeFrame);
            return allowPartial || ready;
        }

        private ushort? appliedMount;
        private ushort? previousMount;
        private long nextMountAttempt;

        private void ApplyMount(ushort? mount)
        {
            if (mount == null || mount == appliedMount || editor.actorSpawnDriver is not { } driver ||
                clock.GetTimestamp() < nextMountAttempt) return;
            previousMount ??= driver.ReadMount(binding);
            if (previousMount == null) return;
            if (driver.TrySetMount(binding, mount.Value))
                appliedMount = mount;
            else
                nextMountAttempt = clock.GetTimestamp() + clock.TimestampFrequency;
        }

        private bool ApplyRootFrame(ActorRootKeyframe root, long sequence)
        {
            long now = clock.GetTimestamp();
            if (sequence == 0) return WriteRoot(root, RootWriter.Snapshot, 0, now);
            if (sequence <= rootSequence) return true;

            double interval = clock.GetElapsedTime(rootFrameAt, now).TotalSeconds;
            bool snap = rootTarget == null || interval >= RootGapSeconds ||
                MirrorMotionBuffer.IsPositionJump(rootTarget.Position, root.Position);
            var current = snap ? root : SampleRootTransition(now);
            if (!WriteRoot(current, RootWriter.Snapshot, sequence, now)) return false;
            rootWrittenAt = now;
            if (snap || !SameRootTransform(rootTarget!, root))
            {
                rootTarget = CloneActorFrame(root);
                rootTransition = SameRootTransform(current, root)
                    ? null : new(CloneActorFrame(current), now, Math.Clamp(interval, MinimumRootBlendSeconds, MaximumRootBlendSeconds) * rootDisplay.Smoothing);
            }
            else if (ReferenceEquals(current, rootTarget)) rootTransition = null;
            rootSequence = sequence;
            rootFrameAt = now;
            return true;
        }

        public void AdvanceRoot()
        {
            bool offsetChanged = rootApplied && appliedDisplayOffset != rootDisplay.Offset;
            if ((rootTransition == null && !offsetChanged) || !IsModelReady()) return;
            long now = clock.GetTimestamp();
            if (rootTransition != null) WriteRootTransition(now);
            else WriteRoot(lastLogicalRoot, RootWriter.DisplayOffset, rootSequence, now);
        }

        private bool WriteRootTransition(long now)
        {
            if (now == rootWrittenAt) return true;
            var frame = SampleRootTransition(now);
            if (!WriteRoot(frame, RootWriter.Interpolation, rootSequence, now)) return false;
            rootWrittenAt = now;
            if (ReferenceEquals(frame, rootTarget)) rootTransition = null;
            return true;
        }

        private ActorRootKeyframe SampleRootTransition(long now)
        {
            if (rootTransition is not { } transition) return rootTarget!;
            double elapsed = clock.GetElapsedTime(transition.StartedAt, now).TotalSeconds;
            if (elapsed >= transition.DurationSeconds) return rootTarget!;
            float amount = (float)Math.Max(0, elapsed / transition.DurationSeconds);
            var from = transition.From;
            var to = rootTarget!;
            interpolatedRoot.Position = AaaMirrorFrameInterpolation.LerpVector(from.Position, to.Position, amount);
            interpolatedRoot.Rotation = TimelineMath.LerpAngle(from.Rotation, to.Rotation, amount);
            interpolatedRoot.ModelRotation = from.ModelRotation == to.ModelRotation ? from.ModelRotation
                : Quaternion.Normalize(AaaMirrorFrameInterpolation.BlendRotation(
                    from.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, from.Rotation),
                    to.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, to.Rotation), amount));
            return interpolatedRoot;
        }

        private bool WriteRoot(ActorRootKeyframe root, RootWriter writer, long sequence, long now)
        {
            var display = root;
            if (rootDisplay.Offset != Vector3.Zero)
            {
                CopyRootTransform(root, displayedRoot, root.Position + rootDisplay.Offset);
                display = displayedRoot;
            }
            if (!Root.TryApply(binding, display)) return false;
            CopyRootTransform(root, lastLogicalRoot, root.Position);
            CopyRootTransform(display, lastWrittenRoot, display.Position);
            appliedDisplayOffset = rootDisplay.Offset;
            LastRootWrite = new(writer, sequence, now, LastRootWrite.Count + 1);
            if (editor.ReadRoomActorFrame(actor) is { } state)
                editor.SetRoomActorFrame(actor, state with { Root = CloneActorFrame(lastWrittenRoot) });
            rootApplied = true;
            return true;
        }

        private static void CopyRootTransform(ActorRootKeyframe source, ActorRootKeyframe target, Vector3 position)
        {
            target.Position = position;
            target.Rotation = source.Rotation;
            target.ModelRotation = source.ModelRotation;
        }

        private static bool SameRootTransform(ActorRootKeyframe a, ActorRootKeyframe b) =>
            a.Position == b.Position && a.Rotation == b.Rotation && a.ModelRotation == b.ModelRotation;

        private bool ApplyAnimationState(IReadOnlyList<ActorAnimationKeyframe> clips, IReadOnlyList<ActorAnimationPhase>? phases)
        {
            var next = clips.Where(clip => clip.ActionTimelineId == 0 || hasAnimation(clip.ActionTimelineId))
                .ToDictionary(clip => (clip.Slot, clip.Blend));
            bool ready = true;
            foreach (var (key, old) in animations.ToArray())
                if (!next.ContainsKey(key) && !animationEvents.ContainsKey(key))
                    ready &= ApplyAnimation(new ActorAnimationKeyframe { Slot = old.Slot, Blend = old.Blend }, once: true);
            foreach (var (key, clip) in next)
            {
                animations.TryGetValue(key, out var old);
                bool changedAction = old?.ActionTimelineId != clip.ActionTimelineId;
                long? nativeStartedAt = key.Blend ? null : NativeStartFor(phases, clip);
                bool newOccurrence = nativeStartedAt is { } started &&
                    (!nativeOccurrences.TryGetValue(clip.Slot, out var previous) || previous != (clip.ActionTimelineId, started));
                bool applied = ApplyAnimation(clip, once: clip.ActionTimelineId == 0 || newOccurrence, force: newOccurrence);
                if (applied && newOccurrence) nativeOccurrences[clip.Slot] = (clip.ActionTimelineId, nativeStartedAt!.Value);
                if (applied && (changedAction || newOccurrence))
                {
                    if (old != null) animationEvents.Remove(key);
                    if (clip.ActionTimelineId != 0) phaseAlignments[key] = new(Stopwatch.GetTimestamp());
                }
                ready &= applied;
            }
            return ready;
        }

        internal void ResetNativeOccurrences() => nativeOccurrences.Clear();

        private static long? NativeStartFor(IReadOnlyList<ActorAnimationPhase>? phases, ActorAnimationKeyframe clip)
        {
            if (phases == null || clip.ActionTimelineId == 0) return null;
            foreach (var phase in phases)
                if (!phase.Blend && phase.Slot == clip.Slot && phase.ActionTimelineId == clip.ActionTimelineId)
                    return phase.NativeStartedAtMs;
            return null;
        }

        private void RefreshAnimationPhases(IReadOnlyList<ActorAnimationPhase>? phases)
        {
            if (phaseAlignments.Count == 0) return;
            foreach (var (key, alignment) in phaseAlignments.ToArray())
                phaseAlignments[key] = alignment with { SourceSeconds = null };
            if (phases == null) return;
            foreach (var phase in phases)
            {
                var key = (phase.Slot, phase.Blend);
                if (phaseAlignments.TryGetValue(key, out var alignment) && animations[key].ActionTimelineId == phase.ActionTimelineId)
                    phaseAlignments[key] = alignment with { SourceSeconds = phase.SourceSeconds };
            }
        }

        public void AdvanceAnimationPhases()
        {
            if (phaseAlignments.Count == 0 || !IsModelReady()) return;
            long now = Stopwatch.GetTimestamp();
            foreach (var (key, alignment) in phaseAlignments.ToArray())
            {
                if (Stopwatch.GetElapsedTime(alignment.StartedAt, now) >= TimeSpan.FromSeconds(1))
                {
                    phaseAlignments.Remove(key);
                    continue;
                }
                if (alignment.SourceSeconds is not { } seconds ||
                    alignment.LastAttempt is { } attempt && Stopwatch.GetElapsedTime(attempt, now) < TimeSpan.FromMilliseconds(50)) continue;
                if (editor.actorAnimationDriver.TryPositionActiveMotion(binding, animations[key], seconds)) phaseAlignments.Remove(key);
                else phaseAlignments[key] = alignment with { LastAttempt = now };
            }
        }

        public bool TryApplyAnimationCue(ActorAnimationKeyframe clip, string instance, bool start)
        {
            if (!IsModelReady()) return false;
            var key = (clip.Slot, clip.Blend);
            if (!start && animationEvents.GetValueOrDefault(key) != instance) return true;
            if (start && (clip.ActionTimelineId == 0 || !hasAnimation(clip.ActionTimelineId))) return true;
            if (!ApplyAnimation(clip, once: true, force: true)) return false;
            phaseAlignments.Remove(key);
            if (start) animationEvents[key] = instance;
            else animationEvents.Remove(key);
            return true;
        }

        private bool ApplyAnimation(ActorAnimationKeyframe clip, bool once, bool force = false)
        {
            var key = (clip.Slot, clip.Blend);
            var prior = animations.GetValueOrDefault(key);
            if (!force && prior?.ActionTimelineId == clip.ActionTimelineId)
            {
                if (prior.Speed == clip.Speed) return true;
                if (!editor.actorAnimationDriver.TryApplyTimelineSpeed(binding, clip.ActionTimelineId, clip.Slot, clip.Speed))
                    return false;
                animationApplied = true;
            }
            else if (prior != null || clip.ActionTimelineId != 0)
            {
                bool applied = once ? editor.actorAnimationDriver.TryApplyOnce(binding, clip)
                    : editor.actorAnimationDriver.TryApply(binding, clip);
                if (!applied) return false;
                if (clip.ActionTimelineId != 0)
                {
                    AnimationStarts++;
                    if (prior?.ActionTimelineId == clip.ActionTimelineId) SameAnimationRestarts++;
                }
                animationApplied = true;
            }
            if (clip.ActionTimelineId == 0)
            {
                animations.Remove(key);
                phaseAlignments.Remove(key);
            }
            else animations[key] = CloneActorAnimationFrame(clip);
            return true;
        }

        private bool ApplyParameters(IReadOnlyList<ActorParameterKeyframe> values)
        {
            var driver = editor.parameterDriver;
            if (driver == null) return values.Count == 0;
            var wanted = values.Select(value => value.Channel).ToHashSet();
            foreach (var channel in parameters.Keys.Where(channel => !wanted.Contains(channel)).ToArray())
            {
                driver.Reset(binding, channel);
                parameters.Remove(channel);
            }
            bool ready = true;
            foreach (var value in values)
            {
                if (parameters.TryGetValue(value.Channel, out var before) && before == value.Value) continue;
                if (driver.TryApply(binding, value)) parameters[value.Channel] = value.Value;
                else ready = false;
            }
            return ready;
        }

        private bool ApplyVisibility(bool visible, ActorWeaponVisibility? weapons)
        {
            var appearance = editor.appearanceDriver!;
            if (appliedVisible != visible && appearance.TrySetVisible(binding, visible)) appliedVisible = visible;
            if (weapons == null)
            {
                if (appliedWeapons == null) return appliedVisible == visible;
                if (originalWeapons is { } original && appearance.TryApplyCopiedWeaponVisibility(binding, original))
                    appliedWeapons = originalWeapons = null;
            }
            else if (appliedWeapons != weapons)
            {
                if (originalWeapons == null && appearance.TryReadWeaponVisibility(binding, out var original))
                    originalWeapons = original;
                if (originalWeapons != null && appearance.TryApplyCopiedWeaponVisibility(binding, weapons.Value))
                    appliedWeapons = weapons;
            }
            return appliedVisible == visible && appliedWeapons == weapons;
        }

        private bool ApplyGaze(IReadOnlyList<ActorGazeKeyframe> gaze)
        {
            var pose = new ActorGazePose { Channels = 0 };
            foreach (var channel in gaze)
                if ((localGazeChannels & GazeChannelMask(channel.Channel)) == 0) ApplyManualChannel(pose, channel);
            if (pose.Channels == 0)
            {
                if (gazeApplied && (localGazeChannels == 0 || editor.actorGazeDriver is IActorGazePlaybackDriver))
                    editor.ReleasePlaybackGaze(binding);
                gazeApplied = false;
                return true;
            }
            bool applied = editor.actorGazeDriver.TryApply(binding, pose);
            gazeApplied |= applied;
            return applied;
        }

        private uint localGazeChannels;

        private static uint GazeChannelMask(ActorGazeChannel channel) => channel switch
        {
            ActorGazeChannel.Torso => 1u, ActorGazeChannel.Head => 2u, ActorGazeChannel.Eyes => 4u, _ => 0u
        };

        internal bool TryReadDisplayedGaze(out ActorGazePose pose)
        {
            bool native = editor.actorGazeDriver.TryRead(binding, out pose);
            if (editor.ReadRoomActorFrame(actor) is not { } frame) return native;
            if (!native) pose = new ActorGazePose { Channels = 0 };
            foreach (var channel in frame.Gaze)
            {
                uint mask = GazeChannelMask(channel.Channel);
                if ((localGazeChannels & mask) != 0) continue;
                ApplyManualChannel(pose, channel);
                if (channel.Enabled) pose.ControlledChannels |= mask;
                else pose.ControlledChannels &= ~mask;
            }
            return native || pose.Channels != 0;
        }

        internal bool TryApplyLocalGaze(ActorGazePose pose)
        {
            if (!IsModelReady() || !editor.actorGazeDriver.TryApplyLive(binding, pose)) return false;
            uint enabled = (pose.TorsoEnabled ? 1u : 0u) | (pose.HeadEnabled ? 2u : 0u) | (pose.EyesEnabled ? 4u : 0u);
            localGazeChannels = (localGazeChannels & ~pose.Channels) | (pose.Channels & enabled);
            return true;
        }

        internal void ReleaseLocalGaze()
        {
            if (localGazeChannels == 0) return;
            localGazeChannels = 0;
            editor.actorGazeDriver.Reset(binding);
            gazeApplied = false;
            if (editor.ReadRoomActorFrame(actor) is { } frame) TryUpdateGaze(frame.Gaze);
        }

        public bool TryUpdateGaze(IReadOnlyList<ActorGazeKeyframe> gaze) => IsModelReady() && ApplyGaze(gaze);

        private bool ApplyEyes(NativeEyeKeyframe? frame)
        {
            if (frame == null)
            {
                if (lastEyes != null) eyes?.Reset();
                lastEyes = null;
                return true;
            }
            if (lastEyes != null && SameEyeParameters(lastEyes, frame)) return true;
            eyes ??= editor.nativeEyeDriver.CreatePlaybackSibling();
            if (eyes == null) return false;
            eyes.SetBinding(binding);
            if (!eyes.TryApply(frame)) return false;
            lastEyes = CloneNativeEye(frame);
            return true;
        }

        public bool TryApplyVfxCue(ActorVfxEventKeyframe cue, ActorBinding? target, bool start)
        {
            if (!IsModelReady()) return false;
            if (!start) { editor.actorVfxDriver.ReleaseMirrorEvent(binding, cue.Id); return true; }
            if (cue.TargetMode == ActorVfxTargetMode.CurrentTarget && target == null) return false;
            bool applied = editor.actorVfxDriver.TryPlayMirror(binding, target ?? binding, cue);
            vfxApplied |= applied;
            return applied;
        }

        public bool HasMirrorVfx(string instance) => editor.actorVfxDriver is not OwnedActorVfxDriver owned ||
            owned.HasMirrorEvent(binding, instance);

        public void Release(bool transferToEditor = false)
        {
            if (ReservedByAnother) return;
            if (editor.activeMirrorOutputs.TryGetValue(actor, out var owner))
            {
                if (!ReferenceEquals(owner, this)) return;
                editor.activeMirrorOutputs.Remove(actor);
            }
            editor.SetRoomActorFrame(actor, null);
            if (transferToEditor) editor.AdoptReceivedMirrorPose(actor);
            else editor.ClearReceivedMirrorPose(actor);
            if (!transferToEditor) eyes?.Dispose();
            eyes = null;
            lastEyes = null;
            if (OwnsBinding && !transferToEditor)
            {
                if (appliedMount.HasValue && previousMount is { } originalMount)
                    editor.actorSpawnDriver?.TrySetMount(binding, originalMount);
                if (vfxApplied) editor.actorVfxDriver.ReleaseMirrorEvents(binding);
                if (localGazeChannels != 0) editor.actorGazeDriver.Reset(binding);
                else if (gazeApplied) editor.ReleasePlaybackGaze(binding);
                if (animationApplied) editor.actorAnimationDriver.TryReset(binding);
                foreach (var channel in parameters.Keys) editor.parameterDriver?.Reset(binding, channel);
                if (appliedWeapons != null && originalWeapons is { } original)
                    editor.appearanceDriver?.TryApplyCopiedWeaponVisibility(binding, original);
                if (appliedVisible != null) editor.appearanceDriver?.TrySetVisible(binding, actor.Visible && actor.GroupVisible);
                if (rootApplied) Root.TryReset(binding);
                if (appearanceApplied) editor.appearanceDriver?.Reset(binding);
            }
            animations.Clear();
            animationEvents.Clear();
            phaseAlignments.Clear();
            nativeOccurrences.Clear();
            rootTarget = null;
            appliedDisplayOffset = Vector3.Zero;
            rootTransition = null;
            rootSequence = rootFrameAt = rootWrittenAt = 0;
            parameters.Clear();
            localGazeChannels = 0;
            appearanceApplied = rootApplied = animationApplied = gazeApplied = vfxApplied = false;
            appliedWeapons = originalWeapons = null;
            appliedMount = previousMount = null;
            nextMountAttempt = 0;
            appliedVisible = null;
            pendingPath = null;
            pendingShaders = null;
            nextAppearanceExtraAt = 0;
        }
    }
}
