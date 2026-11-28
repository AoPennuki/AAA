using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities.Capabilities;

public sealed class BindingCapability(TimelineActorEntity entity) : TimelineCapability(entity)
{
	public TimelineActorEntity Actor => entity;

	public override string Name => "Binding";

	public ActorBinding Binding
	{
		get
		{
			return Actor.Binding;
		}
		set
		{
			Actor.Binding = Clone(value);
			Actor.RootTimeline.Binding = Clone(value);
			Actor.AnimationTimeline.Binding = Clone(value);
		}
	}

	public bool HasBinding
	{
		get
		{
			if (Binding.GameObjectId == 0L && Binding.EntityId == 0 && Binding.ObjectIndex == 0)
			{
				return !string.IsNullOrWhiteSpace(Binding.Name);
			}
			return true;
		}
	}

	private static ActorBinding Clone(ActorBinding binding)
	{
		return new ActorBinding
		{
			Source = binding.Source,
			Name = binding.Name,
			ObjectKind = binding.ObjectKind,
			GameObjectId = binding.GameObjectId,
			EntityId = binding.EntityId,
			DataId = binding.DataId,
			ObjectIndex = binding.ObjectIndex
		};
	}
}
