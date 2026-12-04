using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public bool IsActorTrackEnabled(string actorId,string track)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId);
        if (actor == null) return true;
        if (ActorBoneLanes.IsLane(track)) return ActorBoneLanes.Enabled(actor.DisabledTracks, track);
        return !actor.DisabledTracks.Contains(track) && (!TrackParameter(track).HasValue || !actor.DisabledTracks.Contains("special"));
    }
    private bool ActorLaneEnabled(ActorBinding? binding,string track)
    {
        if(binding==null)return true;
        if (IsMirrorBindingReserved(binding)) return false;
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>SameActorBinding(a.Binding,binding));
        return actor==null||IsActorTrackEnabled(actor.Id,track);
    }
    private static string AnimationLane(ActorAnimationKeyframe frame)=>frame.Blend?"blend":frame.Slot==7?"lip":"anim";
    private bool AnimationLaneEnabled(ActorBinding binding,ActorAnimationKeyframe frame)=>ActorLaneEnabled(binding,AnimationLane(frame));
    public void SetActorTrackEnabled(string actorId,string track,bool enabled)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId);if(actor==null)return;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        if (enabled && track is (ActorBoneLanes.Body or ActorBoneLanes.Face or ActorBoneLanes.Rendered) &&
            actor.DisabledTracks.Remove(ActorBoneLanes.All))
        {
            actor.DisabledTracks.Add(ActorBoneLanes.Body);
            actor.DisabledTracks.Add(ActorBoneLanes.Face);
            actor.DisabledTracks.Add(ActorBoneLanes.Rendered);
        }
        if(enabled)actor.DisabledTracks.Remove(track);else actor.DisabledTracks.Add(track);
        if (ActorBoneLanes.IsLane(track))
        {
            PublishBonePreview();
            return;
        }
        if (IsMirrorActorPinned(actor)) return;
        if(!enabled)
        {
            if (track == "vfx") actorVfxDriver.ReleaseEvents(actor.Binding);
            if(track=="gaze")actorGazeDriver.Reset(actor.Binding);
            if(track=="native_eye") ResetNativeEyeForBinding(actor.Binding);
            if(TrackParameter(track) is {} channel)parameterDriver?.Reset(actor.Binding,channel);
            if(track=="special")foreach(var parameter in Enum.GetValues<ActorParameterChannel>())parameterDriver?.Reset(actor.Binding,parameter);
            if(track=="race")ResetRacePlayback(actor.Binding);
            ApplyMutedAnimationSpeeds(actor);return;
        }
        groupActorPlaybacks.TryGetValue(actor.Id, out var group);
        var (timeline, time, _) = ActorAnimationPlaybackSample(actor);
        if (track is "anim" or "blend" or "lip")
        {
            bool holdPause = pausedActorSpeeds.Any(item => SameSceneBinding(item.Binding, actor.Binding));
            var frames = LatestActorAnimationFramesAtOrBefore(timeline, time).Where(key => AnimationLane(key) == track).ToArray();
            foreach (var key in frames)
            {
                TryApplyPlaybackActorAnimation(actor.Binding, key);
                TryApplyPlaybackActorAnimationSpeed(actor.Binding, key);
            }
            if (track == "lip" && frames.Length == 0 && !BlendOwnsLipSlot(actor, timeline, time))
                actorAnimationDriver.TryApplySpeed(actor.Binding, 7, 1);
            foreach (var loop in manualAnimationLoops.Values.Where(l => SameActorBinding(l.Binding, actor.Binding) && AnimationLane(l.Frame) == track))
                actorAnimationDriver.TryApplyTimelineSpeed(actor.Binding, loop.Frame.ActionTimelineId, loop.Frame.Slot, loop.Frame.Speed);
            // Native dispatch lifts a saved pause so the event can start. The timeline still owns the hold.
            if (holdPause) PauseNativeAnimation(actor.Binding);
        }
        if(track is "gaze" or "native_eye" or "special" or "race"||TrackParameter(track).HasValue)ApplyActorGazeAtTime(timeline,actor.Binding,time);
        if (track != "root" || RecordsActorRoot(actor) || !actor.TryGetCapability<PlaybackCapability>(out var capability)) return;
        if (actor.BoneKeyPreviewTime.HasValue)
            RefreshEditedRoot(actor.Id);
        else if ((IsActorPlaying || pausedPlayback?.Actor == true) && RootPlaybackOwns(actor) &&
            TryGetRootPlaybackTimelines(out var root, out _) && root.Keyframes.Count != 0)
            ApplyActorRootAndMount(actor.Binding, TimelineMath.Sample(root, actorPlaybackTime));
        else if (group != null)
            capability.PlayAt(group.Time * ActorRootPlaybackScale, actorDriver, actorAnimationDriver, false, actorSpawnDriver);
        else if ((IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) &&
            (actorWorkspacePlaybackEntityIds == null || actorWorkspacePlaybackEntityIds.Contains(actor.Id)))
            capability.PlayAt(ActorRootTime(actor, actorWorkspacePlaybackTime), actorDriver, actorAnimationDriver, false, actorSpawnDriver);
        else if (IsDirectorPlaying || pausedPlayback?.Director == true)
            capability.PlayAt(ActorRootTime(actor, directorActorRootPlaybackTime), actorDriver, actorAnimationDriver, false, actorSpawnDriver);
        else if (scrubbingBoneTracks) RefreshEditedRoot(actor.Id);
    }
    private bool BlendOwnsLipSlot(TimelineActorEntity actor, ActorAnimationTimeline timeline, float time)
    {
        if (!IsActorTrackEnabled(actor.Id, "blend")) return false;
        bool hasSample = actorAnimationDriver.TryReadPlaybackSample(actor.Binding, 7, out var live);
        bool Owns(ActorAnimationKeyframe frame) => frame.Blend && frame.Slot == 7 && frame.ActionTimelineId != 0 &&
            (!hasSample || live.TimelineId == frame.ActionTimelineId);
        return LatestActorAnimationFramesAtOrBefore(timeline, time).Any(Owns) ||
            manualAnimationLoops.Values.Any(loop => SameActorBinding(actor.Binding, loop.Binding) && Owns(loop.Frame));
    }

    private void ApplyMutedAnimationSpeeds(TimelineActorEntity actor)
    {
        if (IsMirrorActorPinned(actor)) return;
        foreach(string lane in new[]{"anim","blend","lip"})
        {
            if(IsActorTrackEnabled(actor.Id,lane))continue;
            if (mutedAnimationPreviews.Contains((ManualAnimationIdentity(actor.Binding), lane)) &&
                !IsGroupPlaybackBinding(actor.Binding))
                continue;
            var (timeline, time, _) = ActorAnimationPlaybackSample(actor);
            var frames=LatestActorAnimationFramesAtOrBefore(timeline, time).Where(k=>AnimationLane(k)==lane)
                .Concat(manualAnimationLoops.Values.Where(l=>SameActorBinding(l.Binding,actor.Binding)&&AnimationLane(l.Frame)==lane).Select(l=>l.Frame)).ToArray();
            foreach(var frame in frames.Where(f=>f.ActionTimelineId!=0))
                actorAnimationDriver.TryApplyTimelineSpeed(actor.Binding,frame.ActionTimelineId,frame.Slot,0);
            if (lane == "lip" && frames.Length == 0 && !BlendOwnsLipSlot(actor, timeline, time))
                actorAnimationDriver.TryApplySpeed(actor.Binding, 7, 0);
        }
    }
    private void UpdateMutedTracks()
    {foreach(var actor in ActorWorkspaceEntries)if(actor.DisabledTracks.Count!=0)ApplyMutedAnimationSpeeds(actor);}
}
