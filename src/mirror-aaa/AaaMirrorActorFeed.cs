#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using System.Text.Json;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

internal enum MirrorSourceProgress { Layout, Appearance, ActorState, Publishing }

// One explicitly selected role in a shared publisher session. Advance, SetRig and disposal start on the controller thread.
public sealed class AaaMirrorActorFeed : IAsyncDisposable
{
    private static readonly TimeSpan CueLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NativeActionLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan VfxTargetWait = TimeSpan.FromMilliseconds(750);
    private const int MinimumRelayCueMilliseconds = 50;
    private const int MaxPendingCues = 512;
    private const int MaxReliableSamples = 16;
    private const int MaxActorStateBytes = 40 * 1024;
    private sealed record PendingCue(long CapturedAt, long ControlEpoch, Func<long, long, MirrorActorCue> Create,
        bool RetainUntilSent, long? SourceTimeMs, TimeSpan Lifetime);
    private sealed record PendingVfx(TimelineController.MirrorActorInput.VfxDispatch Start, long CapturedAt,
        long? SourceTime, long? EndSourceTime = null, bool Ended = false);

    private readonly IMirrorActorPublisher publisher;
    private readonly AaaMirrorActorSource source;
    private readonly TimeProvider clock;
    private readonly TimeSpan frameInterval;
    private readonly Queue<PendingCue> cues = new();
    private readonly Dictionary<(uint Slot, bool Blend), string> animationInstances = new();
    private readonly Dictionary<string, AaaActiveVfx> vfxInstances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingVfx> waitingVfxTargets = new(StringComparer.Ordinal);
    private (string Id, ActorBoneId[] Bones) rig;
    private MirrorActorProfile? profile;
    private string? observedLayout;
    private bool layoutLoaded;
    private bool refreshProfile;
    private bool seedVfx = true;
    private bool hasVfxSnapshot;
    private long profileReadAt;
    private ActorModelReadback? profileModel;
    private long? lastAttempt;
    private Task? sending;
    private MirrorWriteResult? lastWrite;
    internal sealed record AcceptedSample(long DeliverySequence, long SourceSampleMs, double CaptureToAckMs, long ControlEpoch);
    private AcceptedSample? acceptedSample;
    internal AcceptedSample? LastAcceptedSample =>
        layoutLoaded && mayPublish && Volatile.Read(ref acceptedSample) is { } sample && sample.ControlEpoch == controlEpoch
            ? sample : null;
    private Exception? fault;
    private bool disposed;
    private long controlEpoch;
    private bool mayPublish = true;

    public AaaMirrorActorFeed(MirrorActorPublisherSession publisher, AaaMirrorActorSource source, Guid roleId,
        string rigId, IReadOnlyList<ActorBoneId> bones, int updatesPerSecond = 20, TimeProvider? clock = null)
        : this((IMirrorActorPublisher)publisher, source, roleId, rigId, bones, updatesPerSecond, clock)
    {
    }

    internal AaaMirrorActorFeed(IMirrorActorPublisher publisher, AaaMirrorActorSource source, Guid roleId,
        string rigId, IReadOnlyList<ActorBoneId> bones, int updatesPerSecond = 20, TimeProvider? clock = null)
    {
        if (roleId == Guid.Empty) throw new ArgumentException("A shared role ID is required.", nameof(roleId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(updatesPerSecond);
        this.publisher = publisher;
        this.source = source;
        this.clock = clock ?? TimeProvider.System;
        RoleId = roleId;
        frameInterval = TimeSpan.FromSeconds(1.0 / updatesPerSecond);
        SetRig(rigId, bones);
        source.AnimationDispatched += OnAnimationDispatched;
        source.VfxChanged += OnVfxChanged;
    }

    internal bool EditableRoot { get; init; }
    internal bool RootEditAcks { get; init; }
    internal MirrorActorPublisherSession? LivePublisher { get; init; }
    private (long Epoch, IReadOnlyDictionary<string, long> Versions)? rootAcks;

    internal void ConfirmRootEdit(string channel, long version, long epoch)
    {
        var versions = rootAcks is { } recent && recent.Epoch == epoch
            ? new Dictionary<string, long>(recent.Versions, StringComparer.Ordinal)
            : new Dictionary<string, long>(StringComparer.Ordinal);
        versions[channel] = version;
        rootAcks = (epoch, versions);
    }

    private sealed record LiveSample(MirrorActorProfile Profile, MirrorActorFrame Frame, PendingCue[] Cues, long ControlEpoch,
        long CaptureGeneration, bool PreserveNativeTransition);
    private sealed record LiveCueBatch(LiveSample Sample, long StateSequence, JsonElement Profile)
    {
        internal int Next;
    }

    private readonly object liveGate = new();
    private LiveSample? latest;
    private readonly Queue<LiveSample> reliableSamples = new();
    private bool draining;
    private long coalesced;
    private long cueLoss;
    private long captureGeneration;
    internal (int Pending, long Coalesced, long CueLoss) ReadQueueMetrics()
    {
        lock (liveGate) return (reliableSamples.Count + (latest == null ? 0 : 1), coalesced, Interlocked.Read(ref cueLoss));
    }
    private long? nextLiveCaptureAt;
    private long liveSent;
    private long liveAccepted;
    internal (long Sent, long Accepted) ReadLiveCounts() =>
        (Interlocked.Read(ref liveSent), Interlocked.Read(ref liveAccepted));

    private void QueueLive(LiveSample sample)
    {
        lock (liveGate)
        {
            if (latest != null) coalesced++;
            if (sample.Cues.Length == 0 && (!sample.PreserveNativeTransition || reliableSamples.Count >= MaxReliableSamples))
                latest = sample with { PreserveNativeTransition = false };
            else
            {
                // Expire the oldest visual work first under sustained congestion. The next
                // snapshot still carries the current root, animation and active effects.
                if (reliableSamples.Count == MaxReliableSamples)
                    Interlocked.Add(ref cueLoss, Math.Max(1, reliableSamples.Dequeue().Cues.Length));
                reliableSamples.Enqueue(sample);
                latest = null;
            }
            if (draining) return;
            draining = true;
            sending = Task.Run(DrainLiveAsync);
        }
    }

    private async Task DrainLiveAsync()
    {
        var pending = new Queue<LiveCueBatch>();
        try
        {
            while (true)
            {
                LiveSample? next = null;
                lock (liveGate)
                {
                    if (reliableSamples.TryDequeue(out var reliable)) next = reliable;
                    else if (latest != null) { next = latest; latest = null; }
                    else if (pending.Count == 0) { draining = false; return; }
                }
                if (Fault != null) return;
                if (next != null && IsCurrentLiveSample(next))
                {
                    if (next.Cues.Length == 0) await SendLiveSampleAsync(next).ConfigureAwait(false);
                    else if (await PublishCueAnchorAsync(next.Profile, next.Frame, next.ControlEpoch).ConfigureAwait(false) is long sequence)
                    {
                        if (pending.Count == MaxReliableSamples)
                        {
                            var expired = pending.Dequeue();
                            Interlocked.Add(ref cueLoss, expired.Sample.Cues.Length - expired.Next);
                        }
                        pending.Enqueue(new(next, sequence, MirrorActorPackets.Profile(next.Profile)));
                    }
                }

                // Each cue is acknowledged by the relay. Give current state a
                // chance to publish between cues, even during a large burst.
                while (pending.TryPeek(out var current) && !IsCurrentLiveSample(current.Sample))
                    pending.Dequeue();
                if (!pending.TryPeek(out var batch)) continue;
                if (!LivePublisher!.TryReserveLiveCue())
                {
                    if (next == null) await Task.Delay(8).ConfigureAwait(false);
                    continue;
                }
                var cue = batch.Sample.Cues[batch.Next++];
                if (batch.Next == batch.Sample.Cues.Length) pending.Dequeue();
                if (!await PublishCueAsync(cue, batch.StateSequence, batch.Sample.ControlEpoch, batch.Profile).ConfigureAwait(false) &&
                    pending.TryPeek(out var stale) && ReferenceEquals(stale, batch))
                    pending.Dequeue();
            }
        }
        catch (Exception error) { Volatile.Write(ref fault, error); }
    }
    private bool IsCurrentLiveSample(LiveSample sample) =>
        sample.CaptureGeneration == Volatile.Read(ref captureGeneration) &&
        sample.ControlEpoch == publisher.ReadActorControlEpoch(RoleId) && publisher.MayPublishActor(RoleId);

    private async Task SendLiveSampleAsync(LiveSample sample)
    {
        var frame = BoundSize(sample.Profile, sample.Frame);
        // Keep the ordinary pipelined sender. Only a start/end that was observed in
        // a snapshot waits for space when the connection's live window is full.
        while (IsCurrentLiveSample(sample) && (!sample.PreserveNativeTransition ||
            clock.GetElapsedTime(0, clock.GetTimestamp()).TotalMilliseconds - frame.SampleTimeMs < NativeActionLifetime.TotalMilliseconds))
        {
            if (await LivePublisher!.PublishCapturedLiveAsync(sample.Profile, frame, receipt =>
            {
                if (receipt.Accepted)
                {
                    Interlocked.Increment(ref liveAccepted);
                }
                if (!IsCurrentLiveSample(sample)) return;
                if (receipt.Accepted) RecordAcceptedSample(frame, receipt, sample.ControlEpoch);
                Volatile.Write(ref lastWrite, receipt);
            }, sample.ControlEpoch, forceSnapshot: sample.PreserveNativeTransition).ConfigureAwait(false))
            {
                Interlocked.Increment(ref liveSent);
                return;
            }
            if (!sample.PreserveNativeTransition) return;
            await Task.Delay(8).ConfigureAwait(false);
        }
    }

    public Guid RoleId { get; }
    public MirrorWriteResult? LastWrite => Volatile.Read(ref lastWrite);
    internal ActorRootKeyframe? LastNativeRoot => source.LastNativeRoot;
    internal MirrorActorRoot? LastWireRoot => source.LastWireRoot;
    internal MirrorSourceProgress Progress { get; private set; }
    internal MirrorActorReadStatus ReadStatus => source.ReadStatus;
    internal bool BindingIsCurrent => source.BindingIsCurrent;
    internal bool HasBinding => source.HasBinding;
    public Exception? Fault => Volatile.Read(ref fault) ?? publisher.Fault;

    public void SetRig(string rigId, IReadOnlyList<ActorBoneId> bones)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(rigId);
        rig = (rigId, bones.ToArray());
        profile = null;
        ClearCues();
    }

    public bool Advance(string? loadedLayout, bool poseMode) => Advance(loadedLayout, poseMode, null);

    internal bool Advance(string? loadedLayout, bool poseMode, AaaDirectorActor? directorActor, AaaDutyEffects? dutyEffects = null,
        double? snapshotRateLimit = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(loadedLayout))
        {
            Progress = MirrorSourceProgress.Layout;
            if (layoutLoaded)
            {
                ClearCues();
                source.ResetNativeVfxCapture();
                vfxInstances.Clear();
                seedVfx = true;
            }
            layoutLoaded = false;
            refreshProfile = true;
            return false;
        }
        layoutLoaded = true;
        long epoch = publisher.ReadActorControlEpoch(RoleId);
        bool allowed = publisher.MayPublishActor(RoleId);
        if (controlEpoch != epoch || mayPublish != allowed)
        {
            ClearCues();
            controlEpoch = epoch;
            mayPublish = allowed;
        }
        if (!allowed) return false;
        bool rebound = source.RefreshBinding();
        if (observedLayout != loadedLayout || rebound)
        {
            source.ResetNativeVfxCapture();
            observedLayout = loadedLayout;
            profile = null;
            ClearCues();
            vfxInstances.Clear();
            seedVfx = true;
        }
        if ((LivePublisher == null && sending is { IsCompleted: false }) || Fault != null) return false;
        long now = clock.GetTimestamp();
        long sampledAt = (long)clock.GetElapsedTime(0, now).TotalMilliseconds;
        bool observeNative = LivePublisher != null && directorActor == null;
        if (!observeNative) source.ResetNativeActions();
        var motion = observeNative ? source.ReadNativeAnimation(sampledAt, animationInstances) : null;
        if (LivePublisher != null)
        {
            long period = (long)Math.Ceiling(clock.TimestampFrequency *
                Math.Max(frameInterval.TotalSeconds, snapshotRateLimit.HasValue ? 1 / snapshotRateLimit.Value : 0));
            long due = nextLiveCaptureAt ?? now;
            if (now + clock.TimestampFrequency / 1000 < due) return false;
            nextLiveCaptureAt = now - due >= period ? now + period : due + period;
        }
        else
        {
            if (lastAttempt is { } previous && clock.GetElapsedTime(previous, now) < frameInterval) return false;
            lastAttempt = now;
        }

        var model = source.ReadReadyModel();
        if (!model.HasValue) profileModel = null;
        if (profile?.LayoutId != loadedLayout || refreshProfile || model != profileModel ||
            clock.GetElapsedTime(profileReadAt, now) >= TimeSpan.FromSeconds(1))
        {
            Progress = MirrorSourceProgress.Appearance;
            if (source.TryCaptureProfile(RoleId, loadedLayout, rig.Id, rig.Bones, out var refreshed))
            {
                if (model.HasValue && model != source.ReadReadyModel()) return false;
                if (profile != null && !JsonElement.DeepEquals(profile.Appearance, refreshed.Appearance))
                {
                    ClearCues();
                    if (observeNative) motion = source.ReadNativeAnimation(sampledAt, animationInstances);
                }
                profileModel = model;
                profile = refreshed with { EditableRoot = EditableRoot, RootEditAcks = RootEditAcks };
                refreshProfile = false;
                profileReadAt = now;
            }
            else if (profile?.LayoutId != loadedLayout || !source.IsNativeSceneActorHidden)
                return false; // A hidden actor can still send a visibility-off frame under its last valid profile.
        }
        var snapshot = profile;
        Progress = MirrorSourceProgress.ActorState;
        dutyEffects = dutyEffects?.AtPublishTime(Environment.TickCount64);
        if (!source.TryCaptureFrame(snapshot, poseMode, CaptureActiveVfx, out var frame,
            allowMissingAnimation: LivePublisher != null, directorActor: directorActor, animation: motion,
            animationSampled: observeNative, dutyEffects: dutyEffects)) return false;
        bool preserveNativeTransition = false;
        if (observeNative && source.DetectsNativeAnimation)
        {
            foreach (var detection in source.TakeNativeAnimationDetections())
                if (!poseMode)
                    QueueCue(now, (revision, _) => AaaMirrorPayloads.NativeAnimationDetection(RoleId, revision, detection),
                        sourceTimeMs: detection.At, lifetime: NativeActionLifetime);
        }
        else if (observeNative)
            foreach (var pulse in source.CaptureCompletedNativeActions(motion?.Phases ?? [], out preserveNativeTransition))
                if (!poseMode || !pulse.SnapshotFallback)
                    QueueCue(now, (revision, _) => AaaMirrorPayloads.NativeAnimationPulse(RoleId, revision, pulse),
                        sourceTimeMs: pulse.EventAt, lifetime: NativeActionLifetime);
        if (RootEditAcks && rootAcks is { } acknowledgements && acknowledgements.Epoch == epoch)
            frame = frame with { Root = frame.Root with { AppliedVersions = acknowledgements.Versions } };
        Progress = MirrorSourceProgress.Publishing;
        var cueBatch = cues.OrderBy(CueSourceTimeMs).ToArray();
        cues.Clear();
        if (LivePublisher == null) sending = Task.Run(() => SendAsync(snapshot, frame, cueBatch, epoch));
        else QueueLive(new(snapshot, frame with
        {
            SampleTimeMs = sampledAt
        }, cueBatch, epoch, Volatile.Read(ref captureGeneration), preserveNativeTransition));
        return true;
    }

    private void SetAnimationCue(ActorAnimationKeyframe frame, long now)
    {
        frame.Slot = Math.Min(frame.Slot, ActorAnimationSlots.MaxSlot);
        var channel = (frame.Slot, frame.Blend);
        bool start = frame.ActionTimelineId != 0;
        string? instance;
        if (!frame.Blend) source.ForgetNativeAction(frame.Slot);
        if (start) animationInstances[channel] = instance = Guid.NewGuid().ToString("N");
        else if (!animationInstances.Remove(channel, out instance)) return;

        frame.Id = string.Empty;
        frame.Time = 0;
        frame.Speed = float.IsFinite(frame.Speed) ? Math.Clamp(frame.Speed, 0, 8) : 1;
        QueueCue(now, (revision, _) => AaaMirrorPayloads.AnimationCue(RoleId, revision, instance, frame, start));
    }

    private void OnAnimationDispatched(ActorAnimationKeyframe? frame)
    {
        if (!layoutLoaded || Fault != null) return;
        long now = clock.GetTimestamp();
        if (frame != null) SetAnimationCue(frame, now);
        else
            foreach (var (slot, blend) in animationInstances.Keys.ToArray())
                SetAnimationCue(new ActorAnimationKeyframe { Slot = slot, Blend = blend }, now);
    }

    private void OnVfxChanged(TimelineController.MirrorActorInput.VfxDispatch effect)
    {
        if ((effect.Started && !layoutLoaded) || Fault != null) return;
        long now = clock.GetTimestamp();
        long? observedAt = effect.NativeTimestamp is { } captured
            ? Math.Max(0, (long)clock.GetElapsedTime(0, now).TotalMilliseconds -
                (long)Stopwatch.GetElapsedTime(captured).TotalMilliseconds)
            : null;
        if (effect.Started)
        {
            if (!AaaMirrorPayloads.IsVfxResource(effect.Path)) return;
            Guid? target = effect.TargetId is { } local ? source.ResolveSharedRole(local) : null;
            if (effect.TargetId.HasValue && target is null)
            {
                if (effect.Native && effect.TargetBinding != null && waitingVfxTargets.Count < MaxPendingCues)
                    waitingVfxTargets.TryAdd(effect.Instance, new(effect, now, observedAt));
                else Interlocked.Increment(ref cueLoss);
                return;
            }
            StartVfx(effect, target, now, observedAt);
        }
        else if (waitingVfxTargets.TryGetValue(effect.Instance, out var pending))
            waitingVfxTargets[effect.Instance] = pending with { Ended = true, EndSourceTime = observedAt };
        else StopVfx(effect.Instance, now, observedAt);
    }

    private void StartVfx(TimelineController.MirrorActorInput.VfxDispatch effect, Guid? target, long now, long? observedAt)
    {
        var mapped = new AaaActiveVfx(effect.Instance, effect.DisplayId, effect.Path, target)
        {
            NativeSelfStartedAtMs = effect.NativeSelfAttachment && target == null ? observedAt : null,
            NativeStartedAtMs = effect.Native ? observedAt : null,
        };
        if (!vfxInstances.TryAdd(effect.Instance, mapped)) return;
        hasVfxSnapshot = true;
        QueueVfx(now, mapped, true, observedAt);
    }

    private void StopVfx(string instance, long now, long? observedAt)
    {
        if (vfxInstances.Remove(instance, out var mapped)) QueueVfx(now, mapped, false, observedAt);
    }

    private void QueueVfx(long now, AaaActiveVfx mapped, bool start, long? observedAt) =>
        QueueCue(now, (revision, stateSequence) =>
            AaaMirrorPayloads.VfxCue(RoleId, revision, mapped, start, stateSequence),
            retainUntilSent: !start, sourceTimeMs: observedAt);

    private void ResolveWaitingVfxTargets()
    {
        if (waitingVfxTargets.Count == 0) return;
        long now = clock.GetTimestamp();
        foreach (var (instance, pending) in waitingVfxTargets.ToArray())
        {
            if (clock.GetElapsedTime(pending.CapturedAt, now) >= VfxTargetWait ||
                pending.Start.TargetId is not { } id || pending.Start.TargetBinding is not { } binding ||
                !source.IsVfxTargetCurrent(binding, id))
            {
                waitingVfxTargets.Remove(instance);
                Interlocked.Increment(ref cueLoss);
                continue;
            }
            if (source.ResolveSharedRole(id) is not { } role) continue;
            waitingVfxTargets.Remove(instance);
            StartVfx(pending.Start, role, now, pending.SourceTime);
            if (pending.Ended) StopVfx(instance, now, pending.EndSourceTime);
        }
    }

    private IReadOnlyList<AaaActiveVfx>? CaptureActiveVfx()
    {
        ResolveWaitingVfxTargets();
        if (seedVfx)
        {
            seedVfx = false;
            source.ReadActiveVfx();
        }
        return hasVfxSnapshot ? vfxInstances.Values.ToArray() : null;
    }

    private long CueSourceTimeMs(PendingCue cue) =>
        cue.SourceTimeMs ?? (long)clock.GetElapsedTime(0, cue.CapturedAt).TotalMilliseconds;

    private void QueueCue(long now, Func<long, long, MirrorActorCue> create, bool retainUntilSent = false,
        long? sourceTimeMs = null, TimeSpan? lifetime = null)
    {
        if (!publisher.MayPublishActor(RoleId)) return;
        while (cues.TryPeek(out var pending) && !pending.RetainUntilSent && clock.GetElapsedTime(pending.CapturedAt, now) >= pending.Lifetime)
        {
            cues.Dequeue();
            Interlocked.Increment(ref cueLoss);
        }
        if (cues.Count == MaxPendingCues)
        {
            // Ending an existing visual takes priority over starting another one.
            var retained = cues.ToArray();
            int expendable = Array.FindIndex(retained, cue => !cue.RetainUntilSent);
            Interlocked.Increment(ref cueLoss);
            if (expendable < 0 && !retainUntilSent) return;
            cues.Clear();
            for (int index = 0; index < retained.Length; index++)
                if (index != Math.Max(0, expendable)) cues.Enqueue(retained[index]);
        }
        cues.Enqueue(new(now, publisher.ReadActorControlEpoch(RoleId), create, retainUntilSent, sourceTimeMs, lifetime ?? CueLifetime));
    }

    private void ClearCues()
    {
        lock (liveGate)
        {
            Interlocked.Increment(ref captureGeneration);
            latest = null;
            reliableSamples.Clear();
        }
        Volatile.Write(ref acceptedSample, null);
        animationInstances.Clear();
        waitingVfxTargets.Clear();
        source.ResetNativeActions();
        cues.Clear();
    }

    private static MirrorActorFrame BoundSize(MirrorActorProfile snapshot, MirrorActorFrame frame)
    {
        bool includesDuty = frame.Effects.TryGetProperty(nameof(AaaLiveEffects.DutyEffects), out var duty);
        bool includesModels = includesDuty && duty.TryGetProperty(nameof(AaaDutyEffects.SceneModels), out var models) && models.GetArrayLength() != 0;
        bool includesWorld = includesDuty &&
            (duty.TryGetProperty(nameof(AaaDutyEffects.WorldVfx), out var world) && world.GetArrayLength() != 0 ||
             duty.TryGetProperty(nameof(AaaDutyEffects.SchedulerVfx), out var scheduler) && scheduler.GetArrayLength() != 0 ||
             duty.TryGetProperty(nameof(AaaDutyEffects.SchedulerPulses), out var pulses) && pulses.GetArrayLength() != 0);
        bool includesActor = frame.Effects.TryGetProperty(nameof(AaaLiveEffects.ActiveVfx), out var actor) &&
            actor.GetArrayLength() != 0;
        if (!(includesModels || includesWorld || includesActor) || Fits(frame)) return frame;
        if (includesModels)
        {
            frame = AaaMirrorPayloads.WithoutSceneModels(frame);
            if (Fits(frame)) return frame;
        }
        if (includesWorld)
        {
            frame = AaaMirrorPayloads.WithoutVfx(frame, world: true);
            if (Fits(frame)) return frame;
        }
        return includesActor ? AaaMirrorPayloads.WithoutVfx(frame, world: false) : frame;

        bool Fits(MirrorActorFrame value) =>
            Encoding.UTF8.GetByteCount(MirrorActorPackets.Frame(value, snapshot).GetRawText()) <= MaxActorStateBytes;
    }

    private async Task<long?> PublishCueAnchorAsync(MirrorActorProfile snapshot, MirrorActorFrame frame, long epoch)
    {
        frame = BoundSize(snapshot, frame);
        var receipt = publisher is MirrorActorPublisherSession session
            ? await session.PublishCapturedAsync(snapshot, frame, epoch).ConfigureAwait(false)
            : await publisher.PublishAsync(snapshot, frame).ConfigureAwait(false);
        Volatile.Write(ref lastWrite, receipt);
        if (MirrorActorPublisherSession.IsAuthorityRejection(receipt)) return null;
        if (!receipt.Accepted) throw new InvalidOperationException(receipt.Reason);
        RecordAcceptedSample(frame, receipt, epoch);
        return receipt.DeliverySequence ?? receipt.Sequence;
    }

    private async Task<bool> PublishCueAsync(PendingCue cue, long deliveredFrame, long epoch,
        JsonElement? expectedProfile = null)
    {
        if (cue.ControlEpoch != epoch) return true;
        double remaining = (cue.RetainUntilSent ? cue.Lifetime : cue.Lifetime - clock.GetElapsedTime(cue.CapturedAt)).TotalMilliseconds;
        if (remaining < MinimumRelayCueMilliseconds)
        {
            Interlocked.Increment(ref cueLoss);
            return true;
        }
        MirrorActorCue Captured(long revision) =>
            cue.Create(revision, deliveredFrame) with { SampleTimeMs = CueSourceTimeMs(cue) };
        int lifetime = (int)Math.Ceiling(remaining);
        var written = publisher is MirrorActorPublisherSession current
            ? await current.PublishCapturedCueAsync(RoleId, Captured, lifetime, epoch, expectedProfile: expectedProfile).ConfigureAwait(false)
            : await publisher.PublishCueAsync(RoleId, Captured, lifetime).ConfigureAwait(false);
        if (MirrorActorPublisherSession.IsAuthorityRejection(written)) return false;
        if (!written.Accepted) Interlocked.Increment(ref cueLoss);
        return true;
    }

    private async Task SendAsync(MirrorActorProfile snapshot, MirrorActorFrame frame, PendingCue[] cueBatch, long epoch)
    {
        try
        {
            if (await PublishCueAnchorAsync(snapshot, frame, epoch).ConfigureAwait(false) is not long deliveredFrame) return;
            foreach (var cue in cueBatch)
                if (!await PublishCueAsync(cue, deliveredFrame, epoch).ConfigureAwait(false)) return;
        }
        catch (Exception error) { Volatile.Write(ref fault, error); }
    }

    private void RecordAcceptedSample(MirrorActorFrame frame, MirrorWriteResult receipt, long epoch)
    {
        if (receipt.DeliverySequence is not { } sequence || frame.SampleTimeMs is not { } captured) return;
        double acknowledged = clock.GetElapsedTime(0, clock.GetTimestamp()).TotalMilliseconds;
        Volatile.Write(ref acceptedSample, new(sequence, captured, Math.Max(0, acknowledged - captured), epoch));
    }

    public ValueTask DisposeAsync() => CloseAsync(true);

    internal async ValueTask CloseAsync(bool withdraw, bool deleted = false)
    {
        if (disposed) return;
        disposed = true;
        source.AnimationDispatched -= OnAnimationDispatched;
        source.VfxChanged -= OnVfxChanged;
        ClearCues();
        vfxInstances.Clear();
        try { source.Dispose(); }
        finally
        {
            if (sending != null)
            {
                await sending.ConfigureAwait(false);
                if (withdraw && publisher.Fault == null)
                {
                    var receipt = publisher is MirrorActorPublisherSession roomPublisher && deleted
                        ? await roomPublisher.RemoveActorAsync(RoleId, deleted: true).ConfigureAwait(false)
                        : await publisher.RemoveActorAsync(RoleId).ConfigureAwait(false);
                    if (!receipt.Accepted && Fault == null) throw new InvalidOperationException(receipt.Reason);
                }
            }
        }
    }
}
