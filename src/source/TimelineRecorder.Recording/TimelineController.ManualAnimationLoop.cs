using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private sealed class ManualAnimationLoop
    {
        public TimelineActorEntity? Actor;
        public ActorBinding Binding=null!;
        public ActorAnimationKeyframe Frame=null!;
        public float Elapsed;
        public bool Seen,HadScheduler,RunWhilePaused;
    }
    private readonly Dictionary<string,ManualAnimationLoop> manualAnimationLoops=new();
    private static string ManualAnimationIdentity(ActorBinding b)=>$"{b.GameObjectId}:{b.EntityId}:{b.ObjectIndex}:{b.DataId}";
    public bool PlayManualActorAnimationLoop()
    {
        var binding=SelectedActorWorkspaceEntry?.Binding??actorDriver.CurrentBinding;
        if(binding==null||manualActorAnimationFrame.ActionTimelineId==0||!AnimationLaneEnabled(binding,manualActorAnimationFrame))return false;
        var frame=CloneActorAnimationFrame(manualActorAnimationFrame);frame.Interrupt=true;
        ReleaseDirectorEndHolds(binding);
        if(!ObserveMirrorAnimation(binding, frame, actorAnimationDriver.TryApply(binding,frame)))return false;
        var loop=new ManualAnimationLoop{Actor=SelectedActorWorkspaceEntry,Binding=CloneBinding(binding),Frame=frame,RunWhilePaused=IsPlaybackPaused};
        SeedManualLoop(loop);manualAnimationLoops[ManualAnimationIdentity(binding)+":"+frame.Slot+":"+frame.Blend]=loop;
        pausedActorSpeeds.RemoveAll(item=>SameActorBinding(item.Binding,binding));return true;
    }
    private void ClearManualAnimationLoops()
    {
        foreach(var pair in manualAnimationLoops.Where(p=>!IsGroupPlaybackBinding(p.Value.Binding)).ToArray())manualAnimationLoops.Remove(pair.Key);
        pendingCloneAnimations.Clear();
    }
    private void StopManualAnimationLoop(ActorBinding binding)
    {
        foreach(var item in pendingCloneAnimations.Where(p=>SameActorBinding(p.Value.Binding,binding)).ToArray())pendingCloneAnimations.Remove(item.Key);
        string prefix=ManualAnimationIdentity(binding)+":";
        foreach(string key in manualAnimationLoops.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).ToArray())manualAnimationLoops.Remove(key);
    }
    private void StopManualAnimationChannel(ActorBinding binding,ActorAnimationKeyframe frame)
    {
        string prefix=ManualAnimationIdentity(binding)+":";
        foreach(var item in manualAnimationLoops.Where(p=>p.Key.StartsWith(prefix,StringComparison.Ordinal)
            &&p.Value.Frame.Slot==frame.Slot&&p.Value.Frame.Blend==frame.Blend).ToArray())manualAnimationLoops.Remove(item.Key);
    }
    private void SeedManualLoop(ManualAnimationLoop loop)
    {
        if(!actorAnimationDriver.TryReadTimelineSample(loop.Binding,loop.Frame.ActionTimelineId,loop.Frame.Slot,out var sample)
            &&!actorAnimationDriver.TryReadPlaybackSample(loop.Binding,loop.Frame.Slot,out sample))return;
        loop.Seen=sample.TimelineId==loop.Frame.ActionTimelineId;loop.HadScheduler=loop.Seen&&sample.HasScheduler;
    }
    private void UpdateManualAnimationLoops(float delta)
    {
        if(manualAnimationLoops.Count==0)return;
        foreach(var pair in manualAnimationLoops.ToArray())
        {
            var loop=pair.Value;
            if (IsActorLoopPaused(loop.Binding)) continue;
            if(IsPlaybackPaused&&!loop.RunWhilePaused&&!RunsWhilePaused(loop.Binding))continue;
            if (loop.Actor?.BoneKeyPreviewTime.HasValue == true) continue;
            if(!AnimationLaneEnabled(loop.Binding,loop.Frame))continue;
            if(appearanceDriver?.IsRedrawing(loop.Binding)==true){loop.Seen=loop.HadScheduler=false;loop.Elapsed=0;continue;}
            if(!actorAnimationDriver.TryReadTimelineSample(loop.Binding,loop.Frame.ActionTimelineId,loop.Frame.Slot,out var sample)
                &&!actorAnimationDriver.TryReadPlaybackSample(loop.Binding,loop.Frame.Slot,out sample)){manualAnimationLoops.Remove(pair.Key);continue;}
            if(sample.Speed<=0)continue;
            loop.Elapsed+=Math.Max(0,delta);
            bool expected=sample.TimelineId==loop.Frame.ActionTimelineId;
            // A scheduler can wait on a BOSS condition without finishing. A
            // stationary clock alone must never restart its animation/VFX.
            bool ended=loop.Seen&&((loop.HadScheduler&&!sample.HasScheduler)||(!expected&&sample.TimelineId is 0 or 3));
            if(!expected&&sample.TimelineId is not (0 or 3))
            {
                if(loop.Seen||loop.Elapsed>3)manualAnimationLoops.Remove(pair.Key);
                continue; // A newer native action owns the slot. Yield to it.
            }
            if(expected){loop.Seen=true;loop.HadScheduler|=sample.HasScheduler;}
            if(!ended||loop.Elapsed<.25f)continue;
            if(!ObserveMirrorAnimation(loop.Binding, loop.Frame, actorAnimationDriver.TryApply(loop.Binding,loop.Frame))){manualAnimationLoops.Remove(pair.Key);continue;}
            loop.Elapsed=0;loop.Seen=loop.HadScheduler=false;SeedManualLoop(loop);
        }
    }
}
