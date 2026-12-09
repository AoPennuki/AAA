#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

// Bind a v3 playback stream to a host-owned AAA mirror actor. Call on the controller thread.
public sealed class AaaMirrorActorTarget(TimelineController editor, TimelineActorEntity actor,
    Func<string> readLocalRig, Func<Guid, ActorBinding?> resolveRole, Func<ushort, bool>? hasAnimation = null,
    TimeProvider? clock = null) : IMirrorActorTarget
{
    private const int ImpactVisibleMs = 100;
    private const int MaxRecordedOneShotMs = 450;
    private const int ImpactReadyTimeoutMs = 1500;
    private const int ImpactTargetTimeoutMs = 1500;
    private readonly record struct LinkedActorIdentity(ActorBindingIdentity Actor, nint Address, long Generation);
    private readonly record struct GazeBinding(LinkedActorIdentity? Target, ulong? NativeId);
    private readonly record struct StartedVfx(AaaActiveVfx Effect, LinkedActorIdentity? Target,
        long? CasterModel, long? TargetModel, long ImpactReadyDeadline = 0, long? RunningSince = null,
        int? RecordedLengthMs = null, bool ReusesNativeEffect = false);
    private readonly record struct PendingVfxStart(AaaActiveVfx Effect, long Deadline, int? RecordedLengthMs = null);
    private readonly Dictionary<string, PendingVfxStart> pendingVfxStarts = new(StringComparer.Ordinal);
    private readonly HashSet<string> playedVfxStarts = new(StringComparer.Ordinal);
    private readonly Queue<string> recentVfxStarts = new();

    private readonly TimelineController.MirrorActorOutput output = editor.CreateMirrorActorOutput(actor, hasAnimation, clock);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly AaaRemotePoseMapping remotePose = new();
    private Dictionary<string, AaaActiveVfx> desiredVfx = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StartedVfx> startedVfx = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StartedVfx> linkedVfxCues = new(StringComparer.Ordinal);
    private IReadOnlyList<AaaGaze> sharedGaze = [];
    private Dictionary<Guid, GazeBinding>? gazeBindings;
    private MirrorActorProfile? profile;
    private long profileRevision;
    private bool hasFrame;
    private bool wroteRootInFrame;
    private long vfxFrameSequence;
    private long vfxCueSequence;
    private long? transientRecoveryFloor;

    internal ActorRootKeyframe? DecodedRoot { get; private set; }
    internal ActorRootKeyframe? WrittenRoot => output.LastWrittenRoot;
    internal TimelineController.MirrorActorOutput.RootWriteEvidence RootWrite => output.LastRootWrite;
    internal void SetOwnRootDisplay(MirrorRootDisplay settings) => output.SetRootDisplay(settings);
    internal ActorRootKeyframe? ReadNativeRoot() => output.ReadNativeRoot();
    internal (long Starts, long Restarts) ReadAnimationCounts() => (output.AnimationStarts, output.SameAnimationRestarts);
    internal bool BindingIsCurrent => output.BindingIsCurrent;
    internal MirrorActorProfile? AppliedProfile => profile;
    internal bool IsRemoteCarrier => output.IsRemoteCarrier;
    internal Func<bool>? VerifyRemoteRole { private get; init; }
    private bool RemoteRoleIsCurrent => VerifyRemoteRole?.Invoke() != false;
    internal bool TryReserve() => output.TryReserveTarget();
    internal void ReleaseReservation() => output.ReleaseTargetReservation();
    internal bool CanReceiveLinkedEffects(string? loadedLayout, long revision) => loadedLayout != null && hasFrame &&
        profile?.LayoutId == loadedLayout && profileRevision == revision && output.IsModelReady();

    public bool TryBeginProfile(MirrorActorProfile incoming, long revision)
    {
        if (!RemoteRoleIsCurrent) return false;
        bool sameAppearance = profile is { } existing && output.BindingIsCurrent &&
            existing.LayoutId == incoming.LayoutId && JsonElement.DeepEquals(existing.Appearance, incoming.Appearance);
        bool reuseAppearance = sameAppearance && (output.IsRemoteCarrier ||
            profile!.RigId == incoming.RigId && profile.Bones.SequenceEqual(incoming.Bones));
        if (!reuseAppearance)
        {
            if (!output.TryBeginProfile(AaaMirrorPayloads.ReadAppearance(incoming))) return false;
            if (output.IsRemoteCarrier) ResetGazeFrames(preserveTargets: true);
            else ResetEffects();
        }
        if (output.IsRemoteCarrier)
        {
            if (!CanReuseSourceRest(profile, incoming))
            {
                remotePose.Reset();
                sourceNativeRig = null;
            }
            else if (!reuseAppearance) remotePose.ResetDestination();
        }
        cachedFrame = cachedFollowing = null;
        cachedMapped = cachedMappedFollowing = null;
        if (profileRevision != revision)
        {
            output.ResetNativeOccurrences();
            lastRemoteSnapshot = null;
        }
        profile = incoming;
        profileRevision = revision;
        return true;
    }

    private static bool CanReuseSourceRest(MirrorActorProfile? previous, MirrorActorProfile incoming)
    {
        if (previous == null || previous.RoleId != incoming.RoleId || previous.LayoutId != incoming.LayoutId ||
            previous.RigId != incoming.RigId || previous.NativeKind != incoming.NativeKind || previous.NativeNpc != incoming.NativeNpc)
            return false;

        // The rig ID describes the bone manifest, not bone rest proportions. Only shader values may differ.
        return SameAppearanceField("Character") && SameAppearanceField("Runtime") && SameAppearanceField("DataPath");

        bool SameAppearanceField(string property)
        {
            bool hadField = previous.Appearance.TryGetProperty(property, out var prior);
            bool hasField = incoming.Appearance.TryGetProperty(property, out var current);
            return hadField == hasField && (!hadField || JsonElement.DeepEquals(prior, current));
        }
    }

    public bool IsModelReady(long revision) => RemoteRoleIsCurrent && profile != null &&
        revision == profileRevision && output.IsModelReady();

    public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => ApplyFrame(frame, null, 0, sequence, false);

    public bool TryApplyBufferedFrame(MirrorActorFrame before, MirrorActorFrame? after, float amount, long sequence) =>
        ApplyFrame(before, after, amount, sequence, true);

    public void OfferSkippedAnimationFrames(long previousAt, IReadOnlyList<MirrorActorFrame> skipped, MirrorActorFrame resumed)
    {
        if (resumed.PoseMode || resumed.SampleTimeMs is not { } resumedAt || !RemoteRoleIsCurrent ||
            skipped.Any(frame => frame.PoseMode || frame.SampleTimeMs == null)) return;
        var (resumedClips, resumedPhases) = AaaMirrorPayloads.ReadAnimationState(resumed);
        var occupiedSlots = resumedPhases.Where(phase => phase.NativeStartedAtMs.HasValue)
            .Select(phase => phase.Slot).ToHashSet();
        var pending = new Dictionary<uint, (ActorAnimationKeyframe Clip, long StartedAt)>();
        foreach (var frame in skipped)
        {
            IReadOnlyList<ActorAnimationKeyframe> clips;
            IReadOnlyList<ActorAnimationPhase> phases;
            try { (clips, phases) = AaaMirrorPayloads.ReadAnimationState(frame); }
            catch (Exception error) when (error is InvalidDataException or JsonException)
            {
                pending.Clear();
                continue;
            }
            ObserveEnd(frame.SampleTimeMs!.Value, clips, phases);
            foreach (var phase in phases)
                if (phase.NativeStartedAtMs is { } started && started > previousAt && !occupiedSlots.Contains(phase.Slot) &&
                    clips.FirstOrDefault(clip => !clip.Blend && clip.Slot == phase.Slot &&
                        clip.ActionTimelineId == phase.ActionTimelineId) is { } observed)
                    pending.TryAdd(phase.Slot, (observed, started));
        }
        ObserveEnd(resumedAt, resumedClips, resumedPhases);

        void ObserveEnd(long at, IReadOnlyList<ActorAnimationKeyframe> clips, IReadOnlyList<ActorAnimationPhase> phases)
        {
            foreach (var (slot, action) in pending)
            {
                bool sameClip = clips.Any(clip => !clip.Blend && clip.Slot == slot &&
                    clip.ActionTimelineId == action.Clip.ActionTimelineId);
                bool newerOccurrence = phases.Any(phase => !phase.Blend && phase.Slot == slot &&
                    phase.NativeStartedAtMs > action.StartedAt);
                if (sameClip && !newerOccurrence) continue;

                pending.Remove(slot);
                long duration = at - action.StartedAt;
                if (duration is > 0 and <= NativeAnimationObservations.MaxPulseDurationMs)
                    output.EnqueueNativeAnimationPulse(action.Clip, (int)duration, action.StartedAt);
            }
        }
    }

    private MirrorActorFrame? cachedFrame, cachedFollowing;
    private (MirrorActorFrame Frame, long Sequence, long Model)? lastRemoteSnapshot;
    private AaaMappedFrame? cachedMapped, cachedMappedFollowing;
    private string? cachedRig;
    private ActorBoneRigIdentity? cachedNativeRig;
    private ActorBoneRigIdentity? sourceNativeRig;
    private MirrorActorFrame? latestGazeFrame;
    private IReadOnlyList<AaaGaze> latestGaze = [];

    public void OfferLatestFrame(MirrorActorFrame frame)
    {
        if (ReferenceEquals(frame, latestGazeFrame)) return;
        latestGaze = AaaMirrorPayloads.ReadLatestGaze(frame);
        latestGazeFrame = frame;
    }

    private bool ApplyFrame(MirrorActorFrame frame, MirrorActorFrame? following, float amount, long sequence, bool buffered)
    {
        if (profile == null || !RemoteRoleIsCurrent) return false;
        bool posed = NeedsRig(frame) || following != null && NeedsRig(following);
        bool remoteWithPose = output.IsRemoteCarrier && posed;
        if (remoteWithPose)
        {
            var currentRig = editor.ReadRemoteRigMarker(actor);
            if (currentRig != cachedNativeRig)
            {
                cachedNativeRig = currentRig;
                cachedFrame = cachedFollowing = null;
                remotePose.ResetDestination();
            }
        }
        string localRig = !posed ? profile.RigId :
            buffered && ReferenceEquals(cachedFrame, frame) && ReferenceEquals(cachedFollowing, following) && cachedRig != null &&
                (cachedRig.Length != 0 || !output.IsRemoteCarrier)
                ? cachedRig : readLocalRig();
        if (cachedRig != localRig)
        {
            cachedFrame = cachedFollowing = null;
            cachedRig = localRig;
            if (remoteWithPose) remotePose.ResetDestination();
        }
        bool remapRemote = remoteWithPose && cachedNativeRig.HasValue && localRig.Length != 0 &&
            (localRig != profile.RigId || cachedNativeRig != sourceNativeRig) && remotePose.HasSource;
        string decodeRig = remapRemote ? profile.RigId : localRig;
        static bool NeedsRig(MirrorActorFrame sample) => sample.PoseMode && (sample.Bones.Count != 0 || sample.IkTargets.Count != 0);
        Dictionary<Guid, GazeBinding>? frameBindings = null;
        var mapped = Decode(frame, ref cachedFrame, ref cachedMapped);
        if (following != null && amount > 0)
            mapped = AaaMirrorFrameInterpolation.Sample(mapped, Decode(following, ref cachedFollowing, ref cachedMappedFollowing), amount);
        IReadOnlyList<AaaGaze> legacy = buffered && latestGazeFrame != null ? latestGaze : mapped.SharedGaze;
        uint localTargetChannels = 0;
        foreach (var channel in legacy)
            if (channel.LocalRoomTarget) localTargetChannels |= 1u << (int)channel.Channel;
        if (localTargetChannels != 0)
            mapped = mapped with
            {
                HeadRotation = (localTargetChannels & (1u << (int)ActorGazeChannel.Head)) != 0 ? null : mapped.HeadRotation,
                RenderedGaze = mapped.RenderedGaze.Where(item => (localTargetChannels & ActorRenderedGaze.ChannelMask(item.Joint)) == 0).ToArray(),
                FaceControls = (localTargetChannels & (1u << (int)ActorGazeChannel.Eyes)) != 0
                    ? mapped.FaceControls.Where(item => !ActorFaceControls.IsEyeball(item.Control)).ToArray()
                    : mapped.FaceControls,
            };
        uint renderedChannels = mapped.RenderedGazeMask();
        bool NeedsLegacyGaze(ActorGazeChannel channel) => (renderedChannels & (1u << (int)channel)) == 0;
        if (mapped.Gaze.Any(channel => !NeedsLegacyGaze(channel.Channel)))
            mapped = mapped with { Gaze = mapped.Gaze.Where(channel => NeedsLegacyGaze(channel.Channel)).ToArray() };
        if (legacy.Any(channel => !NeedsLegacyGaze(channel.Channel)))
            legacy = legacy.Where(channel => NeedsLegacyGaze(channel.Channel)).ToArray();
        if (buffered && latestGazeFrame != null)
        {
            mapped = mapped with { Gaze = AaaMirrorPayloads.BindGaze(legacy, BindFrameGaze) };
        }
        else if (buffered && legacy.Any(channel => channel.TargetRole.HasValue))
        {
            var linked = AaaMirrorPayloads.BindGaze(legacy, BindFrameGaze);
            var gaze = mapped.Gaze.Select(channel => legacy.Any(raw => raw.Channel == channel.Channel && raw.TargetRole.HasValue)
                ? linked.FirstOrDefault(value => value.Channel == channel.Channel) ?? channel : channel).ToArray();
            mapped = mapped with { Gaze = gaze };
        }
        mapped = mapped with { SharedGaze = legacy };
        AaaMappedFrame Decode(MirrorActorFrame raw, ref MirrorActorFrame? key, ref AaaMappedFrame? cached)
        {
            if (!buffered) return AaaMirrorPayloads.ReadFrame(profile, raw, decodeRig, BindFrameGaze);
            if (ReferenceEquals(key, raw) && cached != null) return cached;
            key = raw;
            return cached = AaaMirrorPayloads.ReadFrame(profile, raw, decodeRig, _ => null);
        }
        DecodedRoot = mapped.Root;
        long before = output.LastRootWrite.Count;
        bool applied = output.TryApplyState(mapped.Root, mapped.Animation, mapped.Visible, mapped.Parameters, mapped.Weapons,
            mapped.Eyes, mapped.Gaze, mapped.AnimationPhases, buffered ? 0 : sequence, allowPartial: buffered,
            mount: mapped.Mount ?? (mapped.MountId is { } id ? new ActorMountFrame(id, 0, 1) : null),
            rebindGaze: HasNewGazeTargets(frameBindings));
        wroteRootInFrame = output.LastRootWrite.Count != before;
        if (!applied) return false;
        if (remoteWithPose)
        {
            if (cachedNativeRig == null || cachedNativeRig != editor.ReadRemoteRigMarker(actor))
                mapped = AaaRemotePoseMapping.WithoutPose(mapped);
            else if (remapRemote)
                mapped = remotePose.Apply(mapped, ReadBoneRest);
            else if (localRig == profile.RigId)
            {
                remotePose.ObserveSource(mapped, ReadBoneRest);
                if (remotePose.HasSource) sourceNativeRig ??= cachedNativeRig;
            }
        }
        bool poseReady = AaaMirrorPayloads.TryApplyPose(editor, actor, mapped, output.LocalGazeChannels);
        if (!poseReady && !buffered) return false;
        lastRemoteSnapshot = !buffered && output.ReadRemoteModelRevision() is { } model ? (frame, sequence, model) : null;
        editor.SetRoomActorFrame(actor, mapped with { Root = WrittenRoot ?? mapped.Root });
        if (actor.Binding.LocalEntityGeneration != 0)
            editor.LocalRoomEntities?.SetRemotePresentationVisibility(actor.Binding, mapped.Visible);
        sharedGaze = mapped.SharedGaze;
        gazeBindings = frameBindings;
        hasFrame = true;
        if (!DutyProjectionLayout.IsProjection(profile.LayoutId) && mapped.ActiveVfx is { } active && sequence >= vfxCueSequence && sequence > vfxFrameSequence)
        {
            desiredVfx = active.Where(effect => output.CanPlayMirrorVfxAsset(effect.Asset))
                .ToDictionary(effect => effect.Instance, StringComparer.Ordinal);
            vfxFrameSequence = sequence;
        }
        return true;

        RemoteBoneRest? ReadBoneRest(ActorBoneId bone) => editor.ReadRemoteBoneRest(actor, bone);

        ulong? BindFrameGaze(Guid role)
        {
            frameBindings ??= [];
            if (!frameBindings.TryGetValue(role, out var result))
                frameBindings[role] = result = ResolveGaze(role);
            return result.NativeId;
        }
    }

    public void ResetTransientRecovery(long? completedThrough)
    {
        transientRecoveryFloor = completedThrough;
        output.DiscardNativeSnapshotFallbacks();
        foreach (var (id, pulse) in pendingVfxStarts.ToArray())
            if (pulse.Effect.NativeStartedAtMs.HasValue) pendingVfxStarts.Remove(id);
        foreach (var (id, effect) in startedVfx.ToArray())
            if (effect.Effect.NativeStartedAtMs.HasValue)
                startedVfx[id] = effect with { ImpactReadyDeadline = 0 };
    }

    public bool TryApplyCue(MirrorActorCue cue, long revision)
    {
        if (!RemoteRoleIsCurrent) return false;
        if (cue.Kind is MirrorActorCueKind.AnimationStart or MirrorActorCueKind.AnimationStop)
        {
            if (AaaMirrorPayloads.ReadNativeSnapshotFallbackMs(cue) is { } fallbackDuration)
            {
                if (transientRecoveryFloor is not { } floor || cue.SampleTimeMs <= floor) return true;
                var completed = AaaMirrorPayloads.ReadAnimationCue(cue with { Kind = MirrorActorCueKind.AnimationStart });
                return output.EnqueueNativeAnimationPulse(completed, fallbackDuration, cue.SampleTimeMs - fallbackDuration,
                    snapshotFallback: true);
            }
            var animation = AaaMirrorPayloads.ReadAnimationCue(cue);
            return AaaMirrorPayloads.ReadNativePresentationMs(cue) is { } duration
                ? output.EnqueueNativeAnimationPulse(animation, duration, cue.SampleTimeMs)
                : output.TryApplyAnimationCue(animation, cue.Instance, cue.Kind == MirrorActorCueKind.AnimationStart, cue.SampleTimeMs);
        }
        var (effect, stateSequence) = AaaMirrorPayloads.ReadVfxChange(cue);
        if (DutyProjectionLayout.IsProjection(profile?.LayoutId)) return true;
        bool start = cue.Kind == MirrorActorCueKind.VfxStart;
        if (start && !output.CanPlayMirrorVfxAsset(effect.Asset)) return true;
        if (stateSequence is not { } sequence) return TryApplyLegacyVfx(effect, start);
        if (start && effect.NativeStartedAtMs is { } beganAt &&
            (transientRecoveryFloor is not { } baseline || beganAt <= baseline)) return true;
        // A start and stop can both arrive without an active snapshot in between.
        if (start && !playedVfxStarts.Contains(effect.Instance) && pendingVfxStarts.Count < 256)
            pendingVfxStarts.TryAdd(effect.Instance, new(effect, ReadClockMs() + ImpactTargetTimeoutMs));
        if (!start && effect.NativeStartedAtMs is { } nativeStart && cue.SampleTimeMs is { } nativeEnd && nativeEnd >= nativeStart)
            ApplyRecordedVfxEnd(effect, nativeEnd - nativeStart);
        if (sequence <= vfxFrameSequence || sequence < vfxCueSequence) return true;
        if (start) desiredVfx[effect.Instance] = effect;
        else desiredVfx.Remove(effect.Instance);
        vfxCueSequence = sequence;
        return true;
    }

    private void ApplyRecordedVfxEnd(AaaActiveVfx effect, long observedMs)
    {
        string id = effect.Instance;
        int? shortLength = observedMs <= MaxRecordedOneShotMs ? (int)Math.Max(1, observedMs) : null;
        if (pendingVfxStarts.TryGetValue(id, out var pending) && pending.Effect == effect)
        {
            if (shortLength.HasValue) pendingVfxStarts[id] = pending with { RecordedLengthMs = shortLength };
            else pendingVfxStarts.Remove(id);
        }
        if (startedVfx.TryGetValue(id, out var running) && running.Effect == effect)
            startedVfx[id] = running with
            {
                RecordedLengthMs = shortLength,
                ImpactReadyDeadline = shortLength.HasValue ? running.ImpactReadyDeadline : 0
            };
    }

    public void Advance()
    {
        if (!RemoteRoleIsCurrent) return;
        long? casterModel = output.ReadRemoteModelRevision();
        if (lastRemoteSnapshot is { } prior && casterModel is { } model && model != prior.Model)
            ApplyFrame(prior.Frame, null, 0, prior.Sequence, buffered: false);
        if (!wroteRootInFrame) output.AdvanceRoot();
        wroteRootInFrame = false;
        output.AdvanceAnimationPhases();
        AdvanceLinkedGaze();
        long now = ReadClockMs();
        foreach (var (id, started) in startedVfx.ToArray())
        {
            var target = ResolveVfxTarget(started.Effect);
            if (started.Target == Identity(target) && !ModelChanged(started, target, casterModel))
            {
                if (started.Effect == desiredVfx.GetValueOrDefault(id))
                {
                    if (!started.RunningSince.HasValue) KeepImpactPlaying(id, started, now);
                    continue;
                }
                if (KeepImpactPlaying(id, started, now)) continue;
            }
            if (started.ReusesNativeEffect || StopVfx(started.Effect)) startedVfx.Remove(id);
        }
        foreach (var (id, effect) in desiredVfx)
        {
            if (startedVfx.ContainsKey(id)) continue;
            Start(id, effect, shortImpact: false, pendingVfxStarts.GetValueOrDefault(id).RecordedLengthMs);
        }
        foreach (var (id, pending) in pendingVfxStarts.ToArray())
            if (pending.Deadline <= now || startedVfx.ContainsKey(id) ||
                Start(id, pending.Effect, shortImpact: true, pending.RecordedLengthMs))
                pendingVfxStarts.Remove(id);
        foreach (var (id, cue) in linkedVfxCues.ToArray())
        {
            var target = ResolveVfxTarget(cue.Effect);
            if (!output.HasMirrorVfx(id) ||
                (cue.Target != Identity(target) || ModelChanged(cue, target, casterModel)) && StopVfx(cue.Effect))
                linkedVfxCues.Remove(id);
        }

        bool Start(string id, AaaActiveVfx effect, bool shortImpact, int? recordedLengthMs)
        {
            var target = ResolveVfxTarget(effect);
            var match = effect.TargetRole == null && effect.NativeSelfStartedAtMs is { } captured &&
                !desiredVfx.Values.Any(CompetesForNativeEffect) && !pendingVfxStarts.Values.Any(pulse => CompetesForNativeEffect(pulse.Effect))
                ? output.MatchMirrorAnimationVfx(effect.Asset, captured) : NativeMirrorAnimationVfx.Match.NoMatch;
            if (match == NativeMirrorAnimationVfx.Match.AwaitingNativeResource) return false;
            bool reuseNative = match == NativeMirrorAnimationVfx.Match.ReuseNative;
            if (!reuseNative && !output.TryApplyVfxCue(effect.ToKeyframe(), target, start: true)) return false;
            bool observeReadiness = shortImpact || effect.NativeStartedAtMs.HasValue;
            startedVfx.Add(id, new(effect, Identity(target), casterModel, ReadTargetModel(target),
                observeReadiness ? now + ImpactReadyTimeoutMs : 0, observeReadiness && reuseNative ? now : null,
                recordedLengthMs, reuseNative));

            bool CompetesForNativeEffect(AaaActiveVfx other) => other.Instance != id && other.Asset == effect.Asset &&
                other.TargetRole == null && other.NativeSelfStartedAtMs is { } otherAt && effect.NativeSelfStartedAtMs is { } thisAt &&
                Math.Abs(otherAt - thisAt) <= NativeMirrorAnimationVfx.SourceToleranceMs;
            if (playedVfxStarts.Add(id))
            {
                recentVfxStarts.Enqueue(id);
                if (recentVfxStarts.Count > 512) playedVfxStarts.Remove(recentVfxStarts.Dequeue());
            }
            return true;
        }
    }

    private long ReadClockMs() => (long)time.GetElapsedTime(0, time.GetTimestamp()).TotalMilliseconds;

    private bool KeepImpactPlaying(string id, StartedVfx started, long now)
    {
        if (started.ImpactReadyDeadline == 0) return false;
        int duration = started.RecordedLengthMs ?? ImpactVisibleMs;
        if (started.ReusesNativeEffect) return now - started.RunningSince < duration;
        var stage = output.ReadMirrorVfxStage(id);
        if (stage is SceneVfxStage.WaitingResource or SceneVfxStage.WaitingStart)
            return started.RunningSince == null && now < started.ImpactReadyDeadline;
        if (stage is not (SceneVfxStage.Running or null)) return false;
        if (started.RunningSince is { } since) return now - since < duration;
        if (now >= started.ImpactReadyDeadline) return false;
        startedVfx[id] = started with { RunningSince = now };
        return true;
    }

    private long? ReadTargetModel(ActorBinding? target) => target == null ? null : output.ReadRemoteModelRevision(target);

    private bool ModelChanged(StartedVfx effect, ActorBinding? target, long? casterModel) =>
        casterModel is { } caster && effect.CasterModel is { } previousCaster && caster != previousCaster ||
        ReadTargetModel(target) is { } model && effect.TargetModel is { } previousTarget && model != previousTarget;

    private void AdvanceLinkedGaze()
    {
        if (gazeBindings == null) return;
        Dictionary<Guid, GazeBinding>? updated = null;
        foreach (var (role, previous) in gazeBindings)
        {
            var current = ResolveGaze(role);
            if (current != previous) (updated ??= new(gazeBindings))[role] = current;
        }
        if (updated == null) return;
        var gaze = AaaMirrorPayloads.BindGaze(sharedGaze, role => updated[role].NativeId);
        if (!output.TryUpdateGaze(gaze, rebindTargets: HasNewGazeTargets(updated))) return;
        gazeBindings = updated;
        if (editor.ReadRoomActorFrame(actor) is { } frame) editor.SetRoomActorFrame(actor, frame with { Gaze = gaze });
    }

    private GazeBinding ResolveGaze(Guid role)
    {
        var target = resolveRole(role);
        var identity = Identity(target);
        return new(identity, target == null ? null : output.ResolveGazeTarget(target));
    }

    private bool HasNewGazeTargets(Dictionary<Guid, GazeBinding>? current) =>
        current != null && gazeBindings != null && current.Any(pair =>
            pair.Value.Target is { Generation: not 0 } target && pair.Value.NativeId.HasValue &&
            gazeBindings.GetValueOrDefault(pair.Key).Target != target);

    private static LinkedActorIdentity? Identity(ActorBinding? binding)
    {
        if (binding == null) return null;
        var actor = ActorBindingIdentity.From(binding);
        return binding.LocalEntityGeneration == 0 ? new(actor, 0, 0) :
            new(actor with { Name = "" }, binding.NativeAddress, binding.LocalEntityGeneration);
    }

    private ActorBinding? ResolveVfxTarget(AaaActiveVfx effect) =>
        effect.TargetRole is { } role && resolveRole(role) is { } binding &&
        output.ResolveGazeTarget(binding).HasValue ? binding : null;

    private bool TryApplyLegacyVfx(AaaActiveVfx effect, bool start)
    {
        if (!start)
        {
            if (!StopVfx(effect)) return false;
            linkedVfxCues.Remove(effect.Instance);
            return true;
        }
        var target = ResolveVfxTarget(effect);
        if (!output.TryApplyVfxCue(effect.ToKeyframe(), target, start: true)) return false;
        if (target != null) linkedVfxCues[effect.Instance] = new(effect, Identity(target),
            output.ReadRemoteModelRevision(), ReadTargetModel(target));
        return true;
    }

    private bool StopVfx(AaaActiveVfx effect) => output.TryApplyVfxCue(effect.ToKeyframe(), null, start: false);

    private bool transferring;
    internal void TakeControl() => transferring = true;

    internal bool TryRetain()
    {
        if (transferring) return true;
        if (!hasFrame || !BindingIsCurrent || profile == null || !editor.TryRetainRoomActor(actor, AaaMirrorPayloads.ReadAppearance(profile)))
            return false;
        TakeControl();
        return true;
    }

    public void Release()
    {
        output.Release(transferring);
        transferring = false;
        ResetEffects();
        remotePose.Reset();
        cachedNativeRig = null;
        sourceNativeRig = null;
        lastRemoteSnapshot = null;
        profile = null;
        profileRevision = 0;
        transientRecoveryFloor = null;
    }

    private void ResetGazeFrames(bool preserveTargets = false)
    {
        latestGazeFrame = null;
        latestGaze = [];
        sharedGaze = [];
        if (!preserveTargets) gazeBindings = null;
        hasFrame = false;
    }

    private void ResetEffects()
    {
        ResetGazeFrames();
        desiredVfx.Clear();
        startedVfx.Clear();
        linkedVfxCues.Clear();
        pendingVfxStarts.Clear();
        playedVfxStarts.Clear();
        recentVfxStarts.Clear();
        vfxFrameSequence = vfxCueSequence = 0;
    }
}
