using System;
using System.Linq;
using System.Collections.Generic;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public TimelineState ActorRaceState { get; }=new();
    private sealed class RacePlayback
    {
        public ActorBinding Binding=null!;
        public string Owner="";
        public ActorAnimationTimeline Timeline=null!;
        public float Time;
        public ActorRaceKeyframe? Applied;
    }
    private readonly Dictionary<(ActorBindingSource,ushort,ulong,uint),RacePlayback> racePlayback=new();
    private static (ActorBindingSource,ushort,ulong,uint) RaceIdentity(ActorBinding b)=>(b.Source,b.ObjectIndex,b.GameObjectId,b.EntityId);

    public bool AddActorRaceKeyframe()
    {
        if(SelectedActorWorkspaceEntry is not { } actor || appearanceDriver?.TryRead(actor.Binding,out var appearance)!=true)return false;
        var key=ActorRaceKeyframe.FromAppearance(appearance,ActorAnimationTimelineTimeFromDirector(DirectorCurrentTime));
        if(!key.IsValid)return false;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();BeginTimelineEdit();
        var existing=ActorAnimationTimeline.RaceKeyframes.FirstOrDefault(k=>Math.Abs(k.Time-key.Time)<.0005f);
        if(existing!=null){key.Id=existing.Id;ActorAnimationTimeline.RaceKeyframes.Remove(existing);}
        ActorAnimationTimeline.RaceKeyframes.Add(key);SortActorAnimationTimeline();CaptureCurrentAnimationToSelectedWorkspaceEntry();
        ActorRaceState.SelectedKeyframeId=key.Id;ActorRaceState.CurrentTime=key.Time;return true;
    }
    public void SelectActorRaceKeyframe(string actorId,string keyId,bool preview=true)
    {
        SelectActorWorkspaceEntry(actorId);
        var key=ActorAnimationTimeline.RaceKeyframes.FirstOrDefault(k=>k.Id==keyId);
        if(key==null)return;
        ActorRaceState.SelectedKeyframeId=key.Id;ActorRaceState.CurrentTime=key.Time;
        SetDirectorCurrentTime(ToDirectorActorAnimationTime(key.Time),evaluate:preview);
        if(appearanceDriver?.TryRead(SelectedActorWorkspaceEntry!.Binding,out var current)==true)
        {manualAppearance=key.ApplyTo(current);appearanceOwner=actorId;}
    }
    public static ActorRaceKeyframe? SampleActorRace(ActorAnimationTimeline timeline,float time)
    {
        ActorRaceKeyframe? result=null;
        foreach(var key in timeline.RaceKeyframes){if(key.Time>time)break;result=key;}
        return result;
    }
    private void ApplyActorRaceAtTime(ActorAnimationTimeline timeline,ActorBinding binding,float time)
    {
        if(!ActorLaneEnabled(binding,"race"))return;
        if(appearanceDriver==null || (timeline.RaceKeyframes.Count==0&&racePlayback.Count==0))return;
        var identity=RaceIdentity(binding);
        racePlayback.TryGetValue(identity,out var state);
        var sample=SampleActorRace(timeline,time);
        if(state==null)
        {
            if(sample==null)return;
            var actor=ActorWorkspaceEntries.FirstOrDefault(a=>SameActorBinding(a.Binding,binding));
            state=new(){Binding=CloneBinding(binding),Owner=actor?.Id??$"race:{binding.Source}:{binding.ObjectIndex}:{binding.GameObjectId}",Timeline=timeline};
            racePlayback.Add(identity,state);
        }
        state.Time=time;state.Timeline=timeline;
        if(SelectedActorWorkspaceEntry is { } selected&&SameActorBinding(selected.Binding,binding))ActorRaceState.CurrentTime=time;
        if(sample==null)
        {
            if(state.Applied!=null)
            {
                PrepareAppearanceRedraw(binding,state.Owner);appearanceDriver.Reset(binding,temporaryOnly:true);state.Applied=null;
                if(!appearanceDriver.IsRedrawing(binding))pendingAppearanceRestores.Remove(state.Owner);
            }
            return;
        }
        // Rebuild only at a changed discrete parameter value, not on every frame.
        if(state.Applied?.SameParameters(sample)==true)return;
        if(!appearanceDriver.TryRead(binding,out var current))return;
        PrepareAppearanceRedraw(binding,state.Owner);
        if(appearanceDriver.TryApply(binding,sample.ApplyTo(current),AppearanceImportOptions.Customize,temporary:true))state.Applied=sample.Clone();
        if(!appearanceDriver.IsRedrawing(binding))pendingAppearanceRestores.Remove(state.Owner);
    }
    private void ResetRacePlayback(ActorBinding? only=null)
    {
        if(racePlayback.Count==0)return;
        foreach(var pair in racePlayback.ToArray())
        {
            var state=pair.Value;
            if(only==null&&IsGroupPlaybackBinding(state.Binding))continue;
            if(only!=null&&!SameActorBinding(state.Binding,only))continue;
            racePlayback.Remove(pair.Key);
            // Capture after native action reset: a delayed model rebuild must not
            // bring the last playing animation back after Stop/Reset.
            pendingAppearanceRestores.Remove(state.Owner);
            if(state.Applied!=null)
            {
                PrepareAppearanceRedraw(state.Binding,state.Owner);
                appearanceDriver?.Reset(state.Binding,temporaryOnly:true);
                if(appearanceDriver?.IsRedrawing(state.Binding)!=true)pendingAppearanceRestores.Remove(state.Owner);
            }
        }
        appearanceOwner=null;
    }
    private bool ReapplyRaceActionAfterRedraw(ActorBinding binding)
    {
        if(!racePlayback.TryGetValue(RaceIdentity(binding),out var state))return false;
        foreach(var frame in LatestActorAnimationFramesAtOrBefore(state.Timeline,state.Time))TryApplyPlaybackActorAnimation(binding,frame);
        return true;
    }
    private void CancelAppearanceRootRestores(ActorBinding? binding=null)
    {
        foreach(var pair in pendingAppearanceRestores.ToArray())
            if(binding==null||SameActorBinding(pair.Value.Binding,binding))pendingAppearanceRestores[pair.Key]=pair.Value with{Root=null};
    }
}
