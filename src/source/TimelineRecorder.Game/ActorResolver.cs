using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.Types;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal static class ActorResolver
{
	public static IGameObject? Resolve(ActorBinding binding, IEnumerable<IGameObject> objects, IGameObject? target = null)
	{
		IGameObject? first = null;
		IGameObject? indexed = null;
		int matches = 0;
		foreach (IGameObject actor in objects)
		{
			if (!Matches(binding, actor)) continue;
			first ??= actor;
			matches++;
			if (actor.ObjectIndex == binding.ObjectIndex) indexed = actor;
		}
		// Avoid silently selecting the wrong GPose clone when identities repeat.
		if (matches > 1) return indexed;
		return first ?? (Matches(binding, target) ? target : null);
	}

	public static bool Matches(ActorBinding binding, IGameObject? actor)
	{
		if (actor == null || actor.Address == IntPtr.Zero)
		{
			return false;
		}
        if((binding.ObjectIndex!=0||!string.IsNullOrEmpty(binding.ObjectKind))&&binding.ObjectIndex!=actor.ObjectIndex)return false;
		if (IsLiveId(binding.GameObjectId))
		{
			return actor.GameObjectId == binding.GameObjectId;
		}
		if (IsLiveId(binding.EntityId))
		{
			return actor.EntityId == binding.EntityId;
		}
		if (actor.ObjectIndex != binding.ObjectIndex || string.IsNullOrEmpty(binding.ObjectKind) || actor.ObjectKind.ToString() != binding.ObjectKind || actor.BaseId != binding.DataId)
		{
			return false;
		}
		string textValue = actor.Name.TextValue;
		if (string.IsNullOrEmpty(textValue) || !(textValue == binding.Name))
		{
			if (string.IsNullOrEmpty(textValue))
			{
				return binding.DataId != 0;
			}
			return false;
		}
		return true;
	}

	public static ActorBinding Snapshot(IGameObject actor)
	{
		return new ActorBinding
		{
			GameObjectId = actor.GameObjectId,
			EntityId = actor.EntityId,
			ObjectIndex = actor.ObjectIndex,
			DataId = actor.BaseId,
			ObjectKind = actor.ObjectKind.ToString(),
			Name = actor.Name.TextValue,
			NativeAddress = actor.Address
		};
	}

	public static bool SameLifetime(ActorBinding snapshot, IGameObject actor)
	{
		if (actor.GameObjectId == snapshot.GameObjectId && actor.EntityId == snapshot.EntityId && actor.ObjectIndex == snapshot.ObjectIndex && actor.BaseId == snapshot.DataId)
		{
			if (!IsLiveId(snapshot.GameObjectId))
			{
				if (actor.ObjectKind.ToString() == snapshot.ObjectKind)
				{
					return actor.Name.TextValue == snapshot.Name;
				}
				return false;
			}
			return true;
		}
		return false;
	}

	internal static bool IsLiveId(ulong id)
	{
		if (id != 0L)
		{
			return id != 3758096384u;
		}
		return false;
	}
}
