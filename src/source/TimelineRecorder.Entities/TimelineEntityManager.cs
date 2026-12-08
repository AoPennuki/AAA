using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities;

public sealed class TimelineEntityManager
{
	private readonly List<TimelineEntity> selectedEntities = new List<TimelineEntity>();

	public TimelineRootEntity Root { get; }

	public TimelineCameraEntity Camera { get; }

	public IReadOnlyList<TimelineEntity> SelectedEntities => selectedEntities;

	public TimelineEntity? SelectedEntity => selectedEntities.FirstOrDefault();

	public IReadOnlyList<TimelineActorEntity> ActorEntities => Root.Children.OfType<TimelineActorEntity>().ToList();

	public TimelineActorEntity? SelectedActor => SelectedEntity as TimelineActorEntity;

	public IReadOnlyList<TimelineActorEntity> SelectedActors => selectedEntities.OfType<TimelineActorEntity>().ToList();

	public TimelineEntityManager()
	{
		Root = new TimelineRootEntity();
		Camera = new TimelineCameraEntity();
		Root.AddChild(Camera);
	}

	public TimelineActorEntity CreateActor(string displayName, ActorBinding? binding = null, bool select = true)
	{
		TimelineActorEntity timelineActorEntity = new TimelineActorEntity(displayName);
		if (binding != null)
		{
			timelineActorEntity.Binding = CloneBinding(binding);
			timelineActorEntity.RootTimeline.Binding = CloneBinding(binding);
			timelineActorEntity.AnimationTimeline.Binding = CloneBinding(binding);
		}
		Root.AddChild(timelineActorEntity);
		if (select) SetSelected(timelineActorEntity);
		return timelineActorEntity;
	}

	public void RemoveActor(TimelineActorEntity actor, bool selectFallback = true)
	{
		if (selectedEntities.Contains(actor))
		{
			actor.Deselect();
			selectedEntities.Remove(actor);
		}
		Root.RemoveChild(actor);
		actor.Dispose();
		if (selectFallback && SelectedActor == null)
		{
			TimelineActorEntity timelineActorEntity = ActorEntities.FirstOrDefault();
			if (timelineActorEntity != null)
			{
				SetSelected(timelineActorEntity);
			}
		}
	}

	public void RemoveActors(IEnumerable<TimelineActorEntity> actors)
	{
		foreach (TimelineActorEntity item in actors.ToList())
		{
			RemoveActor(item);
		}
	}

	public void ClearActors()
	{
		foreach (TimelineActorEntity item in ActorEntities.ToList())
		{
			RemoveActor(item);
		}
		ClearSelected();
	}

	public void SetSelected(TimelineEntity entity)
	{
		TimelineEntity[] array = selectedEntities.ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Deselect();
		}
		selectedEntities.Clear();
		selectedEntities.Add(entity);
		entity.Select();
	}

	public void AddSelected(TimelineEntity entity)
	{
		if (!selectedEntities.Contains(entity))
		{
			selectedEntities.Add(entity);
			entity.Select();
		}
	}

	public void RemoveSelected(TimelineEntity entity)
	{
		if (selectedEntities.Remove(entity))
		{
			entity.Deselect();
		}
	}

	public void ToggleSelected(TimelineEntity entity)
	{
		if (selectedEntities.Contains(entity))
		{
			RemoveSelected(entity);
		}
		else
		{
			AddSelected(entity);
		}
	}

	public void ClearSelected()
	{
		TimelineEntity[] array = selectedEntities.ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Deselect();
		}
		selectedEntities.Clear();
	}

	public bool TrySelect(string id)
	{
		TimelineEntity timelineEntity = FindById(id);
		if (timelineEntity == null)
		{
			return false;
		}
		SetSelected(timelineEntity);
		return true;
	}

	public bool TryAddSelected(string id)
	{
		TimelineEntity timelineEntity = FindById(id);
		if (timelineEntity == null)
		{
			return false;
		}
		AddSelected(timelineEntity);
		return true;
	}

	public bool TryToggleSelected(string id)
	{
		TimelineEntity timelineEntity = FindById(id);
		if (timelineEntity == null)
		{
			return false;
		}
		ToggleSelected(timelineEntity);
		return true;
	}

	public bool IsSelected(string id)
	{
		return selectedEntities.Any((TimelineEntity entity) => entity.Id == id);
	}

	public TimelineEntity? FindById(string id)
	{
		return Walk(Root).FirstOrDefault((TimelineEntity entity) => entity.Id == id);
	}

	private IEnumerable<TimelineEntity> Walk(TimelineEntity entity)
	{
		yield return entity;
		foreach (TimelineEntity child in entity.Children)
		{
			foreach (TimelineEntity item in Walk(child))
			{
				yield return item;
			}
		}
	}

	private static ActorBinding CloneBinding(ActorBinding binding)
	{
		return new ActorBinding
		{
			Source = binding.Source,
			Name = binding.Name,
			ObjectKind = binding.ObjectKind,
			GameObjectId = binding.GameObjectId,
			EntityId = binding.EntityId,
			DataId = binding.DataId,
			ObjectIndex = binding.ObjectIndex,
			NativeAddress = binding.LocalEntityGeneration != 0 ? binding.NativeAddress : 0,
			LocalEntityGeneration = binding.LocalEntityGeneration
		};
	}
}
