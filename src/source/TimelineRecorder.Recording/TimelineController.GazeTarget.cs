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
    private ulong GazeTargetId(ActorBinding binding)=>actorGazeDriver.TryGetTargetId(binding,out var id)?id:0;
    private bool GazeTargetMatches(ActorBinding binding,ulong id)=>id!=0&&(id==GazeTargetId(binding)||id==binding.GameObjectId);
    private int GazeTargetSlot(ulong id)
    {
        if(id==0)return 0;
        var matches=ActorWorkspaceEntries.Select((actor,index)=>(actor,index)).Where(x=>GazeTargetId(x.actor.Binding)==id).ToArray();
        if(matches.Length==1)return matches[0].index+1;
        return 0;
    }
    public bool FollowActorGazeTarget(int slot)
    {
        var actor=SelectedActorWorkspaceEntry;
        if(actor==null||slot<1||slot>ActorWorkspaceEntries.Count||ActorWorkspaceEntries[slot-1].Id==actor.Id)return false;
        var target=ActorWorkspaceEntries[slot-1];
        if (target.UsesLocalPresentation)
            return LocalMirrorSelection.Read(target) is { } selection && FollowLocalMirrorTarget(selection);
        var applied = FollowGazeBinding(target.Binding);
        if (applied) localMirrorTargets.Remove(actor.Id);
        return applied;
    }

    private bool FollowGazeBinding(ActorBinding binding)
    {
        var id = GazeTargetId(binding);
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
            if (actor.Id == targetId && actor.Visible && actor.GroupVisible &&
                OwnsMirrorVirtualActor(actor) && !OwnsNativeRoomEntity(actor.Binding))
                return FollowActorGazeTarget(i + 1);
        }
        return false;
    }

    internal nint MouseOverModel => actorBindingTargets?.MouseOverTarget?.Address ?? 0;

    internal readonly record struct LocalMirrorSelection(Guid RoleId, string ActorId, long Generation)
    {
        internal static LocalMirrorSelection? Read(TimelineActorEntity actor)
        {
            if (!actor.UsesLocalPresentation || !actor.Visible || !actor.GroupVisible ||
                actor.Binding.LocalEntityGeneration == 0 && actor.MirrorAssignment == null) return null;
            var role = actor.MirrorAssignment?.RoleId ?? Guid.ParseExact(actor.Id, "N");
            return role == Guid.Empty ? null : new(role, actor.Id, actor.Binding.LocalEntityGeneration);
        }
    }

    internal int ResolveLocalMirrorSelection(LocalMirrorSelection selection)
    {
        for (int i = 0; i < ActorWorkspaceEntries.Count; i++)
        {
            var actor = ActorWorkspaceEntries[i];
            if (actor.Id == selection.ActorId && LocalMirrorSelection.Read(actor) == selection &&
                TryReadModelBounds(actor, out _, out _, out _, out _)) return i;
        }
        return -1;
    }

    internal bool FollowLocalMirrorTarget(LocalMirrorSelection selection)
    {
        var viewer = SelectedActorWorkspaceEntry;
        int index = ResolveLocalMirrorSelection(selection);
        if (viewer == null || viewer.Id == selection.ActorId || index < 0 ||
            !FollowGazeBinding(ActorWorkspaceEntries[index].Binding)) return false;
        if (viewer.UsesLocalPresentation) localMirrorTargets[viewer.Id] = selection;
        return true;
    }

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
            !ActorResolver.SameLifetime(binding, model) ||
            actor.UsesLocalPresentation && binding.NativeAddress != model.Address) return false;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)model.Address;
        var native = &character->GameObject;
        if (native->DrawObject == null || !native->DrawObject->IsVisible || !(character->Alpha > .001f)) return false;
        if (actor.UsesLocalPresentation)
        {
            bool ready = binding.LocalEntityGeneration != 0 ? LocalRoomEntities?.IsReady(binding) == true
                : IsPresentationOnlyActor(actor) && actorSpawnDriver?.IsReady(binding) == true;
            if (native->DrawObject->LoadState != 3 || !ready) return false;
        }
        foot = actor.UsesLocalPresentation ? (Vector3)native->DrawObject->Object.Position : model.Position;
        height = native->Height;
        radius = model.HitboxRadius;
        address = model.Address;
        return float.IsFinite(height) && height > 0 && float.IsFinite(radius) &&
            float.IsFinite(foot.X) && float.IsFinite(foot.Y) && float.IsFinite(foot.Z);
    }
}
