using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public string ActorGroupStatus {get;private set;}="";
    public bool MoveActorsToGroup(IEnumerable<string> ids,string group)
    {
        var target=ActorWorkspaceEntries.FirstOrDefault(a=>a.GroupName==group);
        if(group.Length!=0&&target==null)return false;
        var set=ids.ToHashSet(StringComparer.Ordinal);
        var actors=ActorWorkspaceEntries.Where(a=>set.Contains(a.Id)&&a.GroupName!=group).ToArray();
        if(actors.Length==0)return false;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();PushTimelineUndoSnapshot(includeWorkspace: true, workspaceKind: WorkspaceEditKind.ActorGrouping);
        foreach(var actor in actors)
        {
            StopGroupActorPlayback(actor.Id);actor.GroupName=group;
            actor.GroupVisible=target?.GroupVisible??true;actor.GroupCollapsed=target?.GroupCollapsed??false;
            SetActorVisibility(actor.Id,actor.Visible);
        }
        return true;
    }
    public string? CloneActorGroup(string name)
    {
        if(!CanSpawnVirtualActor)return null;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var sources=ActorWorkspaceEntries.Where(a=>a.GroupName==name).ToArray();
        if(sources.Length==0)return null;
        var selection=SelectedActorWorkspaceEntries.Select(a=>a.Id).ToArray();
        int suffix=1;string copy;
        do{copy=name+" 副本 "+suffix++;}while(ActorWorkspaceEntries.Any(a=>a.GroupName==copy));
        var clones=new Dictionary<string,TimelineActorEntity>(StringComparer.Ordinal);
        foreach(var source in sources)
        {
            SelectActorWorkspaceEntry(source.Id);
            var appearance=CaptureAppearanceForArchive(source);
            var clone=SpawnVirtualActor(copySelected:true);
            if(clone==null){ActorGroupStatus=$"复制组中断：已复制 {clones.Count}/{sources.Length}。{ActorSpawnStatus}";break;}
            clone.DisplayName=source.DisplayName;clone.DisabledTracks=source.DisabledTracks.ToHashSet(System.StringComparer.Ordinal);
            clone.RootTimeline=AuthoredRootClone(source.RootTimeline);clone.RootTimeline.Binding=CloneBinding(clone.Binding);
            clone.AnimationTimeline=AuthoredAnimationClone(source.AnimationTimeline);clone.AnimationTimeline.Binding=CloneBinding(clone.Binding);
            foreach(var key in clone.RootTimeline.Keyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.Keyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.LipKeyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.GazeKeyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.NativeEyeKeyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.ParameterKeyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.RaceKeyframes)key.Id=NewKeyframeId();
            foreach(var key in clone.AnimationTimeline.VfxEvents)key.Id=NewKeyframeId();
            clone.LoopPlayback=source.LoopPlayback;clone.LoopDuration=source.LoopDuration;
            clone.GroupName=copy;clone.GroupVisible=source.GroupVisible;clone.GroupCollapsed=source.GroupCollapsed;
            SetActorVisibility(clone.Id,source.Visible);ApplyArchivedAppearance(clone,appearance);
            clones[source.Id]=clone;
            LoadSelectedWorkspaceEntryToEditors();
        }
        foreach(var clone in clones.Values)foreach(var gaze in clone.AnimationTimeline.GazeKeyframes.Where(g=>g.NativeMode==1))
        {
            var old=ActorWorkspaceEntries.FirstOrDefault(a=>GazeTargetMatches(a.Binding,gaze.NativeTargetId));
            if(old!=null&&clones.TryGetValue(old.Id,out var replacement)){gaze.NativeTargetId=GazeTargetId(replacement.Binding);gaze.TargetActorSlot=ActorWorkspaceEntries.ToList().IndexOf(replacement)+1;}
        }
        if(selection.Length>0){SelectActorWorkspaceEntry(selection[0]);foreach(string id in selection.Skip(1))entityManager.TryAddSelected(id);}
        else ClearActorWorkspaceSelection();
        if(clones.Count==sources.Length)ActorGroupStatus="";
        SyncActorWorkspaceDuration();return clones.Count>0?copy:null;
    }
    public void DeleteActorGroup(string name)
    {
        var members=ActorWorkspaceEntries.Where(a=>a.GroupName==name).ToList();
        if(members.Count==0)return;
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        FinishRecordingsForRemovedActors(members);
        ReleaseActorReferencesBeforeRemoval(members);
        foreach(var actor in members)
        {
            StopGroupActorPlayback(actor.Id);StopManualAnimationLoop(actor.Binding);
            if(actorSpawnDriver?.Owns(actor.Binding)!=true)SetActorVisibility(actor.Id,true);
            DeleteOwnedVirtualActor(actor);
        }
        entityManager.RemoveActors(members);
        RefreshEditorsAfterActorRemoval(members);
    }
}
