using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public int GetLiveGazeTargetSlot(ActorGazePose pose)
    {
        ulong id=pose.HeadNativeMode==1?pose.HeadNativeTargetId:pose.EyesNativeMode==1?pose.EyesNativeTargetId:pose.TorsoNativeMode==1?pose.TorsoNativeTargetId:0;
        return GazeTargetSlot(id);
    }
    private ulong GazeTargetId(ActorBinding binding)=>actorGazeDriver.TryGetTargetId(binding,out var id)?id:binding.GameObjectId;
    private bool GazeTargetMatches(ActorBinding binding,ulong id)=>id!=0&&(id==GazeTargetId(binding)||id==binding.GameObjectId);
    private int GazeTargetSlot(ulong id)
    {
        if(id==0)return 0;
        var matches=ActorWorkspaceEntries.Select((actor,index)=>(actor,index)).Where(x=>GazeTargetId(x.actor.Binding)==id).ToArray();
        if(matches.Length==1)return matches[0].index+1;
        if(matches.Length>1)return 0;
        matches=ActorWorkspaceEntries.Select((actor,index)=>(actor,index)).Where(x=>x.actor.Binding.GameObjectId==id).ToArray();
        return matches.Length==1?matches[0].index+1:0;
    }
    public bool FollowActorGazeTarget(int slot)
    {
        var actor=SelectedActorWorkspaceEntry;
        if(actor==null||slot<1||slot>ActorWorkspaceEntries.Count||ActorWorkspaceEntries[slot-1].Id==actor.Id)return false;
        var target=ActorWorkspaceEntries[slot-1];
        var pose=TryReadLiveGaze(out var live)?live:new ActorGazePose();
        pose.Channels=7;pose.TorsoEnabled=pose.HeadEnabled=pose.EyesEnabled=true;
        pose.TorsoFollowCamera=pose.HeadFollowCamera=pose.EyesFollowCamera=false;
        pose.TorsoNativeMode=pose.HeadNativeMode=pose.EyesNativeMode=1;
        pose.TorsoNativeTargetId=pose.HeadNativeTargetId=pose.EyesNativeTargetId=GazeTargetId(target.Binding);
        return TryApplyLiveGaze(pose);
    }
}
