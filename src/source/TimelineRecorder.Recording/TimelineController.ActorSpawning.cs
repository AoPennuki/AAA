using TimelineRecorder.Game;
using TimelineRecorder.Entities;
using System.Linq;
using System.Collections.Generic;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
	private readonly IActorSpawnDriver? actorSpawnDriver;
    private readonly HashSet<TimelineActorEntity> transientRoomActors = new();
    private readonly HashSet<TimelineActorEntity> retainedRoomActors = new();
    internal void MarkTransientRoomActor(TimelineActorEntity actor)
    {
        retainedRoomActors.Remove(actor);
        transientRoomActors.Add(actor);
    }
    internal void MarkRetainedRoomActor(TimelineActorEntity actor)
    {
        transientRoomActors.Remove(actor);
        retainedRoomActors.Add(actor);
    }
    internal bool IsRetainedRoomActor(TimelineActorEntity actor) => retainedRoomActors.Contains(actor);
    internal bool IsTransientRoomActor(TimelineActorEntity actor) => transientRoomActors.Contains(actor);

	public bool CanSpawnVirtualActor=>actorSpawnDriver?.CanSpawn==true;
	public string ActorSpawnStatus=>actorSpawnDriver?.Status??"角色生成后端未连接。";
	public bool ActorSpawnWasRequested {get;private set;}
	public TimelineActorEntity? SpawnVirtualActor(bool copySelected=false) => SpawnVirtualActor(copySelected, null);

	public TimelineActorEntity? SpawnMirrorVirtualActor(System.Func<TimelineActorEntity, bool> attach, string? nativeName = null,
        bool presentationOnly = false)
	{
		System.ArgumentNullException.ThrowIfNull(attach);
		if (SpawnVirtualActor(copySelected: false, replace: null, select: false, nativeName: nativeName) is not { } actor) return null;
		bool attached = false;
		try
		{
            if (presentationOnly)
            {
                if (actorSpawnDriver?.TryRestrictToPresentation(actor.Binding) != true) return null;
                actor.LocalMirrorSelectionOnly = true;
            }
			attached = attach(actor);
			return attached ? actor : null;
		}
		finally
		{
			if (!attached)
			{
				DeleteOwnedVirtualActor(actor);
				entityManager.RemoveActor(actor, selectFallback: false);
				RebindWorkspaceGazeRoles();
				SyncActorWorkspaceDuration(normalizeTracks: false);
			}
		}
	}

    internal bool IsPresentationOnlyActor(TimelineActorEntity actor) => actorSpawnDriver?.IsPresentationOnly(actor.Binding) == true;

	private TimelineActorEntity? SpawnVirtualActor(bool copySelected, TimelineActorEntity? replace, bool select = true, string? nativeName = null)
	{
		ActorSpawnWasRequested=true;
		if(actorSpawnDriver==null || !actorSpawnDriver.CanSpawn)return null;
		var sourceActor = copySelected ? SelectedActorWorkspaceEntry : null;
		var source = sourceActor?.Binding;
		if(copySelected && source==null)return null;
		IReadOnlyList<ActorAnimationKeyframe> sourceFrames=System.Array.Empty<ActorAnimationKeyframe>();
        ActorWeaponVisibility? sourceWeapons=null;
		if(source!=null){actorAnimationDriver.TryReadAll(source,out sourceFrames);if(appearanceDriver?.TryReadWeaponVisibility(source,out var flags)==true)sourceWeapons=flags;}
		bool cloned = nativeName == null ? actorSpawnDriver.TryClone(source,out var created) :
			actorSpawnDriver.TryCloneNamed(source,nativeName,out created);
		if(!cloned)return null;
		var actor = replace ?? (select ? AddActorWorkspaceEntry(created) :
			entityManager.CreateActor(created.Name, created, select: false));
		if (replace != null)
		{
			pendingAppearanceRestores.Remove(actor.Id);
			actorModeLinks.Remove(actor.Id);
			ApplyActorSceneBinding(actor, created, retargetImportHistory: true);
		}
		actor.IndependentOffHand = sourceActor?.IndependentOffHand == true;
		if(string.IsNullOrWhiteSpace(actor.DisplayName)||actor.DisplayName.StartsWith("Brio",System.StringComparison.OrdinalIgnoreCase)||actor.DisplayName.StartsWith("Clone",System.StringComparison.OrdinalIgnoreCase))
		{
			int number=1;while(ActorWorkspaceEntries.Any(a=>a.Id!=actor.Id&&a.DisplayName==$"虚拟单位 {number}"))number++;
			actor.DisplayName=$"虚拟单位 {number}";
		}
		if(source!=null&&sourceFrames!=null)pendingCloneAnimations[actor.Id]=new(actor.Binding,sourceFrames.Where(f=>f.ActionTimelineId!=0).Select(CloneActorAnimationFrame).ToArray(),sourceWeapons);
		if (!select)
		{
			RebindWorkspaceGazeRoles();
			SyncActorWorkspaceDuration(normalizeTracks: false);
		}
		return actor;
	}
	public bool RenameActorWorkspaceEntry(string id,string name)
	{
		var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==id);name=name.Trim();
		if(actor==null||name.Length==0||name.Length>128||name.Any(char.IsControl))return false;
		// Rename the authored role, preserving native identity used by all drivers.
		actor.DisplayName=name;
		return true;
	}
	private void DeleteOwnedVirtualActor(TimelineActorEntity actor)
	{
		if (activeMirrorOutputs.TryGetValue(actor, out var mirror)) mirror.Release();
		mirrorTargetReservations.Remove(actor);
		mirrorSourceReservations.Remove(actor);
		ClearReceivedMirrorPose(actor);
		transientRoomActors.Remove(actor);
		retainedRoomActors.Remove(actor);
		StopGroupActorPlayback(actor.Id);
        pendingAppearanceRestores.Remove(actor.Id);
		if (actor.Binding.LocalEntityGeneration != 0)
		{
			if (OwnsNativeRoomEntity(actor.Binding))
			{
				actorAnimationDriver.TryReset(actor.Binding);
				actorGazeDriver.Reset(actor.Binding);
				parameterDriver?.Reset(actor.Binding);
				appearanceDriver?.Reset(actor.Binding);
			}
			LocalRoomEntities?.Delete(actor.Binding);
			LocalRoomEntities?.Lost(actor.Binding);
			return;
		}
		if(racePlayback.ContainsKey(RaceIdentity(actor.Binding)))
		{
			actorAnimationDriver.TryReset(actor.Binding);actorGazeDriver.Reset(actor.Binding);
			ResetRacePlayback(actor.Binding);
		}
		if(actorSpawnDriver?.Owns(actor.Binding)!=true)return;
		actorAnimationDriver.TryReset(actor.Binding);actorGazeDriver.Reset(actor.Binding);
		parameterDriver?.Reset(actor.Binding);actorDriver.TryReset(actor.Binding);
		appearanceDriver?.Reset(actor.Binding);pendingAppearanceRestores.Remove(actor.Id);
		actorSpawnDriver.TryDelete(actor.Binding);
	}
}
