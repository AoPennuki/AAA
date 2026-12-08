using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public enum MirrorActorPlaybackStatus { WaitingForProfile, WaitingForModel, WaitingForFrame, WaitingForCue, Current, WaitingForLayout, WaitingForTarget }

public interface IMirrorActorTarget
{
    // Return false for a temporary failure before taking ownership of the target.
    bool TryBeginProfile(MirrorActorProfile profile, long revision);
    bool IsModelReady(long revision);
    // Replace prior bone overrides and IK targets, then solve against the recipient's local pose.
    bool TryApplyFrame(MirrorActorFrame frame, long sequence);
    bool TryApplyBufferedFrame(MirrorActorFrame before, MirrorActorFrame? after, float amount, long sequence) =>
        TryApplyFrame(amount >= 1 && after != null ? after : before, sequence);
    void OfferLatestFrame(MirrorActorFrame frame) { }
    void OfferSkippedAnimationFrames(long previousAt, IReadOnlyList<MirrorActorFrame> skipped, MirrorActorFrame resumed) { }
    void ResetTransientRecovery(long? completedThrough) { }
    bool TryApplyCue(MirrorActorCue cue, long revision);
    void Advance() { }
    void Release();
}

// Consume network updates and drive the target serially on its owning thread.
public sealed class MirrorActorPlayback(IMirrorActorTarget target, Guid? role = null)
{
    public const string CueKey = "actor:cue";
    private const int MaxQueuedCues = 256;
    private const double MaxLocalRenderGapMs = 500;
    private MirrorMotionBuffer.Sample? displayedSample;
    private double lastRenderAt;
    private long recoveryFloorSequence;
    private long? transientRecoveryAfterSequence = 0;
    private readonly Queue<(MirrorEvent Event, MirrorActorCue Cue, long? At)> cues = new();
    private readonly MirrorMotionBuffer motion = new();
    internal MirrorMotionBuffer.Diagnostics MotionDiagnostics(double now) => motion.ReadDiagnostics(now);
    internal readonly record struct ReceivedFrame(long DeliverySequence, long ProfileRevision,
        long? SourceSampleMs, long? RelayAcceptedAtMs, double? ReceiveLocalMs);
    internal readonly record struct AppliedFrame(long DeliverySequence, long? FollowingSequence,
        double? SourceCursorMs, float FollowingWeight);
    internal ReceivedFrame? LastReceived { get; private set; }
    internal AppliedFrame? LastApplied { get; private set; }
    internal int PendingCues => cues.Count;
    private readonly HashSet<long> pendingReliable = [];
    internal Action<MirrorEvent, bool>? RetireEvent { private get; init; }
    private MirrorActorProfile? profile;
    private long desiredRevision;
    private long begunRevision;
    private MirrorActorFrame? frame;
    private long latestSequence;
    private long appliedSequence;
    private long lastCue;
    private bool requestedTarget;
    private bool outputEnabled = true;

    public void Accept(MirrorUpdate update, DateTimeOffset relayTime)
    {
        var stream = role is { } id ? update.View.Actors.GetValueOrDefault(id) : null;
        var latest = role.HasValue ? stream?.Profile : update.View.Profile;
        if (latest is null)
        {
            if (role.HasValue && profile is not null) Reset();
            return;
        }
        if (latest.Revision < desiredRevision) return;
        if (latest.Revision <= 0) throw new JsonException("Invalid actor profile revision.");
        bool profileChanged = latest.Revision != desiredRevision;
        var nextProfile = profileChanged ? MirrorActorPackets.ReadProfile(latest.Data) : profile!;
        if ((role.HasValue && role.Value != nextProfile.RoleId) || (profile is not null && profile.RoleId != nextProfile.RoleId))
            throw new JsonException("A live session cannot change its published role.");

        var state = role.HasValue ? stream?.State : update.View.State;
        bool resetRecovery = update.ReplacesSnapshot || update.ResumedConnection;
        if (resetRecovery)
        {
            recoveryFloorSequence = state?.Sequence ?? latestSequence;
            displayedSample = null;
        }
        if (resetRecovery || profileChanged) transientRecoveryAfterSequence = latestSequence;
        var nextFrame = state is not null && state.ProfileRevision == latest.Revision && state.Sequence > latestSequence
            ? MirrorActorPackets.ReadFrame(state.Data, nextProfile)
            : null;
        List<(MirrorEvent Event, MirrorActorCue Cue)>? acceptedCues = null;
        long cueWatermark = lastCue;
        foreach (var item in update.Events)
        {
            if (item.Key != CueKey) continue;
            if (!item.RequiresApplicationAck)
            {
                if (item.Revision <= cueWatermark) continue;
                cueWatermark = item.Revision;
            }
            var cue = MirrorActorPackets.ReadCue(item.Data);
            if (cue.RoleId != nextProfile.RoleId) continue;
            if (item.RequiresApplicationAck && pendingReliable.Contains(item.Revision)) continue;
            if (!outputEnabled || item.ExpiresAt <= relayTime || cue.ProfileRevision != latest.Revision)
            {
                Retire(item);
                continue;
            }
            (acceptedCues ??= []).Add((item, cue));
        }
        int stillPending = profileChanged ? 0 : cues.Count(item => item.Event.ExpiresAt > relayTime);
        if (stillPending + (acceptedCues?.Count ?? 0) > MaxQueuedCues)
            throw new InvalidOperationException("The actor cannot keep up with the cue stream.");

        if (profileChanged)
        {
            motion.Clear();
            displayedSample = null;
            if (!resetRecovery) recoveryFloorSequence = 0;
            profile = nextProfile;
            desiredRevision = latest.Revision;
            frame = null;
            LastReceived = null;
            LastApplied = null;
            RetirePendingCues();
        }
        else
        {
            for (int i = cues.Count; i > 0; i--)
            {
                var pending = cues.Dequeue();
                if (pending.Event.ExpiresAt > relayTime) cues.Enqueue(pending);
                else Retire(pending.Event);
            }
        }
        if (nextFrame != null)
        {
            frame = nextFrame;
            latestSequence = state!.Sequence;
            LastReceived = new(state.Sequence, state.ProfileRevision, nextFrame.SampleTimeMs,
                state.RelayAcceptedAtMs, state.ReceivedAtMs);
            if (nextFrame.SampleTimeMs is { } sampleAt)
                motion.Add(latestSequence, sampleAt,
                    (state.RelayAcceptedAtMs.HasValue ? state.ReceivedAtMs : null) ?? MirrorMotionBuffer.MonotonicMilliseconds(),
                    nextFrame, state.RelayAcceptedAtMs);
            else
            {
                displayedSample = null;
                motion.Clear();
            }
        }
        if (acceptedCues != null)
            foreach (var (evt, cue) in acceptedCues)
            {
                if (evt.RequiresApplicationAck && !pendingReliable.Add(evt.Revision)) continue;
                cues.Enqueue((evt, cue, cue.SampleTimeMs ?? frame?.SampleTimeMs));
            }
        lastCue = cueWatermark;
    }

    // Scene effects follow the same source cursor even when this actor has no visible output.
    internal MirrorMotionBuffer.Sample? ReadBufferedSample() =>
        ReadPresentationClock(MirrorMotionBuffer.MonotonicMilliseconds(), 0) is { } buffered ? SelectFrame(buffered) : null;

    internal MirrorMotionBuffer.Playback? ReadPresentationClock(double now, double minimumDelayMs) =>
        motion.Read(now, minimumDelayMs);

    internal bool HasStateAt(double at) => motion.HasStateAt(at);

    internal static MirrorMotionBuffer.Sample SelectFrame(MirrorMotionBuffer.Playback buffered) =>
        buffered.Amount >= 1 ? buffered.After ?? buffered.Before : buffered.Before;

    public MirrorActorPlaybackStatus Advance(DateTimeOffset relayTime) => AdvanceCore(relayTime, requireLayout: false, null);

    public MirrorActorPlaybackStatus Advance(DateTimeOffset relayTime, string? loadedLayout) =>
        AdvanceCore(relayTime, requireLayout: true, loadedLayout);

    internal MirrorActorPlaybackStatus AdvanceAt(DateTimeOffset relayTime, string? loadedLayout,
        MirrorMotionBuffer.Playback? sceneClock, bool clockSource) =>
        AdvanceCore(relayTime, requireLayout: true, loadedLayout, followScene: true,
            sceneClock: sceneClock is { } clock ? clockSource ? clock : motion.ReadAt(clock.At) : null);

    private MirrorActorPlaybackStatus AdvanceCore(DateTimeOffset relayTime, bool requireLayout, string? loadedLayout,
        bool followScene = false, MirrorMotionBuffer.Playback? sceneClock = null)
    {
        if (profile is null) return MirrorActorPlaybackStatus.WaitingForProfile;
        if (!outputEnabled) return MirrorActorPlaybackStatus.WaitingForTarget;
        if (requireLayout && !string.Equals(profile.LayoutId, loadedLayout, StringComparison.Ordinal))
        {
            ReleaseOutput();
            return MirrorActorPlaybackStatus.WaitingForLayout;
        }
        if (followScene && !sceneClock.HasValue) return MirrorActorPlaybackStatus.WaitingForFrame;
        if (begunRevision != desiredRevision)
        {
            requestedTarget = true;
            if (!target.TryBeginProfile(profile, desiredRevision)) return MirrorActorPlaybackStatus.WaitingForModel;
            begunRevision = desiredRevision;
        }
        if (!target.IsModelReady(begunRevision)) return MirrorActorPlaybackStatus.WaitingForModel;

        if (frame is null) return MirrorActorPlaybackStatus.WaitingForFrame;
        if (transientRecoveryAfterSequence is { } previousSequence)
        {
            // An existing state carried by a resumed scope update is not a fresh baseline.
            long? completedThrough = latestSequence > previousSequence ? frame.SampleTimeMs : null;
            target.ResetTransientRecovery(completedThrough);
            if (completedThrough.HasValue) transientRecoveryAfterSequence = null;
        }
        double? displayedAt = null;
        if (frame.SampleTimeMs.HasValue)
        {
            double now = MirrorMotionBuffer.MonotonicMilliseconds();
            if ((followScene ? sceneClock : motion.Read(now)) is not { } buffered)
                return MirrorActorPlaybackStatus.WaitingForFrame;
            var selected = SelectFrame(buffered);
            target.OfferLatestFrame(followScene ? selected.Frame : frame);
            if (!target.TryApplyBufferedFrame(buffered.Before.Frame, buffered.After?.Frame, buffered.Amount, selected.Sequence))
                return MirrorActorPlaybackStatus.WaitingForFrame;
            var previous = displayedSample;
            if (previous.HasValue && now - lastRenderAt > MaxLocalRenderGapMs)
            {
                previous = null;
                target.ResetTransientRecovery(frame.SampleTimeMs);
            }
            else if (previous?.Sequence < recoveryFloorSequence) previous = null;
            var skipped = motion.MarkDisplayed(previous, selected);
            if (previous is { } prior && skipped.Count != 0)
                target.OfferSkippedAnimationFrames(prior.At, skipped, selected.Frame);
            displayedSample = selected;
            lastRenderAt = now;
            LastApplied = new(buffered.Before.Sequence, buffered.After?.Sequence, buffered.At, buffered.Amount);
            displayedAt = buffered.At;
        }
        else if (appliedSequence != latestSequence)
        {
            if (!target.TryApplyFrame(frame, latestSequence)) return MirrorActorPlaybackStatus.WaitingForFrame;
            appliedSequence = latestSequence;
            LastApplied = new(latestSequence, null, null, 0);
        }
        while (cues.TryPeek(out var item))
        {
            if (item.Event.ExpiresAt > relayTime && item.At > displayedAt) break;
            if (item.Event.ExpiresAt > relayTime && !target.TryApplyCue(item.Cue, item.Event.Revision))
            {
                target.Advance();
                return MirrorActorPlaybackStatus.WaitingForCue;
            }
            Retire(cues.Dequeue().Event, applied: item.Event.ExpiresAt > relayTime);
        }
        target.Advance();
        return MirrorActorPlaybackStatus.Current;
    }

    public void Reset()
    {
        ReleaseOutput();
        profile = null;
        frame = null;
        LastReceived = null;
        RetirePendingCues(); motion.Clear();
        desiredRevision = latestSequence = lastCue = recoveryFloorSequence = 0;
        transientRecoveryAfterSequence = 0;
    }

    internal void ReplaceOutput(bool enabled, long eventCursor = 0)
    {
        ReleaseOutput();
        outputEnabled = enabled;
        RetirePendingCues();
        lastCue = Math.Max(lastCue, eventCursor);
    }

    private void RetirePendingCues()
    {
        while (cues.TryDequeue(out var item)) Retire(item.Event);
    }

    private void Retire(MirrorEvent item, bool applied = false)
    {
        if (!item.RequiresApplicationAck) return;
        pendingReliable.Remove(item.Revision);
        RetireEvent?.Invoke(item, applied);
    }

    private void ReleaseOutput()
    {
        if (requestedTarget) target.Release();
        requestedTarget = false;
        begunRevision = appliedSequence = 0;
        transientRecoveryAfterSequence = latestSequence;
        displayedSample = null;
        LastApplied = null;
    }
}
