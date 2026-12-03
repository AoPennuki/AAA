using TimelineRecorder.Game;

namespace TimelineRecorder.Entities.Capabilities;

public sealed class ResetCapability(TimelineActorEntity entity) : TimelineCapability(entity)
{
	public TimelineActorEntity Actor => entity;

	public override string Name => "Reset";

	public bool IsEnabled { get; set; } = true;

	public bool NeedsReset { get; set; }

	public bool CanReset
	{
		get
		{
			if (IsEnabled)
			{
				if (Actor.Binding.GameObjectId == 0L && Actor.Binding.EntityId == 0 && Actor.Binding.ObjectIndex == 0)
				{
					return !string.IsNullOrWhiteSpace(Actor.Binding.Name);
				}
				return true;
			}
			return false;
		}
	}

	public void MarkDirty()
	{
		NeedsReset = true;
	}

	public void MarkClean()
	{
		NeedsReset = false;
	}

	public bool Reset(IActorRootDriver rootDriver, IActorAnimationDriver animationDriver)
	{
		if (!CanReset)
		{
			return false;
		}
		bool num = rootDriver.TryReset(Actor.Binding) | animationDriver.TryReset(Actor.Binding);
		if (num)
		{
			MarkClean();
		}
		return num;
	}
}
