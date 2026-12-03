using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public string AnimationScrubWarning {get;private set;}="";
    private readonly Dictionary<string,ActorBinding> scrubbedAnimations=new();
    private readonly Dictionary<string,string> scrubbedEventKeys=new();
    private readonly HashSet<(string Actor, string Lane)> mutedAnimationPreviews = new();
    private readonly HashSet<(string Actor, uint Slot, bool Blend)> eventsToStartAfterScrub = new();
    private void PreviewActorAnimationsAtCursor(float time, bool includeVfx = false)
    {
        AnimationScrubWarning="";
        void Preview(ActorAnimationTimeline timeline, ActorBinding binding, float phase, float? clockScale = null)
        {
            PreviewAnimationPhase(timeline, binding, phase, clockScale);
            ApplyActorGazeAtTime(timeline, binding, phase);
            actorVfxDriver.ReleaseEvents(binding, phase);
            if (includeVfx) TriggerVfxAtOrBefore(timeline, binding, phase, preview: true);
        }
        if (pausedPlayback is { Actor: true } && DrivesRootAnimation && TryGetRootPlaybackTimelines(out _, out var rootAnimation))
            Preview(rootAnimation, rootPlaybackBinding, actorPlaybackTime, ActorRootPlaybackScale);
        if (pausedPlayback is { Multi: true })
        {
            foreach (var track in ActorAnimationTracks)
                if (!IsGroupPlaybackBinding(track.Binding))
                    Preview(track.Timeline, track.Binding, multiActorAnimationPlaybackTime);
            return;
        }
        if (pausedPlayback is { Animation: true })
        {
            if (singleAnimationBinding is { } solo && !IsGroupPlaybackBinding(solo) && SingleAnimationTimeline() is { } timeline)
                Preview(timeline, solo, actorAnimationPlaybackTime);
            return;
        }
        if (pausedPlayback?.Actor == true) return;
        if (ActorWorkspaceEntries.Count == 0)
        {
            if (GetActorAnimationPlaybackBinding() is { } binding)
            {
                PreviewAnimationPhase(ActorAnimationTimeline, binding, time);
                actorVfxDriver.ReleaseEvents(binding, time);
                if (includeVfx) TriggerVfxAtOrBefore(ActorAnimationTimeline, binding, time, preview: true);
            }
            PreviewActorGazeAt(time);
            return;
        }
        foreach(var actor in GetActorWorkspacePlaybackEntries())
            Preview(actor.AnimationTimeline, actor.Binding, ActorAnimationTime(actor, time));
    }
    private void PreviewAnimationPhase(ActorAnimationTimeline timeline, ActorBinding? binding, float time,
        float? clockScale = null, bool keepPoseOnSeekFailure = false)
    {
        if(binding==null||appearanceDriver?.IsRedrawing(binding)==true)return;
        string identity = ManualAnimationIdentity(binding);
        eventsToStartAfterScrub.RemoveWhere(eventKey => eventKey.Actor == identity);
        var frames = LatestActorAnimationFramesAtOrBefore(timeline, time).ToList();
        var blend = frames.FirstOrDefault(f => f is { Slot: 7, Blend: true });
        var lip = frames.FirstOrDefault(f => f is { Slot: 7, Blend: false });
        if (blend != null && lip != null && AnimationLaneEnabled(binding, blend) != AnimationLaneEnabled(binding, lip))
        {
            // A muted scrub may preview a separate partition. Protect the enabled writer
            // when the native sequencer shares slot 7 or has not confirmed a different slot.
            bool separate = blend.ActionTimelineId != 0 &&
                actorAnimationDriver.TryReadTimelineSample(binding, blend.ActionTimelineId, 7, out var live) &&
                live.TimelineId == blend.ActionTimelineId && live.Slot != 7;
            if (!separate) frames.Remove(AnimationLaneEnabled(binding, blend) ? lip : blend);
        }

        if (scrubbedAnimations.ContainsKey(identity) && (frames.Count == 0 ||
            mutedAnimationPreviews.Any(p => p.Actor == identity && !frames.Any(f => f.ActionTimelineId != 0 && AnimationLane(f) == p.Lane))))
        {
            ResetScrubbedAnimation(binding);
            scrubbedAnimations.Remove(identity);
            foreach (string key in scrubbedEventKeys.Keys.Where(k => k.StartsWith(identity + ":", StringComparison.Ordinal)).ToArray())
                scrubbedEventKeys.Remove(key);
        }

        foreach (var frame in frames)
            PreviewAnimationFramePhase(binding, frame, time, clockScale ?? ActorAnimationPlaybackScale, keepPoseOnSeekFailure);
    }

    private void PreviewAnimationFramePhase(ActorBinding binding, ActorAnimationKeyframe frame, float time, float clockScale,
        bool keepPoseOnSeekFailure)
    {
        bool enabled = AnimationLaneEnabled(binding, frame);
        if (!enabled && frame.ActionTimelineId == 0)
            return;

        var native=CloneActorAnimationFrame(frame);native.Speed=ScaledActorAnimationSpeed(frame.Speed);
        GetAnimationMarkerTiming(binding,frame,0,out _,out float runtimeRate);
        float seconds=Math.Max(0,time-frame.Time)*native.Speed*runtimeRate/clockScale;
        string eventScope=ManualAnimationIdentity(binding)+":"+frame.Slot+":"+frame.Blend;
        string eventVersion=$"{frame.Id}:{frame.ActionTimelineId}:{frame.Slot}:{frame.Blend}";
        if (AnimationLane(frame) == "lip" && frame.ActionTimelineId == 0)
        {
            // A mouth stop has no clip phase. Clear its override even while an unrelated clip is paused.
            if (!actorAnimationDriver.TryApply(binding, native))
                AnimationScrubWarning = "未能解除当前口型。";
            scrubbedEventKeys.Remove(eventScope);
            return;
        }
        bool requested=actorAnimationDriver.TrySeek(binding,native,seconds);
        if (requested)
        {
            // The native driver relinquishes its saved pause when it accepts a new seek.
            if (keepPoseOnSeekFailure) pausedActorSpeeds.RemoveAll(item => SameSceneBinding(item.Binding, binding));
            if (!IsGroupPlaybackBinding(binding)) StopManualAnimationChannel(binding, frame);
            if (enabled)
                TrackOneShot(binding, frame);
            else
                mutedAnimationPreviews.Add((ManualAnimationIdentity(binding), AnimationLane(frame)));
        }
        if (!requested)
            AnimationScrubWarning = $"动画 {frame.ActionTimelineId} 暂不支持精确拖动定位。";
        if (!requested && keepPoseOnSeekFailure)
        {
            // Starting a new native motion can release an existing pause before reporting failure.
            if (pausedActorSpeeds.Any(item => SameSceneBinding(item.Binding, binding))) PauseNativeAnimation(binding);
            return;
        }
        if (!requested && !enabled) return;
        if (!requested && IsPlaybackPaused)
            eventsToStartAfterScrub.Add((ManualAnimationIdentity(binding), frame.Slot, frame.Blend));
        if(!requested&&!IsPlaybackPaused&&(!scrubbedEventKeys.TryGetValue(eventScope,out var previous)||previous!=eventVersion))
        {
            if(frame.Slot==7)actorAnimationDriver.TryApply(binding,native);
            else TryApplyPlaybackActorAnimation(binding,frame);
        }
        scrubbedEventKeys[eventScope]=eventVersion;

        scrubbedAnimations[ManualAnimationIdentity(binding)]=CloneBinding(binding);
    }

    private sealed record MotionObservation(ActorBinding Binding, ushort Id, uint Slot, bool Blend, float Duration, float Rate);
    private readonly Dictionary<string,MotionObservation> motionObservations=new();
    private float animationObservationDelay;
    private void ObserveAnimationClocks(float delta)
    {
        animationObservationDelay-=delta;if(animationObservationDelay>0||IsPlaybackPaused)return;
        animationObservationDelay=.1f;
        foreach (var actor in ActorWorkspaceEntries)
        {
            if (groupActorPlaybacks.TryGetValue(actor.Id, out var group))
                ObserveAnimationClock(actor.Binding, actor.AnimationTimeline, GroupAnimationTime(group));
            else if (IsDirectorPlaying || IsActorWorkspacePlaying &&
                (actorWorkspacePlaybackEntityIds == null || actorWorkspacePlaybackEntityIds.Contains(actor.Id)))
                ObserveAnimationClock(actor.Binding, actor.AnimationTimeline, ActorAnimationTime(actor,
                    IsActorWorkspacePlaying ? actorWorkspaceAnimationPlaybackTime : directorActorAnimationPlaybackTime));
        }
        if (IsActorPlaying && DrivesRootAnimation && TryGetRootPlaybackTimelines(out _, out var rootAnimation))
            ObserveAnimationClock(rootPlaybackBinding, rootAnimation, actorPlaybackTime);
        if (IsActorAnimationPlaying && singleAnimationBinding is { } binding && !IsGroupPlaybackBinding(binding) &&
            SingleAnimationTimeline() is { } timeline)
            ObserveAnimationClock(binding, timeline, actorAnimationPlaybackTime);
        if (IsMultiActorAnimationPlaying)
            foreach (var track in ActorAnimationTracks.Where(track => !IsGroupPlaybackBinding(track.Binding)))
                ObserveAnimationClock(track.Binding, track.Timeline, multiActorAnimationPlaybackTime);
    }

    private void ObserveAnimationClock(ActorBinding binding, ActorAnimationTimeline timeline, float time)
    {
        foreach (var frame in LatestActorAnimationFramesAtOrBefore(timeline, time))
        {
            float speed = ScaledActorAnimationSpeed(frame.Speed);
            if (frame.ActionTimelineId == 0 || frame.Blend || frame.Slot != 0 || speed <= 0 || !AnimationLaneEnabled(binding, frame)) continue;
            if (!actorAnimationDriver.TryReadTimelineSample(binding, frame.ActionTimelineId, 0, out var sample) &&
                !actorAnimationDriver.TryReadPlaybackSample(binding, 0, out sample)) continue;
            if (sample.TimelineId != frame.ActionTimelineId ||
                !actorAnimationDriver.TryReadNativeMotion(binding, frame.ActionTimelineId, out var clock)) continue;
            float rate = clock.PlaybackSpeed / speed;
            if (!float.IsFinite(rate) || rate <= 0 || !float.IsFinite(clock.Duration) || clock.Duration <= 0) continue;
            string key = ManualAnimationIdentity(binding) + ":" + frame.Id;
            if (motionObservations.Count >= 4096 && !motionObservations.ContainsKey(key))
                motionObservations.Remove(motionObservations.Keys.First());
            motionObservations[key] = new(CloneBinding(binding), frame.ActionTimelineId, frame.Slot, frame.Blend, clock.Duration, rate);
        }
    }
    public bool GetAnimationMarkerTiming(ActorBinding binding,ActorAnimationKeyframe frame,float resourceDuration,out float duration,out float rate)
    {
        duration=resourceDuration;rate=1;
        if (!motionObservations.TryGetValue(ManualAnimationIdentity(binding) + ":" + frame.Id, out var observation) ||
            observation.Id != frame.ActionTimelineId || observation.Slot != frame.Slot || observation.Blend != frame.Blend ||
            !SameActorBinding(observation.Binding, binding)) return false;
        duration = observation.Duration;
        rate = observation.Rate;
        return true;
    }

    internal AnimationEndMarker? GetAnimationEndMarker(string token, ActorBinding binding, ActorAnimationKeyframe frame,
        float resourceDuration, bool loops = false, float? interruptedAt = null)
    {
        bool observed = GetAnimationMarkerTiming(binding, frame, resourceDuration, out float duration, out float rate);
        var marker = AnimationEndMarker.Create(token, frame.Blend ? "blend" : "anim",
            ToDirectorActorAnimationTime(frame.Time), duration, frame.Speed, ActorAnimationPlaybackScale, loops, rate, interruptedAt);
        return marker == null ? null : marker with { NativeClockVerified = observed };
    }

    private void ResetScrubbedAnimation(ActorBinding binding)
    {
        string identity = ManualAnimationIdentity(binding);
        actorAnimationDriver.TryReset(binding);
        pausedActorSpeeds.RemoveAll(p => SameActorBinding(p.Binding, binding));
        mutedAnimationPreviews.RemoveWhere(p => p.Actor == identity);
        foreach (var key in oneShots.Where(p => SameActorBinding(p.Value.Binding, binding)).Select(p => p.Key).ToArray())
            oneShots.Remove(key);
    }

    private void ForgetActorScrub(string identity)
    {
        if (scrubbedAnimations.Remove(identity))
            foreach (var key in scrubbedEventKeys.Keys.Where(k => k.StartsWith(identity + ":", StringComparison.Ordinal)).ToArray())
                scrubbedEventKeys.Remove(key);
        mutedAnimationPreviews.RemoveWhere(p => p.Actor == identity);
        eventsToStartAfterScrub.RemoveWhere(p => p.Actor == identity);
    }

    private void ReleaseAnimationScrub(PausedPlayback? resume = null)
    {
        // Resuming one transport must leave another role's explicitly selected clip at its sampled phase.
        var retained = resume is { Director: false } ? ActorWorkspaceEntries.Where(actor => actor.BoneKeyPreviewTime.HasValue)
            .Select(actor => ManualAnimationIdentity(actor.Binding)).ToHashSet() : null;
        var restoredActors = new HashSet<string>();
        foreach (var (identity, binding) in scrubbedAnimations)
        {
            if (retained?.Contains(identity) == true || IsGroupPlaybackBinding(binding))
                continue;

            if (mutedAnimationPreviews.Any(p => p.Actor == identity))
            {
                ResetScrubbedAnimation(binding);
                restoredActors.Add(identity);
            }
            else
            {
                actorAnimationDriver.CancelSeek(binding);
                actorAnimationDriver.TryResume(binding);
            }
        }
        if (resume is { } paused && (paused.ResetAnimations || restoredActors.Count != 0 || eventsToStartAfterScrub.Count != 0))
        {
            // Re-enter the authored event when its exact pose was unavailable.
            // A successfully scrubbed layer keeps its phase on resume.
            void RestoreEvents(ActorBinding binding, ActorAnimationTimeline timeline, float time)
            {
                string identity = ManualAnimationIdentity(binding);
                bool restoreAll = restoredActors.Contains(identity) ||
                    (paused.ResetAnimations && !scrubbedAnimations.ContainsKey(identity));
                foreach (var frame in LatestActorAnimationFramesAtOrBefore(timeline, time))
                {
                    if (!restoreAll && !eventsToStartAfterScrub.Contains((identity, frame.Slot, frame.Blend))) continue;
                    if (paused.ResetAnimations && restoreAll && frame.ActionTimelineId != 0 && frame.Speed > 0 &&
                        actorAnimationDriver.TryGetClipTiming(binding, frame.ActionTimelineId, out var clip) &&
                        clip is { Loop: false, Duration: > 0 } &&
                        GetAnimationEndMarker(frame.Id, binding, frame, clip.Duration) is { } end &&
                        ToDirectorActorAnimationTime(time) >= end.Time) continue;
                    TryApplyPlaybackActorAnimation(binding, frame);
                }
            }

            if (paused.Director && ActorWorkspaceEntries.Count != 0)
                foreach (var actor in GetActorWorkspacePlaybackEntries())
                    RestoreEvents(actor.Binding, actor.AnimationTimeline, ActorAnimationTime(actor, directorActorAnimationPlaybackTime));
            else if (paused.Director && GetActorAnimationPlaybackBinding() is { } current)
                RestoreEvents(current, ActorAnimationTimeline, directorActorAnimationPlaybackTime);
            if (paused.Workspace)
                foreach (var actor in GetActorWorkspacePlaybackEntries())
                    RestoreEvents(actor.Binding, actor.AnimationTimeline, ActorAnimationTime(actor, actorWorkspaceAnimationPlaybackTime));
            if (paused.Multi)
                foreach (var track in ActorAnimationTracks)
                    RestoreEvents(track.Binding, track.Timeline, multiActorAnimationPlaybackTime);
            if (paused.Animation && singleAnimationBinding is { } solo && SingleAnimationTimeline() is { } timeline)
                RestoreEvents(solo, timeline, actorAnimationPlaybackTime);
            if (paused.Actor && DrivesRootAnimation && TryGetRootPlaybackTimelines(out _, out var rootAnimation))
                RestoreEvents(rootPlaybackBinding, rootAnimation, actorPlaybackTime);
        }
        if (retained is { Count: > 0 })
        {
            foreach (var id in scrubbedAnimations.Keys.Where(id => !retained.Contains(id)).ToArray())
                ForgetActorScrub(id);
        }
        else
        {
            scrubbedAnimations.Clear();
            scrubbedEventKeys.Clear();
            mutedAnimationPreviews.Clear();
            eventsToStartAfterScrub.Clear();
        }
        AnimationScrubWarning = "";
    }
}
