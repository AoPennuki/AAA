using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace TimelineRecorder.Entities;

public abstract class TimelineEntity : IDisposable
{
	private readonly List<TimelineEntity> children = new List<TimelineEntity>();

	private readonly Dictionary<Type, TimelineCapability> capabilities = new Dictionary<Type, TimelineCapability>();

	public string Id { get; } = Guid.NewGuid().ToString("N");

	public string DisplayName { get; set; }

	public TimelineEntity? Parent { get; private set; }

	public IReadOnlyList<TimelineEntity> Children => children;

	public IReadOnlyList<TimelineCapability> Capabilities => capabilities.Values.ToList();

	public bool IsSelected { get; private set; }

	protected TimelineEntity(string displayName)
	{
		DisplayName = displayName;
	}

	public void AddChild(TimelineEntity child)
	{
		if (child.Parent != null)
		{
			child.Parent.RemoveChild(child);
		}
		child.Parent = this;
		children.Add(child);
	}

	public void RemoveChild(TimelineEntity child)
	{
		if (children.Remove(child))
		{
			child.Parent = null;
		}
	}

	public void AddCapability(TimelineCapability capability)
	{
		capabilities[capability.GetType()] = capability;
	}

	public bool TryGetCapability<T>([MaybeNullWhen(false)] out T capability) where T : TimelineCapability
	{
		if (capabilities.TryGetValue(typeof(T), out TimelineCapability value) && value is T val)
		{
			capability = val;
			return true;
		}
		capability = null;
		return false;
	}

	public void Select()
	{
		IsSelected = true;
		foreach (TimelineCapability value in capabilities.Values)
		{
			value.OnSelected();
		}
	}

	public void Deselect()
	{
		IsSelected = false;
		foreach (TimelineCapability value in capabilities.Values)
		{
			value.OnDeselected();
		}
	}

	public virtual void Dispose()
	{
		TimelineEntity[] array = children.ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Dispose();
		}
		foreach (TimelineCapability value in capabilities.Values)
		{
			value.Dispose();
		}
		children.Clear();
		capabilities.Clear();
	}
}
