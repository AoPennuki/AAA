using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public sealed record ActorPickerChoice(ActorBinding Binding,float? Distance);
    private long pickerUpdated=-1000;
    private IReadOnlyList<ActorPickerChoice> pickerChoices=Array.Empty<ActorPickerChoice>();
    public IReadOnlyList<ActorPickerChoice> GetActorPickerChoices()
    {
        long now=Environment.TickCount64;
        if(now-pickerUpdated>=250)
        {
            pickerUpdated=now;
            pickerChoices=AvailableActors.Select(b=>new ActorPickerChoice(b,actorDriver.TryGetDistance(b,out var d)?d:null))
                .OrderBy(x=>x.Distance??float.PositiveInfinity).ThenBy(x=>x.Binding.ObjectIndex).ToArray();
        }
        return pickerChoices;
    }
    private readonly Dictionary<string,bool> pendingVisibility=new();
    public bool SetActorVisibility(string id,bool visible)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==id);
        if(actor==null||appearanceDriver==null)return false;
        actor.Visible=visible;
        bool effective=visible&&actor.GroupVisible;
        if(appearanceDriver.TrySetVisible(actor.Binding,effective))pendingVisibility.Remove(id);else pendingVisibility[id]=effective;
        return true;
    }
    private void UpdatePendingVisibility()
    {
        foreach(var pair in pendingVisibility.ToArray())
        {
            var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==pair.Key);
            if(actor==null||appearanceDriver?.TrySetVisible(actor.Binding,pair.Value)==true)pendingVisibility.Remove(pair.Key);
        }
    }
    public string GroupSelectedActors()
    {
        if(SelectedActorWorkspaceEntries.Count==0)return "";
        int n=1;while(ActorWorkspaceEntries.Any(a=>a.GroupName=="群演 "+n))n++;
        string name="群演 "+n;
        PushTimelineUndoSnapshot(includeWorkspace: true, workspaceKind: WorkspaceEditKind.ActorGrouping);
        foreach(var actor in SelectedActorWorkspaceEntries){actor.GroupName=name;actor.GroupVisible=true;SetActorVisibility(actor.Id,actor.Visible);}
        return name;
    }
    public bool RenameActorGroup(string oldName,string name)
    {
        name=name.Trim();if(name.Length==0||name.Length>128||name.Any(char.IsControl))return false;
        if(name!=oldName&&ActorWorkspaceEntries.Any(a=>a.GroupName==name))return false;
        PushTimelineUndoSnapshot(includeWorkspace: true, workspaceKind: WorkspaceEditKind.ActorGrouping);
        foreach(var actor in ActorWorkspaceEntries.Where(a=>a.GroupName==oldName))actor.GroupName=name;
        return true;
    }
    public void SetActorGroupVisibility(string name,bool visible)
    {
        foreach(var actor in ActorWorkspaceEntries.Where(a=>a.GroupName==name)){actor.GroupVisible=visible;SetActorVisibility(actor.Id,actor.Visible);}
    }
    public void UngroupActor(string id)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==id);if(actor==null)return;
        StopGroupActorPlayback(actor.Id);actor.GroupName="";actor.GroupVisible=true;actor.GroupCollapsed=false;SetActorVisibility(actor.Id,actor.Visible);
    }
    public void UngroupActors(string name){PushTimelineUndoSnapshot(includeWorkspace: true, workspaceKind: WorkspaceEditKind.ActorGrouping);foreach(var actor in ActorWorkspaceEntries.Where(a=>a.GroupName==name).ToArray())UngroupActor(actor.Id);}
}
