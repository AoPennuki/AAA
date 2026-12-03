using System.Linq;
using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public int GetLiveGazeTargetSlot(ActorGazePose pose)
    {
        ulong id = pose.HeadEnabled && pose.HeadNativeMode == 1 ? pose.HeadNativeTargetId :
            pose.EyesEnabled && pose.EyesNativeMode == 1 ? pose.EyesNativeTargetId :
            pose.TorsoEnabled && pose.TorsoNativeMode == 1 ? pose.TorsoNativeTargetId : 0;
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
        var id = GazeTargetId(target.Binding);
        if (!ActorResolver.IsLiveId(id)) return false;
        var pose=TryReadLiveGaze(out var live)?live:new ActorGazePose();
        pose.Channels=7;pose.TorsoEnabled=pose.HeadEnabled=pose.EyesEnabled=true;
        pose.TorsoFollowCamera=pose.HeadFollowCamera=pose.EyesFollowCamera=false;
        pose.TorsoNativeMode=pose.HeadNativeMode=pose.EyesNativeMode=1;
        pose.TorsoNativeTargetId=pose.HeadNativeTargetId=pose.EyesNativeTargetId=id;
        return TryApplyLiveGaze(pose);
    }

    internal bool FollowGeneratedModel(string viewerId, string targetId)
    {
        if (SelectedActorWorkspaceEntry?.Id != viewerId) return false;
        for (var i = 0; i < ActorWorkspaceEntries.Count; i++)
        {
            var actor = ActorWorkspaceEntries[i];
            if (actor.Id == targetId && actor.Visible && actor.GroupVisible && OwnsMirrorVirtualActor(actor))
                return FollowActorGazeTarget(i + 1);
        }
        return false;
    }

    internal nint MouseOverModel => actorBindingTargets?.MouseOverTarget?.Address ?? 0;

    private void ReadDisplayedGazeCoordinates(ActorGazePose pose)
    {
        if (pose.TorsoEnabled && pose.TorsoNativeMode == 1 && actorGazeDriver.TryGetTargetWorldPosition(pose.TorsoNativeTargetId, out var torso))
            pose.TorsoTarget = torso;
        if (pose.HeadEnabled && pose.HeadNativeMode == 1 && actorGazeDriver.TryGetTargetWorldPosition(pose.HeadNativeTargetId, out var head))
            pose.HeadTarget = head;
        if (pose.EyesEnabled && pose.EyesNativeMode == 1 && actorGazeDriver.TryGetTargetWorldPosition(pose.EyesNativeTargetId, out var eyes))
            pose.EyesTarget = eyes;
    }

    internal unsafe bool TryReadModelBounds(TimelineActorEntity actor, out nint address, out Vector3 foot, out float height, out float radius)
    {
        address = 0; foot = default; height = radius = 0;
        var binding = actor.Binding;
        if (!actor.Visible || !actor.GroupVisible || actorBindingObjects == null ||
            binding.ObjectIndex >= actorBindingObjects.Length ||
            actorBindingObjects[binding.ObjectIndex] is not ICharacter model || model.Address == 0 ||
            !ActorResolver.SameLifetime(binding, model)) return false;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)model.Address;
        var native = &character->GameObject;
        if (native->DrawObject == null || !native->DrawObject->IsVisible || !(character->Alpha > .001f)) return false;
        foot = model.Position;
        height = native->Height;
        radius = model.HitboxRadius;
        address = model.Address;
        return float.IsFinite(height) && height > 0 && float.IsFinite(radius) &&
            float.IsFinite(foot.X) && float.IsFinite(foot.Y) && float.IsFinite(foot.Z);
    }
}
