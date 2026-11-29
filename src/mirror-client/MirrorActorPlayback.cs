using System.Text.Json;
using System.Diagnostics;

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
    bool TryApplyCue(MirrorActorCue cue, long revision);
    void Advance() { }
    void Release();
}

// Consume network updates and drive the target serially on its owning thread.
public sealed class MirrorActorPlayback(IMirrorActorTarget target, Guid? role = null)
{
    public const string CueKey = "actor:cue";
    private const int MaxQueuedCues = 256;
    private readonly Queue<(MirrorEvent Event, MirrorActorCue Cue, long? At)> cues = new();
    private readonly MirrorMotionBuffer motion = new();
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
        var nextFrame = state is not null && state.ProfileRevision == latest.Revision && state.Sequence > latestSequence
            ? MirrorActorPackets.ReadFrame(state.Data, nextProfile)
            : null;
        List<(MirrorEvent Event, MirrorActorCue Cue)>? acceptedCues = null;
        long cueWatermark = lastCue;
        foreach (var item in update.Events)
        {
            if (item.Key != CueKey || item.Revision <= cueWatermark) continue;
            cueWatermark = item.Revision;
            if (!outputEnabled || item.ExpiresAt <= relayTime) continue;
            var cue = MirrorActorPackets.ReadCue(item.Data);
            if (cue.RoleId == nextProfile.RoleId && cue.ProfileRevision == latest.Revision)
                (acceptedCues ??= []).Add((item, cue));
        }
        int stillPending = profileChanged ? 0 : cues.Count(item => item.Event.ExpiresAt > relayTime);
        if (stillPending + (acceptedCues?.Count ?? 0) > MaxQueuedCues)
            throw new InvalidOperationException("The actor cannot keep up with the cue stream.");

        if (profileChanged)
        {
            motion.Clear();
            profile = nextProfile;
            desiredRevision = latest.Revision;
            frame = null;
            cues.Clear();
        }
        else
        {
            for (int i = cues.Count; i > 0; i--)
            {
                var pending = cues.Dequeue();
                if (pending.Event.ExpiresAt > relayTime) cues.Enqueue(pending);
            }
        }
        if (nextFrame != null)
        {
            frame = nextFrame;
            latestSequence = state!.Sequence;
            if (nextFrame.SampleTimeMs is { } sampleAt)
                motion.Add(latestSequence, sampleAt, MonotonicMilliseconds(), nextFrame);
            else motion.Clear();
        }
        if (acceptedCues != null)
            foreach (var (evt, cue) in acceptedCues) cues.Enqueue((evt, cue, frame?.SampleTimeMs));
        lastCue = cueWatermark;
    }

    public MirrorActorPlaybackStatus Advance(DateTimeOffset relayTime) => AdvanceCore(relayTime, requireLayout: false, null);

    public MirrorActorPlaybackStatus Advance(DateTimeOffset relayTime, string? loadedLayout) =>
        AdvanceCore(relayTime, requireLayout: true, loadedLayout);

    private MirrorActorPlaybackStatus AdvanceCore(DateTimeOffset relayTime, bool requireLayout, string? loadedLayout)
    {
        if (profile is null) return MirrorActorPlaybackStatus.WaitingForProfile;
        if (!outputEnabled) return MirrorActorPlaybackStatus.WaitingForTarget;
        if (requireLayout && !string.Equals(profile.LayoutId, loadedLayout, StringComparison.Ordinal))
        {
            ReleaseOutput();
            return MirrorActorPlaybackStatus.WaitingForLayout;
        }
        if (begunRevision != desiredRevision)
        {
            requestedTarget = true;
            if (!target.TryBeginProfile(profile, desiredRevision)) return MirrorActorPlaybackStatus.WaitingForModel;
            begunRevision = desiredRevision;
        }
        if (!target.IsModelReady(begunRevision)) return MirrorActorPlaybackStatus.WaitingForModel;

        if (frame is null) return MirrorActorPlaybackStatus.WaitingForFrame;
        double? displayedAt = null;
        if (frame.SampleTimeMs.HasValue)
        {
            if (motion.Read(MonotonicMilliseconds()) is not { } buffered)
                return MirrorActorPlaybackStatus.WaitingForFrame;
            var sequence = buffered.Amount >= 1 ? buffered.After?.Sequence ?? buffered.Before.Sequence : buffered.Before.Sequence;
            if (!target.TryApplyBufferedFrame(buffered.Before.Frame, buffered.After?.Frame, buffered.Amount, sequence))
                return MirrorActorPlaybackStatus.WaitingForFrame;
            displayedAt = buffered.At;
        }
        else if (appliedSequence != latestSequence)
        {
            if (!target.TryApplyFrame(frame, latestSequence)) return MirrorActorPlaybackStatus.WaitingForFrame;
            appliedSequence = latestSequence;
        }
        while (cues.TryPeek(out var item))
        {
            if (item.Event.ExpiresAt > relayTime && item.At > displayedAt) break;
            if (item.Event.ExpiresAt > relayTime && !target.TryApplyCue(item.Cue, item.Event.Revision))
            {
                target.Advance();
                return MirrorActorPlaybackStatus.WaitingForCue;
            }
            cues.Dequeue();
        }
        target.Advance();
        return MirrorActorPlaybackStatus.Current;
    }

    private static double MonotonicMilliseconds() => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()).TotalMilliseconds;

    public void Reset()
    {
        ReleaseOutput();
        profile = null;
        frame = null;
        cues.Clear(); motion.Clear();
        desiredRevision = latestSequence = lastCue = 0;
    }

    internal void ReplaceOutput(bool enabled, long eventCursor = 0)
    {
        ReleaseOutput();
        outputEnabled = enabled;
        cues.Clear();
        lastCue = Math.Max(lastCue, eventCursor);
    }

    private void ReleaseOutput()
    {
        if (requestedTarget) target.Release();
        requestedTarget = false;
        begunRevision = appliedSequence = 0;
    }
}
