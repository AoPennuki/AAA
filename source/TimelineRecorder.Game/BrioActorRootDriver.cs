using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class BrioActorRootDriver : IActorRootDriver
{
	private readonly IPluginLog log;

	private readonly ICallGateSubscriber<IGameObject[]?> getAllActors;

	private readonly ICallGateSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)> getModelTransform;

	private readonly ICallGateSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool> setModelTransform;

	private readonly ICallGateSubscriber<IGameObject, bool> resetModelTransform;

	private readonly Dictionary<string, (ActorBinding Binding, ActorRootKeyframe Frame)> originalTransforms = new Dictionary<string, (ActorBinding, ActorRootKeyframe)>(StringComparer.Ordinal);

	private ActorBinding? binding;

	public string Status { get; private set; } = "Brio Actor 未连接。";
	public ActorRootReadSource CurrentReadSource { get; private set; }

	public ActorBinding? CurrentBinding => binding;

	public BrioActorRootDriver(IDalamudPluginInterface pluginInterface, IPluginLog log)
	{
		this.log = log;
		getAllActors = pluginInterface.GetIpcSubscriber<IGameObject[]>("Brio.Actor.GetAll");
		getModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)>("Brio.Actor.GetModelTransform");
		setModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool>("Brio.Actor.SetModelTransform");
		resetModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, bool>("Brio.Actor.ResetModelTransform");
	}

	public IReadOnlyList<ActorBinding> EnumerateActors()
	{
		try
		{
			List<ActorBinding> list = (from @group in GetBrioActors().Select(ToBinding).GroupBy(BindingKey)
				select @group.First() into binding
				orderby binding.ObjectIndex
				select binding).ThenBy((ActorBinding binding) => binding.Name, StringComparer.Ordinal).ToList();
			Status = ((list.Count == 0) ? "Brio Actor 列表为空。请确认 Brio 已加载、当前在可返回 Actor 的场景中。" : $"Brio Actor 可用：{list.Count} 个。");
			return list;
		}
		catch (Exception exception)
		{
			Status = "无法读取 Brio Actor 列表。";
			log.Debug(exception, "Enumerating Brio actors failed.");
			return Array.Empty<ActorBinding>();
		}
	}

	public bool TryBindCurrentTarget()
	{
		Status = "Brio Actor 需要从实体列表选择，不使用当前目标绑定。";
		return false;
	}

	public bool TryBindActor(ActorBinding binding)
	{
		CurrentReadSource = ActorRootReadSource.Unknown;
		if (binding.Source != ActorBindingSource.BrioActor)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "无法绑定 Brio Actor：" + binding.Name;
			return false;
		}
		this.binding = ToBinding(gameObject);
		Status = "已绑定 Brio Actor：" + this.binding.Name;
		return true;
	}

	public bool TryRead(out ActorRootKeyframe frame)
	{
		frame = new ActorRootKeyframe();
		CurrentReadSource = ActorRootReadSource.Unknown;
		IGameObject gameObject = ResolveActor();
		if (gameObject == null)
		{
			Status = "Brio Actor 当前不可用。";
			return false;
		}
		if (!TryReadModelTransform(gameObject, out frame))
		{
			return false;
		}
		CurrentReadSource = ActorRootReadSource.BrioModelTransform;
		Status = "读取 Brio 显示层位置：" + gameObject.Name.TextValue;
		return true;
	}

	public bool TryReadActor(ActorBinding binding, out ActorRootKeyframe frame)
	{
		frame = new();
		return binding.Source == ActorBindingSource.BrioActor && ResolveActor(binding) is { } actor &&
			TryReadModelTransform(actor, out frame);
	}

	public bool TryApply(ActorBinding binding, ActorRootKeyframe frame)
	{
		if (binding.Source != ActorBindingSource.BrioActor)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "Brio 播放目标当前不可用。";
			return false;
		}
		ActorBinding actorBinding = ToBinding(gameObject);
		string key = BindingKey(actorBinding);
		if (!originalTransforms.ContainsKey(key) && TryReadModelTransform(gameObject, out ActorRootKeyframe frame2))
		{
			originalTransforms[key] = (CloneBinding(actorBinding), CloneActorFrame(frame2));
		}
		try
		{
			Quaternion value = frame.ModelRotation is Quaternion full && ActorRootKeyframe.IsValidRotation(full) ? Quaternion.Normalize(full) : Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame.Rotation);
			bool flag = setModelTransform.InvokeFunc(gameObject, frame.Position, value, null, arg5: false);
			Status = (flag ? ("正在播放 Brio 显示层位置：" + gameObject.Name.TextValue) : ("Brio 拒绝写入显示层位置：" + gameObject.Name.TextValue));
			return flag;
		}
		catch (Exception exception)
		{
			Status = "写入 Brio ModelTransform 失败。";
			log.Warning(exception, "Applying Brio actor model transform failed.");
			return false;
		}
	}

	public bool TryReset(ActorBinding binding)
	{
		if (binding.Source != ActorBindingSource.BrioActor)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			return false;
		}
		string key = BindingKey(ToBinding(gameObject));
		if (originalTransforms.TryGetValue(key, out (ActorBinding, ActorRootKeyframe) value))
		{
			try
			{
				Quaternion value2 = value.Item2.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, value.Item2.Rotation);
				if (!setModelTransform.InvokeFunc(gameObject, value.Item2.Position, value2, null, arg5: false))
				{
					return false;
				}
			}
			catch (Exception exception)
			{
				log.Warning(exception, "Restoring Brio actor model transform failed.");
				return false;
			}
			originalTransforms.Remove(key);
			Status = "已恢复 Brio 显示层位置：" + gameObject.Name.TextValue;
			return true;
		}
		try
		{
			bool flag = resetModelTransform.InvokeFunc(gameObject);
			Status = (flag ? ("已重置 Brio 显示层位置：" + gameObject.Name.TextValue) : "Brio 重置失败。");
			return flag;
		}
		catch (Exception exception2)
		{
			log.Warning(exception2, "Resetting Brio actor model transform failed.");
			return false;
		}
	}

	public void ResetAll()
	{
		foreach (var item in originalTransforms.Values.ToList())
		{
			TryReset(item.Binding);
		}
	}

	private IGameObject? ResolveActor()
	{
		if (binding != null)
		{
			return ResolveActor(binding);
		}
		return null;
	}

	private IGameObject? ResolveActor(ActorBinding binding)
	{
		return ActorResolver.Resolve(binding, GetBrioActors());
	}

	public void ForgetSceneState()
	{
		originalTransforms.Clear();
		binding = null;
	}

	private IReadOnlyList<IGameObject> GetBrioActors()
	{
		try
		{
			IGameObject[] array = getAllActors.InvokeFunc();
			if (array == null || array.Length == 0)
			{
				return Array.Empty<IGameObject>();
			}
			return array.Where(IsUsableBrioActor).ToList();
		}
		catch (Exception exception)
		{
			Status = "Brio Actor IPC 未连接或当前不可用。";
			log.Debug(exception, "Reading Brio actor IPC failed.");
			return Array.Empty<IGameObject>();
		}
	}

	private static bool IsUsableBrioActor(IGameObject actor)
	{
		try
		{
			return actor.Address != IntPtr.Zero;
		}
		catch
		{
			return false;
		}
	}

	private bool TryReadModelTransform(IGameObject actor, out ActorRootKeyframe frame)
	{
		frame = new ActorRootKeyframe();
		try
		{
			var (vector, quaternion, _) = getModelTransform.InvokeFunc(actor);
			var position = vector ?? actor.Position;
			if (!ActorRootKeyframe.IsFinitePosition(position) ||
			    (quaternion is { } supplied && !ActorRootKeyframe.IsValidRotation(supplied)))
			{
				Status = "Brio 返回了无效的模型变换。";
				return false;
			}
			Quaternion? full = quaternion is { } orientation ? Quaternion.Normalize(orientation) : null;
			float yaw = full.HasValue ? YawFromQuaternion(full.Value) : actor.Rotation;
			if (!float.IsFinite(yaw))
			{
				Status = "Brio 角色朝向不可用。";
				return false;
			}
			frame.Position = position;
			frame.Rotation = yaw;
			frame.ModelRotation = full;
			return true;
		}
		catch (Exception exception)
		{
			Status = "读取 Brio ModelTransform 失败。";
			log.Debug(exception, "Reading Brio actor model transform failed.");
			return false;
		}
	}

	private static ActorBinding ToBinding(IGameObject actor)
	{
		return new ActorBinding
		{
			Source = ActorBindingSource.BrioActor,
			Name = FriendlyName(actor),
			ObjectKind = $"BrioActor/{actor.ObjectKind}",
			GameObjectId = actor.GameObjectId,
			EntityId = actor.EntityId,
			DataId = actor.BaseId,
			ObjectIndex = actor.ObjectIndex
		};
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
			ObjectIndex = binding.ObjectIndex
		};
	}

	private static ActorRootKeyframe CloneActorFrame(ActorRootKeyframe frame)
	{
		return new ActorRootKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Interpolation = frame.Interpolation,
			Position = frame.Position,
			Rotation = frame.Rotation,
			ModelRotation = frame.ModelRotation
		};
	}

	private static string BindingKey(ActorBinding binding)
	{
		return $"{binding.Source}:{binding.GameObjectId}:{binding.EntityId}:{binding.ObjectIndex}:{binding.DataId}:{binding.Name}";
	}

	private static string FriendlyName(IGameObject actor)
	{
		string textValue = actor.Name.TextValue;
		if (!string.IsNullOrWhiteSpace(textValue))
		{
			return textValue;
		}
		return $"Brio Actor {actor.ObjectIndex:000}";
	}

	private static float YawFromQuaternion(Quaternion value)
	{
		return MathF.Atan2(2f * (value.W * value.Y + value.X * value.Z), 1f - 2f * (value.Y * value.Y + value.X * value.X));
	}
}
