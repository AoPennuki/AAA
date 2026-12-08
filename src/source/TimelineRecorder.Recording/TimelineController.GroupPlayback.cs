using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private sealed class GroupActorPlayback
    {
        public string Id="";public ActorBinding Binding=null!;
        public bool Started,RunWhilePaused,Paused;public float Time;
        public float? MatchedKeyTime;
        public HashSet<(uint Slot,bool Blend)> SingleSlots=new();
    }
    private readonly Dictionary<string,GroupActorPlayback> groupActorPlaybacks=new(StringComparer.Ordinal);
    public bool IsActorGroupPlaying(string group)=>ActorWorkspaceEntries.Any(a=>a.GroupName==group&&groupActorPlaybacks.ContainsKey(a.Id));
    internal bool IsActorLoopPlaying(string id) =>
        groupActorPlaybacks.TryGetValue(id, out var state) && !state.Paused && (!IsPlaybackPaused || state.RunWhilePaused);

    internal void ToggleActorLoop(string id)
    {
        if (!groupActorPlaybacks.TryGetValue(id, out var state))
        {
            PlayActorFromStartLoop(id);
            return;
        }
        if (IsActorLoopPlaying(id))
        {
            if (state.Started) FreezeActorAnimation(state.Binding);
            state.Paused = true;
        }
        else
        {
            state.Paused = false;
            state.RunWhilePaused = IsPlaybackPaused;
            RestorePausedAnimationSpeeds(state.Binding);
        }
        PublishBonePreview();
    }
    public int PlayActorGroup(string group)
    {
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var actors=ActorWorkspaceEntries.Where(a=>a.GroupName==group && !IsMirrorActorPinned(a)).ToArray();
        foreach(var actor in actors)RestartActorLoop(actor);
        UpdateGroupPlayback(0);
        if (actors.Length != 0) PublishBonePreview();
        return actors.Length;
    }
    public bool PlayActorFromStartLoop(string actorId)
    {
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId);if(actor==null||IsMirrorActorPinned(actor))return false;
        RestartActorLoop(actor);
        UpdateGroupPlayback(0);
        PublishBonePreview();
        return true;
    }
    private void RestartActorLoop(TimelineActorEntity actor)
    {
        ReleaseDirectorEndHolds(actor.Binding);
        ReleaseActorBoneKeyPreview(actor, 0);
        StopGroupActorPlayback(actor.Id);
        groupActorPlaybacks[actor.Id]=new(){Id=actor.Id,Binding=CloneBinding(actor.Binding),RunWhilePaused=IsPlaybackPaused};
        if(IsPlaybackPaused)
        {
            var index=pausedActorSpeeds.FindIndex(item=>SameActorBinding(item.Binding,actor.Binding));
            if(index>=0){var item=pausedActorSpeeds[index];if(!actorAnimationDriver.TryResume(item.Binding))actorAnimationDriver.TryApplyOverallSpeed(item.Binding,item.Speed);pausedActorSpeeds.RemoveAt(index);}
        }
    }
    private bool RunsWhilePaused(ActorBinding binding)=>groupActorPlaybacks.Values.Any(s=>!s.Paused&&s.RunWhilePaused&&SameActorBinding(s.Binding,binding));
    private bool IsActorLoopPaused(ActorBinding binding) =>
        groupActorPlaybacks.Values.Any(state => state.Paused && SameSceneBinding(state.Binding, binding));
    public void StopActorGroup(string group)
    {
        bool stopped = false;
        foreach (var actor in ActorWorkspaceEntries.Where(a => a.GroupName == group))
            stopped |= StopGroupActorPlayback(actor.Id);
        if (stopped) PublishBonePreview();
    }
    private bool StopGroupActorPlayback(string id)
    {
        if(!groupActorPlaybacks.Remove(id,out var state))return false;
        if (state.Paused && !IsPlaybackPaused) RestorePausedAnimationSpeeds(state.Binding);
        if (ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == id) is { } actor)
            ReleaseActorBoneKeyPreview(actor);
        StopManualAnimationLoop(state.Binding);
        return true;
    }

    private float GroupAnimationTime(GroupActorPlayback state) => state.MatchedKeyTime ?? state.Time * ActorAnimationPlaybackScale;

    private bool ResumeGroupBoneKeys()
    {
        bool resumed = false;
        foreach (var actor in ActorWorkspaceEntries)
        {
            if (!actor.BoneKeyPreviewTime.HasValue || !groupActorPlaybacks.ContainsKey(actor.Id)) continue;
            ReleaseActorBoneKeyPreview(actor);
            resumed = true;
        }
        return resumed;
    }
    private void ClearGroupPlayback(){foreach(string id in groupActorPlaybacks.Keys.ToArray())StopGroupActorPlayback(id);}
    private bool IsGroupPlaybackBinding(ActorBinding binding)=>groupActorPlaybacks.Values.Any(s=>SameActorBinding(s.Binding,binding));
    private void BeginGroupActor(TimelineActorEntity actor,GroupActorPlayback state)
    {
        var frames=actor.AnimationTimeline.Keyframes.Where(k=>!IsPlaybackHold(k.Id)).ToArray();
        bool useCurrent = frames.Length == 0;
        bool liveMouthLoop = useCurrent && actor.AnimationTimeline.LipKeyframes.Count == 0;
        if(useCurrent)
        {
            if(!actorAnimationDriver.TryReadAll(actor.Binding,out var current)||current==null)current=Array.Empty<ActorAnimationKeyframe>();
            frames=current.Where(k=>k.ActionTimelineId!=0).ToArray();
        }
        actorAnimationDriver.TryReset(actor.Binding);ReleasePlaybackGaze(actor.Binding);
        foreach(var slot in frames.Where(f => liveMouthLoop || AnimationLane(f) != "lip").GroupBy(f=>(f.Slot,f.Blend)).Where(g=>g.Count()==1))
        {
            var frame=CloneActorAnimationFrame(slot.First());frame.Interrupt=true;frame.Speed=ScaledActorAnimationSpeed(frame.Speed);
            if(!AnimationLaneEnabled(actor.Binding,frame)||ObserveMirrorAnimation(actor.Binding, frame, actorAnimationDriver.TryApply(actor.Binding,frame)))
            {
                var loop=new ManualAnimationLoop{Actor=actor,Binding=CloneBinding(actor.Binding),Frame=frame};SeedManualLoop(loop);
                manualAnimationLoops[ManualAnimationIdentity(actor.Binding)+":"+frame.Slot+":"+frame.Blend]=loop;
                state.SingleSlots.Add((frame.Slot,frame.Blend));
            }
        }
        var initial = LatestActorAnimationFramesAtOrBefore(actor.AnimationTimeline, 0).ToArray();
        if (useCurrent && !liveMouthLoop && !initial.Any(f => AnimationLane(f) == "lip") &&
            frames.FirstOrDefault(f => AnimationLane(f) == "lip") is { } liveMouth)
            TryApplyPlaybackActorAnimation(actor.Binding, liveMouth);
        foreach (var frame in initial)
            if (!state.SingleSlots.Contains((frame.Slot, frame.Blend))) TryApplyPlaybackActorAnimation(actor.Binding, frame);
        TriggerVfxAtOrBefore(actor.AnimationTimeline, actor.Binding, 0);
        state.Started=true;
    }
    private void TriggerGroupActorBetween(TimelineActorEntity actor,GroupActorPlayback state,float previous,float current)
    {
        foreach (var frame in ActorAnimationFramesBetween(actor.AnimationTimeline, previous, current))
            if (!state.SingleSlots.Contains((frame.Slot, frame.Blend))) TryApplyPlaybackActorAnimation(actor.Binding, frame);
    }
    private void UpdateGroupPlayback(float delta)
    {
        foreach(var state in groupActorPlaybacks.Values.ToArray())
        {
            if(state.Paused||IsPlaybackPaused&&!state.RunWhilePaused)continue;
            var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==state.Id);
            if(actor==null||!SameActorBinding(actor.Binding,state.Binding)){StopGroupActorPlayback(state.Id);continue;}
            if (actor.BoneKeyPreviewTime.HasValue) continue;
            if(appearanceDriver?.IsRedrawing(actor.Binding)==true||actorSpawnDriver?.Owns(actor.Binding)==true&&!actorSpawnDriver.IsReady(actor.Binding))continue;
            if(!state.Started)BeginGroupActor(actor,state);
            float period=ActorLoopPeriod(actor, previewLoop: true),previous=state.Time,next=previous+Math.Max(0,delta);
            float previousAnimation = GroupAnimationTime(state);
            // A key on the inclusive end of the loop remains visible until a tick advances time.
            bool advanced = next != previous;
            bool wrapped = advanced && period > .0005f && next >= period;
            if (advanced)
            {
                state.Time = period > .0005f ? next % period : 0;
                state.MatchedKeyTime = null;
            }
            float animationTime = GroupAnimationTime(state);
            if (advanced) TriggerLoopedVfxEvents(actor, previousAnimation, animationTime, period * ActorAnimationPlaybackScale,
                wrapped ? (int)MathF.Floor(next / period) : 0);
            if(wrapped)
            {
                TriggerGroupActorBetween(actor,state,previousAnimation,period*ActorAnimationPlaybackScale);
                foreach(var key in LatestActorAnimationFramesAtOrBefore(actor.AnimationTimeline,0).Where(k=>!state.SingleSlots.Contains((k.Slot,k.Blend))))TryApplyPlaybackActorAnimation(actor.Binding,key);
                previousAnimation = 0;
            }
            TriggerGroupActorBetween(actor,state,previousAnimation,animationTime);
            if(actor.TryGetCapability<PlaybackCapability>(out var capability)&&capability.IncludeRootTimeline)capability.PlayAt(state.Time*ActorRootPlaybackScale,actorDriver,actorAnimationDriver,false,actorSpawnDriver);
            ApplyActorGazeAtTime(actor.AnimationTimeline,actor.Binding,animationTime);
            ApplyActorAnimationSpeedsAtOrBefore(actor.AnimationTimeline,actor.Binding,animationTime);
        }
    }
}
