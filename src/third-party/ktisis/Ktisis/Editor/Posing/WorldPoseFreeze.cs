using System.Collections.Generic;

using Dalamud.Game.ClientState.Objects.Types;

using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

using Ktisis.Common.Extensions;
using Ktisis.Scene.Entities.Game;

namespace Ktisis.Editor.Posing;

internal sealed unsafe class WorldPoseFreeze {
	private readonly ActorEntity _actor;
	private readonly nint _address;
	private readonly ulong _objectId;
	private readonly nint _skeleton;
	private readonly nint _partialSkeletons;
	private readonly int _partialCount;
	private readonly float _originalSpeed;
	private readonly HashSet<nint> _partials = [];
	private readonly HashSet<nint> _poses = [];

	private WorldPoseFreeze(ActorEntity actor, Skeleton* skeleton) {
		this._actor = actor;
		this._address = actor.Actor.Address;
		this._objectId = actor.Actor.GameObjectId;
		this._skeleton = (nint)skeleton;
		this._partialSkeletons = (nint)skeleton->PartialSkeletons;
		this._partialCount = skeleton->PartialSkeletonCount;
		this._originalSpeed = actor.Character->Timeline.OverallSpeed;
		for (var index = 0; index < skeleton->PartialSkeletonCount; index++) {
			var partial = &skeleton->PartialSkeletons[index];
			this._partials.Add((nint)partial);
			for (var poseIndex = 0; poseIndex < partial->HavokPoses.Length; poseIndex++) {
				var pose = partial->GetHavokPose(poseIndex);
				if (pose != null) this._poses.Add((nint)pose);
			}
		}
	}

	internal static WorldPoseFreeze? TryCreate(ActorEntity actor) {
		if (!actor.IsValid || actor.Character == null) return null;
		var skeleton = actor.Actor.GetSkeleton();
		if (skeleton == null || skeleton->PartialSkeletons == null) return null;
		var freeze = new WorldPoseFreeze(actor, skeleton);
		if (freeze._poses.Count == 0 || !float.IsFinite(freeze._originalSpeed)) return null;
		actor.Character->Timeline.OverallSpeed = 0f;
		return freeze;
	}

	internal bool Matches(IGameObject actor) => actor.Address == this._address && actor.GameObjectId == this._objectId;
	internal bool ContainsPartial(nint partial) => this._partials.Contains(partial);
	internal bool ContainsPose(nint pose) => this._poses.Contains(pose);
	internal bool IsCurrent {
		get {
			var character = this.GetCharacter();
			if (character == null || !this._actor.IsValid || character->Timeline.OverallSpeed != 0f) return false;
			var skeleton = this._actor.Actor.GetSkeleton();
			return (nint)skeleton == this._skeleton &&
				(nint)skeleton->PartialSkeletons == this._partialSkeletons &&
				skeleton->PartialSkeletonCount == this._partialCount;
		}
	}

	private Character* GetCharacter() => this._actor.Actor.IsValid() && this.Matches(this._actor.Actor) ? this._actor.Character : null;

	internal void Release() {
		var character = this.GetCharacter();
		if (character != null && character->Timeline.OverallSpeed == 0f)
			character->Timeline.OverallSpeed = this._originalSpeed;
	}
}
