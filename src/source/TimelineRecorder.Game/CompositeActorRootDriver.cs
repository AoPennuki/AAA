using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class CompositeActorRootDriver : IActorRootDriver
{
	private readonly IActorRootDriver nativeDriver;

	private readonly IActorRootDriver brioDriver;

	private IActorRootDriver activeDriver;
	internal LocalRoomEntityDriver? LocalRoomEntities { get; set; }

	public string Status => activeDriver.Status;
	public ActorRootReadSource CurrentReadSource => activeDriver.CurrentReadSource;

	public ActorBinding? CurrentBinding => activeDriver.CurrentBinding;

	public CompositeActorRootDriver(IActorRootDriver nativeDriver, IActorRootDriver brioDriver)
	{
		this.nativeDriver = nativeDriver;
		this.brioDriver = brioDriver;
		activeDriver = nativeDriver;
	}

	public IReadOnlyList<ActorBinding> EnumerateActors()
	{
		IReadOnlyList<ActorBinding> brioBindings = brioDriver.EnumerateActors();
		IEnumerable<ActorBinding> collection = from native in nativeDriver.EnumerateActors()
			where !brioBindings.Any((ActorBinding brio) => SameRuntimeObject(native, brio))
			select native;
		List<ActorBinding> list = new List<ActorBinding>();
		list.AddRange(brioBindings);
		list.AddRange(collection);
		return (from @group in list.GroupBy(BindingKey)
			select @group.First() into binding
			orderby (binding.Source != ActorBindingSource.BrioActor) ? 1 : 0, binding.ObjectIndex
			select binding).ThenBy((ActorBinding binding) => binding.Name, StringComparer.Ordinal).ToList();
	}

	public bool TryBindCurrentTarget()
	{
		return BindCurrentTarget();
	}
	public bool TryGetDistance(ActorBinding binding,out float distance)=>nativeDriver.TryGetDistance(binding,out distance);
	private bool BindCurrentTarget()
	{
		activeDriver = nativeDriver;
		if (!nativeDriver.TryBindCurrentTarget())
		{
			return false;
		}
		ActorBinding currentBinding = nativeDriver.CurrentBinding;
		if (currentBinding == null)
		{
			return true;
		}
		ActorBinding actorBinding = ResolveBrioOverride(currentBinding);
		if (actorBinding.Source != ActorBindingSource.BrioActor || !brioDriver.TryBindActor(actorBinding))
		{
			return true;
		}
		activeDriver = brioDriver;
		return true;
	}

	public bool TryBindActor(ActorBinding binding)
	{
		ActorBinding binding2 = ResolveBrioOverride(binding);
		IActorRootDriver actorRootDriver = SelectDriver(binding2);
		if (!actorRootDriver.TryBindActor(binding2))
		{
			return false;
		}
		activeDriver = actorRootDriver;
		return true;
	}

	public bool TryRead(out ActorRootKeyframe frame)
	{
		return activeDriver.TryRead(out frame);
	}

	public bool TryReadForRecording(out ActorRootKeyframe frame, out ActorRootRecordingReference? reference) =>
		activeDriver.TryReadForRecording(out frame, out reference);

	public bool TryReadActor(ActorBinding binding, out ActorRootKeyframe frame)
	{
		var resolved = ResolveBrioOverride(binding);
		return SelectDriver(resolved).TryReadActor(resolved, out frame);
	}

	public bool TryApply(ActorBinding binding, ActorRootKeyframe frame)
	{
		if (binding.LocalEntityGeneration != 0) return LocalRoomEntities?.TryApply(binding, frame) == true;
		ActorBinding binding2 = ResolveBrioOverride(binding);
		return SelectDriver(binding2).TryApply(binding2, frame);
	}

	public bool TryReset(ActorBinding binding)
	{
		if (binding.LocalEntityGeneration != 0) return LocalRoomEntities?.Reset(binding) == true;
		ActorBinding binding2 = ResolveBrioOverride(binding);
		return SelectDriver(binding2).TryReset(binding2);
	}

	public void ResetAll()
	{
		nativeDriver.ResetAll();
		brioDriver.ResetAll();
	}

	public void ForgetSceneState()
	{
		nativeDriver.ForgetSceneState();
		brioDriver.ForgetSceneState();
		activeDriver = nativeDriver;
	}

	private IActorRootDriver SelectDriver(ActorBinding binding)
	{
		if (binding.Source != ActorBindingSource.BrioActor)
		{
			return nativeDriver;
		}
		return brioDriver;
	}

	private ActorBinding ResolveBrioOverride(ActorBinding binding)
	{
		if (binding.Source == ActorBindingSource.BrioActor)
		{
			return binding;
		}
		return brioDriver.EnumerateActors().FirstOrDefault((ActorBinding brio) => SameRuntimeObject(binding, brio)) ?? binding;
	}

	private static string BindingKey(ActorBinding binding)
	{
		return $"{binding.Source}:{binding.GameObjectId}:{binding.EntityId}:{binding.ObjectIndex}:{binding.DataId}:{binding.Name}";
	}

	private static bool SameRuntimeObject(ActorBinding left, ActorBinding right)
	{
        // Slot zero is the real ordinary-scene player, not an unknown slot.
        // GPose copies can retain the same network ID in another table slot.
        if((left.ObjectIndex!=0||!string.IsNullOrEmpty(left.ObjectKind))&&(right.ObjectIndex!=0||!string.IsNullOrEmpty(right.ObjectKind))&&left.ObjectIndex!=right.ObjectIndex)return false;
		if (left.GameObjectId != 0L && right.GameObjectId != 0L)
		{
			return left.GameObjectId == right.GameObjectId;
		}
		if (left.EntityId != 0 && right.EntityId != 0)
		{
			return left.EntityId == right.EntityId;
		}
		if (left.ObjectIndex != 0 && right.ObjectIndex != 0 && left.ObjectIndex == right.ObjectIndex)
		{
			return string.Equals(left.Name, right.Name, StringComparison.Ordinal);
		}
		return false;
	}
}
