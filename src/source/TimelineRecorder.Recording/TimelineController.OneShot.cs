using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
using TimelineRecorder.Entities;

#nullable enable annotations

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private sealed class OneShot
    {
        public ActorBinding Binding=null!;
        public ActorAnimationKeyframe Frame=null!;
        public bool Seen,HadScheduler,Finished;public float LastTimestamp;
        public bool Rejected;
        public float ResourceDuration;
    }
    private sealed record OneShotTail(ActorAnimationKeyframe Frame, ActorBinding InitialBinding, float ResourceDuration,
        TimelineActorEntity? Actor)
    {
        public ActorBinding Binding => Actor?.Binding ?? InitialBinding;
    }
    private readonly Dictionary<string,OneShot> oneShots=new();
    // With missing clip metadata, an absent/stalled native scheduler can
    // otherwise keep the entire scene playing indefinitely after its last key.
    private const float UnmeasuredAnimationTailGraceSeconds = 5f;
    private bool directorCompleted;
    private float directorAuthoredEnd;
    private OneShotTail[] oneShotTails = Array.Empty<OneShotTail>();
    private readonly Dictionary<string, (ActorBinding Binding, float Speed)> directorEndHolds = new();

    private void ReleaseDirectorEndHolds(ActorBinding? only = null)
    {
        if (directorEndHolds.Count == 0) return;
        foreach (var (id, hold) in directorEndHolds.ToArray())
        {
            if (only != null && !SameActorBinding(hold.Binding, only)) continue;
            actorAnimationDriver.CancelSeek(hold.Binding);
            if (!actorAnimationDriver.TryResume(hold.Binding) && actorAnimationDriver.TryRead(hold.Binding, out var live) &&
                Math.Abs(live.Speed) < .0001f) actorAnimationDriver.TryApplyOverallSpeed(hold.Binding, hold.Speed);
            directorEndHolds.Remove(id);
        }
    }

    private void HoldDirectorEndActions()
    {
        foreach (var actor in oneShots.Values.Where(s => !s.Rejected && s.Frame.ActionTimelineId != 0 &&
                     AnimationLaneEnabled(s.Binding, s.Frame) && !IsGroupPlaybackBinding(s.Binding))
                 .GroupBy(s => ManualAnimationIdentity(s.Binding)))
        {
            var binding = actor.First().Binding;
            bool hasBase = actorAnimationDriver.TryRead(binding, out var live);
            float speed = hasBase ? live.Speed : 1;
            bool ownsActiveAction = false, seeking = false;
            foreach (var shot in actor)
            {
                var frame = shot.Frame;
                string shotKey = DirectorShotKey(binding, frame);
                bool hasTerminalFrame = oneShotTails.Any(tail => IsDirectorTail(tail) && tail.Frame.Id == frame.Id &&
                    DirectorShotKey(tail.Binding, tail.Frame) == shotKey);
                ushort? current = actorAnimationDriver.TryReadTimelineSample(binding, frame.ActionTimelineId, frame.Slot, out var sample)
                    ? sample.TimelineId : hasBase && live.Slot == frame.Slot ? live.ActionTimelineId : null;
                if (current == frame.ActionTimelineId)
                {
                    ownsActiveAction = true;
                    if (hasTerminalFrame && shot.ResourceDuration > 0)
                    {
                        GetAnimationMarkerTiming(binding, frame, shot.ResourceDuration, out float seconds, out _);
                        actorAnimationDriver.TryPositionActiveMotion(binding, frame, seconds);
                    }
                }
                else if (hasTerminalFrame && current is 0 or 3 && shot.ResourceDuration > 0)
                {
                    GetAnimationMarkerTiming(binding, frame, shot.ResourceDuration, out float seconds, out _);
                    seeking |= actorAnimationDriver.TrySeek(binding, frame, seconds);
                }
            }
            // An asynchronous seek pauses its own actor once the requested motion loads.
            if (seeking || ownsActiveAction && PauseNativeAnimation(binding))
                directorEndHolds[actor.Key] = (CloneBinding(binding), speed);
            else AnimationScrubWarning = "该演员的末帧无法从当前原生动作确认。";
        }
    }

    private void ResetDirectorAnimationAtEnd()
    {
        var bindings = oneShots.Values.Where(shot => !shot.Rejected).Select(shot => shot.Binding);
        foreach (var binding in bindings.DistinctBy(ManualAnimationIdentity))
        {
            if (IsGroupPlaybackBinding(binding) || HasSeparateAnimationPlayback(binding) ||
                manualAnimationLoops.Values.Any(loop => SameActorBinding(loop.Binding, binding))) continue;
            ReleaseActorKeyScrub(binding);
            actorAnimationDriver.TryReset(binding);
        }
    }

    private void CompleteDirectorPlayback(float end)
    {
        bool overshot = Math.Abs(end - directorPlaybackTime) > .00001f;
        DirectorCurrentTime = end;
        SyncDirectorPlaybackClocks(DirectorCurrentTime);
        if (overshot)
            ApplyDirectorAtTime(directorCameraPlaybackTime, directorCameraPlaybackTime,
                directorActorRootPlaybackTime, directorActorRootPlaybackTime,
                directorActorAnimationPlaybackTime, directorActorAnimationPlaybackTime, initialTrigger: false);
        if (ResetAnimationOnDirectorEnd) ResetDirectorAnimationAtEnd();
        else HoldDirectorEndActions();
        IsDirectorPlaying = false;
        directorCompleted = true;
        StopReferenceAudio();
        FinishDirectorCameraOutput();
        if (ActorWorkspaceEntries.Count > 0) MarkRenderedTakesCompleted(GetActorWorkspacePlaybackEntries()
            .Where(actor => !directorEndHolds.ContainsKey(ManualAnimationIdentity(actor.Binding)) && !IsGroupPlaybackBinding(actor.Binding)));
        else MarkRenderedTakesCompleted(ActorAnimationTimeline.Binding);
        oneShots.Clear();
    }
    private void CaptureOneShotTails()
    {
        if (ActorWorkspaceEntries.Count != 0)
            oneShotTails = GetActorWorkspacePlaybackEntries().Where(actor => !actor.LoopPlayback).SelectMany(actor =>
                GetTails(actor.AnimationTimeline, actor.Binding, actor)).ToArray();
        else if (ActorAnimationTimeline.Keyframes.Count != 0 && GetActorAnimationPlaybackBinding() is { } binding)
            oneShotTails = GetTails(ActorAnimationTimeline, binding).ToArray();
        else oneShotTails = Array.Empty<OneShotTail>();

        IEnumerable<OneShotTail> GetTails(ActorAnimationTimeline timeline, ActorBinding binding, TimelineActorEntity? actor = null) =>
            LatestActorAnimationFramesAtOrBefore(timeline, float.MaxValue)
                .Where(frame => frame.ActionTimelineId != 0 && frame.Speed > 0 && AnimationLane(frame) != "lip" && AnimationLaneEnabled(binding, frame))
                .Select(frame =>
                {
                    float duration = ReadOneShotDuration(binding, frame, out bool loops);
                    return (Frame: frame, Duration: duration, Loops: loops);
                })
                .Where(clip => !clip.Loops)
                .Select(clip => new OneShotTail(clip.Frame, binding, clip.Duration, actor));
    }

    private float ReadOneShotDuration(ActorBinding binding, ActorAnimationKeyframe frame, out bool loops)
    {
        bool read = actorAnimationDriver.TryGetClipTiming(binding, frame.ActionTimelineId, out var clip);
        loops = read && clip is { Loop: true };
        return read && clip is { Loop: false, Duration: > 0 } ? clip.Duration : 0;
    }

    private OneShot? FindDirectorTailShot(OneShotTail tail) =>
        oneShots.TryGetValue(DirectorShotKey(tail.Binding, tail.Frame), out var shot) &&
        shot.Frame.Id == tail.Frame.Id ? shot : null;

    private float? GetDirectorTailEnd(OneShotTail tail, OneShot? shot)
    {
        float duration = shot?.ResourceDuration ?? tail.ResourceDuration;
        return duration > 0 ? GetAnimationEndMarker(tail.Frame.Id, tail.Binding, tail.Frame, duration)?.Time : null;
    }

    private float GetDirectorClipPlaybackEnd(bool includeUnstarted = true)
    {
        float end = 0;
        foreach (var tail in oneShotTails)
        {
            if (!IsDirectorTail(tail)) continue;
            var shot = FindDirectorTailShot(tail);
            if (shot == null ? !includeUnstarted : shot.Rejected) continue;
            if (GetDirectorTailEnd(tail, shot) is { } time) end = Math.Max(end, time);
        }
        return end;
    }
    private static string DirectorShotKey(ActorBinding binding, ActorAnimationKeyframe frame) =>
        ManualAnimationIdentity(binding) + ":" + frame.Slot + ":" + frame.Blend;

    private bool IsDirectorTail(OneShotTail tail) => tail.Actor?.LoopPlayback != true &&
        !IsGroupPlaybackBinding(tail.Binding) && AnimationLaneEnabled(tail.Binding, tail.Frame);

    private bool HasUnstartedDirectorTail() =>
        oneShotTails.Any(tail => IsDirectorTail(tail) && FindDirectorTailShot(tail) == null);

    private bool HasPendingDirectorTail(bool unknownTimingOnly = false) =>
        oneShotTails.Any(tail => IsDirectorTail(tail) &&
            FindDirectorTailShot(tail) is { Rejected: false } shot && (!unknownTimingOnly || shot.ResourceDuration <= 0));

    private void TrackOneShot(ActorBinding binding, ActorAnimationKeyframe frame, bool rejected = false)
    {
        var value = new OneShot { Binding = CloneBinding(binding), Frame = CloneActorAnimationFrame(frame), Rejected = rejected };
        if (!rejected)
        {
            if (actorAnimationDriver.TryReadTimelineSample(binding, frame.ActionTimelineId, frame.Slot, out var sample))
            {
                value.Seen = sample.TimelineId == frame.ActionTimelineId;
                value.HadScheduler = value.Seen && sample.HasScheduler;
                value.LastTimestamp = sample.Timestamp;
            }
            value.ResourceDuration = ReadOneShotDuration(binding, frame, out _);
        }
        oneShots[DirectorShotKey(binding, frame)] = value;
    }

    private void UpdateOneShotCompletion()
    {
        if(!IsDirectorPlaying||LoopDirectorPlayback||IsCameraRecording||IsActorRecording||IsActorAnimationRecording||IsActorWorkspaceRecording)return;
        if (oneShotTails.Length == 0) return;
        bool allEnded = true;
        bool observedEnd = false;
        bool hasPlayableTail = false;
        float end = directorAuthoredEnd;
        foreach(var item in oneShotTails)
        {
            if (!IsDirectorTail(item)) continue;
            var frame=item.Frame;var binding=item.Binding;
            // A tail skipped at its authored key (for example during redraw) cannot extend playback.
            if (FindDirectorTailShot(item) is not { Rejected: false } shot) continue;
            hasPlayableTail = true;
            if(frame.Speed<=0){allEnded=false;continue;}
            if (GetDirectorTailEnd(item, shot) is { } time)
            {
                end = Math.Max(end, time);
                shot.Finished = DirectorCurrentTime >= time;
            }
            else if(actorAnimationDriver.TryReadTimelineSample(binding,frame.ActionTimelineId,frame.Slot,out var sample))
            {
                observedEnd = true;
                bool expected=sample.TimelineId==frame.ActionTimelineId;
                // Waiting/stalled clocks are valid BOSS scheduler states.
                shot.Finished|=shot.Seen&&((shot.HadScheduler&&!sample.HasScheduler)||(!expected&&sample.TimelineId is 0 or 3)||(expected&&sample.Timestamp+.0001f<shot.LastTimestamp));
                if(expected){shot.Seen=true;shot.HadScheduler|=sample.HasScheduler;}shot.LastTimestamp=sample.Timestamp;
            }
            allEnded&=shot.Finished;
        }
        if (!hasPlayableTail || !allEnded || DirectorCurrentTime < end) return;
        CompleteDirectorPlayback(observedEnd ? DirectorCurrentTime : end);
    }
}
