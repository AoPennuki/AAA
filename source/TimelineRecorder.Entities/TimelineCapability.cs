using System;

namespace TimelineRecorder.Entities;

public abstract class TimelineCapability(TimelineEntity entity) : IDisposable
{
	public TimelineEntity Entity { get; } = entity;

	public virtual string Name => GetType().Name;

	public virtual void OnSelected()
	{
	}

	public virtual void OnDeselected()
	{
	}

	public virtual void Dispose()
	{
	}
}
