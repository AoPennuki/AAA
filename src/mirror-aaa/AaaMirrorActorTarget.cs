#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

// Bind a v3 playback stream to a host-owned AAA mirror actor. Call on the controller thread.
public sealed class AaaMirrorActorTarget(TimelineController editor, TimelineActorEntity actor,
    Func<string> readLocalRig, Func<Guid, ActorBinding?> resolveRole, Func<ushort, bool>? hasAnimation = null,
    TimeProvider? clock = null) : IMirrorActorTarget
{
    private readonly record struct GazeBinding(ActorBindingIdentity? Target, ulong? NativeId);
    private readonly record struct StartedVfx(AaaActiveVfx Effect, ActorBindingIdentity? Target, long KeepUntil = 0);
    private readonly Dictionary<string, (AaaActiveVfx Effect, long Deadline)> pendingVfxStarts = new(StringComparer.Ordinal);
    private readonly HashSet<string> playedVfxStarts = new(StringComparer.Ordinal);
    private readonly Queue<string> recentVfxStarts = new();

    private readonly TimelineController.MirrorActorOutput output = editor.CreateMirrorActorOutput(actor, hasAnimation, clock);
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

    internal ActorRootKeyframe? DecodedRoot { get; private set; }
    internal ActorRootKeyframe? WrittenRoot => output.LastWrittenRoot;
    internal TimelineController.MirrorActorOutput.RootWriteEvidence RootWrite => output.LastRootWrite;
    internal void SetOwnRootDisplay(MirrorRootDisplay settings) => output.SetRootDisplay(settings);
    internal ActorRootKeyframe? ReadNativeRoot() => output.ReadNativeRoot();
    internal (long Starts, long Restarts) ReadAnimationCounts() => (output.AnimationStarts, output.SameAnimationRestarts);
    internal bool BindingIsCurrent => output.BindingIsCurrent;
    internal bool TryReserve() => output.TryReserveTarget();
    internal void ReleaseReservation() => output.ReleaseTargetReservation();
    internal bool CanReceiveLinkedEffects(string? loadedLayout, long revision) => loadedLayout != null && hasFrame &&
        profile?.LayoutId == loadedLayout && profileRevision == revision && output.IsModelReady();

    public bool TryBeginProfile(MirrorActorProfile incoming, long revision)
    {
        bool sameNativeProfile = profile is { } existing && output.BindingIsCurrent &&
            existing.LayoutId == incoming.LayoutId && existing.RigId == incoming.RigId &&
            existing.Bones.SequenceEqual(incoming.Bones) && JsonElement.DeepEquals(existing.Appearance, incoming.Appearance);
        if (!sameNativeProfile)
        {
            if (!output.TryBeginProfile(AaaMirrorPayloads.ReadAppearance(incoming))) return false;
            ResetEffects();
        }
        cachedFrame = cachedFollowing = null;
        cachedMapped = cachedMappedFollowing = null;
        if (profileRevision != revision) output.ResetNativeOccurrences();
        profile = incoming;
        profileRevision = revision;
        return true;
    }

    public bool IsModelReady(long revision) => profile != null && revision == profileRevision && output.IsModelReady();

    public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => ApplyFrame(frame, null, 0, sequence, false);

    public bool TryApplyBufferedFrame(MirrorActorFrame before, MirrorActorFrame? after, float amount, long sequence) =>
        ApplyFrame(before, after, amount, sequence, true);

    private MirrorActorFrame? cachedFrame, cachedFollowing;
    private AaaMappedFrame? cachedMapped, cachedMappedFollowing;
    private string? cachedRig;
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
        if (profile == null) return false;
        bool posed = NeedsRig(frame) || following != null && NeedsRig(following);
        string localRig = !posed ? profile.RigId :
            buffered && ReferenceEquals(cachedFrame, frame) && ReferenceEquals(cachedFollowing, following) && cachedRig != null
                ? cachedRig : readLocalRig();
        if (cachedRig != localRig) { cachedFrame = cachedFollowing = null; cachedRig = localRig; }
        static bool NeedsRig(MirrorActorFrame sample) => sample.PoseMode && (sample.Bones.Count != 0 || sample.IkTargets.Count != 0);
        Dictionary<Guid, GazeBinding>? frameBindings = null;
        var mapped = Decode(frame, ref cachedFrame, ref cachedMapped);
        if (following != null && amount > 0)
            mapped = AaaMirrorFrameInterpolation.Sample(mapped, Decode(following, ref cachedFollowing, ref cachedMappedFollowing), amount);
        if (buffered && latestGazeFrame != null)
        {
            mapped = mapped with { Gaze = AaaMirrorPayloads.BindGaze(latestGaze, BindFrameGaze), SharedGaze = latestGaze };
        }
        else if (buffered && mapped.SharedGaze.Any(channel => channel.TargetRole.HasValue))
        {
            var linked = AaaMirrorPayloads.BindGaze(mapped.SharedGaze, BindFrameGaze);
            var gaze = mapped.Gaze.Select(channel => channel.NativeMode == 1
                ? linked.FirstOrDefault(value => value.Channel == channel.Channel) ?? channel : channel).ToArray();
            mapped = mapped with { Gaze = gaze };
        }
        AaaMappedFrame Decode(MirrorActorFrame raw, ref MirrorActorFrame? key, ref AaaMappedFrame? cached)
        {
            if (!buffered) return AaaMirrorPayloads.ReadFrame(profile, raw, localRig, BindFrameGaze);
            if (ReferenceEquals(key, raw) && cached != null) return cached;
            key = raw;
            return cached = AaaMirrorPayloads.ReadFrame(profile, raw, localRig, _ => null);
        }
        DecodedRoot = mapped.Root;
        long before = output.LastRootWrite.Count;
        bool applied = output.TryApplyState(mapped.Root, mapped.Animation, mapped.Visible, mapped.Parameters, mapped.Weapons,
            mapped.Eyes, mapped.Gaze, mapped.AnimationPhases, buffered ? 0 : sequence, allowPartial: buffered,
            mount: mapped.Mount ?? (mapped.MountId is { } id ? new ActorMountFrame(id, 0, 1) : null));
        wroteRootInFrame = output.LastRootWrite.Count != before;
        if (!applied) return false;
        bool poseReady = AaaMirrorPayloads.TryApplyPose(editor, actor, mapped);
        if (!poseReady && !buffered) return false;
        editor.SetRoomActorFrame(actor, mapped with { Root = WrittenRoot ?? mapped.Root });
        sharedGaze = mapped.SharedGaze;
        gazeBindings = frameBindings;
        hasFrame = true;
        if (mapped.ActiveVfx is { } active && sequence >= vfxCueSequence && sequence > vfxFrameSequence)
        {
            desiredVfx = active.ToDictionary(effect => effect.Instance, StringComparer.Ordinal);
            vfxFrameSequence = sequence;
        }
        return true;

        ulong? BindFrameGaze(Guid role)
        {
            frameBindings ??= [];
            if (!frameBindings.TryGetValue(role, out var result))
                frameBindings[role] = result = ResolveGaze(role);
            return result.NativeId;
        }
    }

    public bool TryApplyCue(MirrorActorCue cue, long revision)
    {
        if (cue.Kind is MirrorActorCueKind.AnimationStart or MirrorActorCueKind.AnimationStop)
            return output.TryApplyAnimationCue(AaaMirrorPayloads.ReadAnimationCue(cue), cue.Instance,
                cue.Kind == MirrorActorCueKind.AnimationStart);
        var (effect, stateSequence) = AaaMirrorPayloads.ReadVfxChange(cue);
        bool start = cue.Kind == MirrorActorCueKind.VfxStart;
        if (stateSequence is not { } sequence) return TryApplyLegacyVfx(effect, start);
        // A short-lived impact can start and stop inside one buffered frame.
        // The reliable start still needs a visible presentation on the target.
        if (start && !playedVfxStarts.Contains(effect.Instance) && pendingVfxStarts.Count < 256)
            pendingVfxStarts.TryAdd(effect.Instance, (effect, Environment.TickCount64 + 750));
        if (sequence <= vfxFrameSequence || sequence < vfxCueSequence) return true;
        if (start) desiredVfx[effect.Instance] = effect;
        else desiredVfx.Remove(effect.Instance);
        vfxCueSequence = sequence;
        return true;
    }

    public void Advance()
    {
        if (!wroteRootInFrame) output.AdvanceRoot();
        wroteRootInFrame = false;
        output.AdvanceAnimationPhases();
        AdvanceLinkedGaze();
        long now = Environment.TickCount64;
        foreach (var (id, started) in startedVfx.ToArray())
        {
            if ((started.Effect == desiredVfx.GetValueOrDefault(id) || now < started.KeepUntil) &&
                started.Target == Identity(ResolveVfxTarget(started.Effect))) continue;
            if (StopVfx(started.Effect)) startedVfx.Remove(id);
        }
        foreach (var (id, effect) in desiredVfx)
        {
            if (startedVfx.ContainsKey(id)) continue;
            Start(id, effect, 0);
        }
        foreach (var (id, pending) in pendingVfxStarts.ToArray())
            if (pending.Deadline <= now || startedVfx.ContainsKey(id) || Start(id, pending.Effect, now + 100))
                pendingVfxStarts.Remove(id);
        foreach (var (id, cue) in linkedVfxCues.ToArray())
            if (!output.HasMirrorVfx(id) ||
                cue.Target != Identity(ResolveVfxTarget(cue.Effect)) && StopVfx(cue.Effect)) linkedVfxCues.Remove(id);

        bool Start(string id, AaaActiveVfx effect, long keepUntil)
        {
            var target = ResolveVfxTarget(effect);
            if (!output.TryApplyVfxCue(effect.ToKeyframe(), target, start: true)) return false;
            startedVfx.Add(id, new(effect, Identity(target), keepUntil));
            if (playedVfxStarts.Add(id))
            {
                recentVfxStarts.Enqueue(id);
                if (recentVfxStarts.Count > 512) playedVfxStarts.Remove(recentVfxStarts.Dequeue());
            }
            return true;
        }
    }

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
        if (!output.TryUpdateGaze(gaze)) return;
        gazeBindings = updated;
        if (editor.ReadRoomActorFrame(actor) is { } frame) editor.SetRoomActorFrame(actor, frame with { Gaze = gaze });
    }

    private GazeBinding ResolveGaze(Guid role)
    {
        var target = resolveRole(role);
        var identity = Identity(target);
        return new(identity, target == null ? null : output.ResolveGazeTarget(target));
    }

    private static ActorBindingIdentity? Identity(ActorBinding? binding) =>
        binding == null ? null : ActorBindingIdentity.From(binding);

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
        if (target != null) linkedVfxCues[effect.Instance] = new(effect, Identity(target));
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
        profile = null;
        profileRevision = 0;
    }

    private void ResetEffects()
    {
        latestGazeFrame = null;
        latestGaze = [];
        sharedGaze = [];
        gazeBindings = null;
        desiredVfx.Clear();
        startedVfx.Clear();
        linkedVfxCues.Clear();
        pendingVfxStarts.Clear();
        playedVfxStarts.Clear();
        recentVfxStarts.Clear();
        vfxFrameSequence = vfxCueSequence = 0;
        hasFrame = false;
    }
}
