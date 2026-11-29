using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
using TimelineRecorder.Game;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private sealed record CloneAnimation(ActorBinding Binding,ActorAnimationKeyframe[] Frames,ActorWeaponVisibility? Weapons=null) { public int Ticks; }
    private readonly Dictionary<string,CloneAnimation> pendingCloneAnimations=new();
    private void UpdateCloneAnimations()
    {
        if(pendingCloneAnimations.Count==0)return;
        foreach(var pair in pendingCloneAnimations.ToArray())
        {
            var job=pair.Value;
            if(!ActorWorkspaceEntries.Any(a=>a.Id==pair.Key)||actorSpawnDriver?.Owns(job.Binding)!=true||++job.Ticks>300)
            {pendingCloneAnimations.Remove(pair.Key);continue;}
            if(!actorSpawnDriver.IsReady(job.Binding)||appearanceDriver?.IsRedrawing(job.Binding)==true)continue;
            if(job.Weapons is {} weapons&&appearanceDriver?.TryApplyCopiedWeaponVisibility(job.Binding,weapons)!=true)continue;
            foreach(var frame in job.Frames)
                if(AnimationLaneEnabled(job.Binding,frame)&&actorAnimationDriver.TryApply(job.Binding,frame))
                    manualAnimationLoops[ManualAnimationIdentity(job.Binding)+":"+frame.Slot+":"+frame.Blend]=new(){Binding=CloneBinding(job.Binding),Frame=CloneActorAnimationFrame(frame)};
            pendingCloneAnimations.Remove(pair.Key);
        }
    }
}
