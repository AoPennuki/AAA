using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Common.Math;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class ActorRootDriver : IActorRootDriver
{
	private readonly ITargetManager targetManager;

	private readonly IObjectTable objectTable;

	private readonly IPluginLog log;

	private readonly Dictionary<string, (ActorBinding Binding, ActorRootKeyframe Frame)> originalTransforms = new Dictionary<string, (ActorBinding, ActorRootKeyframe)>(StringComparer.Ordinal);

	private ActorBinding? binding;

	public string Status { get; private set; } = "尚未选择角色。";
	public ActorRootReadSource CurrentReadSource { get; private set; }

	public ActorBinding? CurrentBinding => binding;

	public ActorRootDriver(ITargetManager targetManager, IObjectTable objectTable, IPluginLog log)
	{
		this.targetManager = targetManager;
		this.objectTable = objectTable;
		this.log = log;
	}

	public IReadOnlyList<ActorBinding> EnumerateActors()
	{
		return (from binding in objectTable.Where((IGameObject obj) => obj != null).Where(IsSelectableVisibleActor).Select(ToBinding)
			group binding by binding.ObjectIndex into @group
			select @group.First() into binding
			orderby binding.ObjectIndex
			select binding).ToList();
	}

	public bool TryBindCurrentTarget()
	{
		return BindCurrentTarget();
	}
	public unsafe bool TryGetDistance(ActorBinding target,out float distance)
	{
		distance=0;var origin=objectTable.LocalPlayer;var actor=ActorResolver.Resolve(target,objectTable);
		if(origin==null||actor==null||!ActorResolver.SameLifetime(target,actor))return false;
		var position=actor.Position;
		if(actor.Address!=0){var draw=((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address)->DrawObject;if(draw!=null)position=draw->Position;}
		distance=System.Numerics.Vector3.Distance(origin.Position,position);return float.IsFinite(distance);
	}
	private bool BindCurrentTarget()
	{
		IGameObject gameObject = targetManager.Target ?? GetFallbackActor();
		if (gameObject == null)
		{
			Status = "没有当前目标，也无法找到本地玩家。";
			return false;
		}
		binding = ToBinding(gameObject);
		Status = "已绑定角色：" + binding.Name;
		return true;
	}

	public bool TryBindActor(ActorBinding binding)
	{
		CurrentReadSource = ActorRootReadSource.Unknown;
		if (binding.Source != ActorBindingSource.NativeGameObject)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "无法绑定角色：" + binding.Name;
			return false;
		}
		this.binding = ToBinding(gameObject);
		Status = "已绑定角色：" + this.binding.Name;
		return true;
	}

	public bool TryRead(out ActorRootKeyframe frame) => ReadRoot(forRecording: false, out frame, out _);

	public bool TryReadForRecording(out ActorRootKeyframe frame, out ActorRootRecordingReference? reference) =>
		ReadRoot(forRecording: true, out frame, out reference);

	private bool ReadRoot(bool forRecording, out ActorRootKeyframe frame, out ActorRootRecordingReference? reference)
	{
		frame = new ActorRootKeyframe();
		reference = null;
		CurrentReadSource = ActorRootReadSource.Unknown;
		IGameObject gameObject = ResolveActor();
		if (gameObject == null)
		{
			Status = "已绑定角色当前不可用。";
			return false;
		}
		if (!TrySample(gameObject, out frame, out var source))
		{
			Status = "当前角色没有有效的根位移采样。";
			return false;
		}
		CurrentReadSource = source;
		if (forRecording)
		{
			var referencePosition = source == ActorRootReadSource.NativeDrawObject ? gameObject.Position : frame.Position;
			float referenceYaw = source == ActorRootReadSource.NativeDrawObject ? gameObject.Rotation : frame.Rotation;
			if (ActorRootKeyframe.IsFinitePosition(referencePosition) && float.IsFinite(referenceYaw))
				reference = new(referencePosition, referenceYaw);
		}
		Status = source == ActorRootReadSource.NativeDrawObject ? $"读取显示层位置：{gameObject.Name}" :
			$"读取游戏对象位置作为只读回退：{gameObject.Name}";
		return true;
	}

	public bool TryReadActor(ActorBinding binding, out ActorRootKeyframe frame)
	{
		frame = new();
		return binding.Source == ActorBindingSource.NativeGameObject && ResolveActor(binding) is { } actor &&
			TrySample(actor, out frame, out _);
	}

	private bool TrySample(IGameObject gameObject, out ActorRootKeyframe frame, out ActorRootReadSource source)
	{
		source = ActorRootReadSource.NativeDrawObject;
		if (TryReadDisplayTransform(gameObject, out frame)) return true;
		source = ActorRootReadSource.Unknown;
		var position = gameObject.Position;
		float yaw = gameObject.Rotation;
		if (!ActorRootKeyframe.IsFinitePosition(position) || !float.IsFinite(yaw)) return false;
		frame.Position = position;
		frame.Rotation = yaw;
		source = ActorRootReadSource.NativeGameObject;
		return true;
	}

	public bool TryApply(ActorBinding binding, ActorRootKeyframe frame)
	{
		if (binding.Source != ActorBindingSource.NativeGameObject)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "播放目标角色当前不可用。";
			return false;
		}
		ActorBinding actorBinding = ToBinding(gameObject);
		string key = BindingKey(actorBinding);
		if (!originalTransforms.ContainsKey(key) && TryReadDisplayTransform(gameObject, out ActorRootKeyframe frame2))
		{
			originalTransforms[key] = (CloneBinding(actorBinding), CloneActorFrame(frame2));
		}
		if (!TryApplyRaw(gameObject, frame))
		{
			Status = "目标角色没有可写入的 DrawObject，已停止写入。";
			return false;
		}
		Status = $"正在播放角色显示层位置：{gameObject.Name}";
		return true;
	}

	public bool TryReset(ActorBinding binding)
	{
		if (binding.Source != ActorBindingSource.NativeGameObject)
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			return false;
		}
		string key = BindingKey(ToBinding(gameObject));
		if (!originalTransforms.TryGetValue(key, out (ActorBinding, ActorRootKeyframe) value))
		{
			return false;
		}
		if (!TryApplyRaw(gameObject, value.Item2))
		{
			return false;
		}
		originalTransforms.Remove(key);
		Status = $"已恢复角色显示层位置：{gameObject.Name}";
		return true;
	}

	public void ResetAll()
	{
		foreach (var (key, tuple2) in originalTransforms.ToList())
		{
			IGameObject gameObject = ResolveActor(tuple2.Item1);
			if (gameObject != null)
			{
				TryApplyRaw(gameObject, tuple2.Item2);
			}
			originalTransforms.Remove(key);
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

	public void ForgetSceneState()
	{
		originalTransforms.Clear();
		binding = null;
	}

	private IGameObject? ResolveActor(ActorBinding binding)
	{
		return ActorResolver.Resolve(binding, objectTable, targetManager.Target);
	}

	private static ActorBinding ToBinding(IGameObject actor)
	{
		return new ActorBinding
		{
			Source = ActorBindingSource.NativeGameObject,
			Name = FriendlyName(actor),
			ObjectKind = actor.ObjectKind.ToString(),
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

	private static string FriendlyName(IGameObject actor)
	{
		string textValue = actor.Name.TextValue;
		if (!string.IsNullOrWhiteSpace(textValue))
		{
			return textValue;
		}
		string value = actor.ObjectKind.ToString();
		if (!string.IsNullOrWhiteSpace(value))
		{
			return $"{value} {actor.ObjectIndex:000}";
		}
		return $"未命名单位 {actor.ObjectIndex:000}";
	}

	private IGameObject? GetFallbackActor()
	{
		if (objectTable.Length > 0 && objectTable[0] != null)
		{
			return objectTable[0];
		}
		foreach (IGameObject item in objectTable)
		{
			if (item != null)
			{
				return item;
			}
		}
		return null;
	}

	private unsafe bool TryReadDisplayTransform(IGameObject actor, out ActorRootKeyframe frame)
	{
		frame = new ActorRootKeyframe();
		GameObject* address = (GameObject*)actor.Address;
		DrawObject* drawObject = address->DrawObject;
		if (drawObject == null)
		{
			return false;
		}
		var position = ToSystem(drawObject->Position);
		System.Numerics.Quaternion full = drawObject->Rotation;
		if (!ActorRootKeyframe.IsFinitePosition(position) || !ActorRootKeyframe.IsValidRotation(full)) return false;
		full = System.Numerics.Quaternion.Normalize(full);
		frame.Position = position;
		frame.Rotation = YawFromQuaternion(full);
		frame.ModelRotation = full;
		return true;
	}

	private unsafe static bool HasRenderableDrawObject(IGameObject actor)
	{
		try
		{
			GameObject* address = (GameObject*)actor.Address;
			return address != null && address->DrawObject != null;
		}
		catch
		{
			return false;
		}
	}

	private static bool IsSelectableVisibleActor(IGameObject actor)
	{
		if (!actor.IsValid() || !HasRenderableDrawObject(actor))
		{
			return false;
		}
		Dalamud.Game.ClientState.Objects.Enums.ObjectKind objectKind = actor.ObjectKind;
		if ((int)(objectKind - 1) <= 2 || (int)(objectKind - 8) <= 1)
		{
			return true;
		}
		return false;
	}

	private unsafe bool TryApplyRaw(IGameObject actor, ActorRootKeyframe frame)
	{
		try
		{
			GameObject* address = (GameObject*)actor.Address;
			return TryApplyDrawTransform(address->DrawObject, frame);
		}
		catch (Exception exception)
		{
			log.Warning(exception, "应用角色 DrawObject transform 失败。");
			return false;
		}
	}

	internal static unsafe bool TryApplyDrawTransform(DrawObject* drawObject, ActorRootKeyframe frame)
	{
		if (drawObject == null) return false;
		drawObject->Position = ToClient(frame.Position);
		if (frame.ModelRotation is System.Numerics.Quaternion q && ActorRootKeyframe.IsValidRotation(q))
		{
			q = System.Numerics.Quaternion.Normalize(q);
			drawObject->Rotation = new FFXIVClientStructs.FFXIV.Common.Math.Quaternion(q.X, q.Y, q.Z, q.W);
		}
		else drawObject->Rotation = QuaternionFromYaw(frame.Rotation);
		drawObject->NotifyTransformChanged();
		return true;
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

	private static System.Numerics.Vector3 ToSystem(FFXIVClientStructs.FFXIV.Common.Math.Vector3 value)
	{
		return new System.Numerics.Vector3(value.X, value.Y, value.Z);
	}

	private static FFXIVClientStructs.FFXIV.Common.Math.Vector3 ToClient(System.Numerics.Vector3 value)
	{
		return new FFXIVClientStructs.FFXIV.Common.Math.Vector3(value.X, value.Y, value.Z);
	}

	private static FFXIVClientStructs.FFXIV.Common.Math.Quaternion QuaternionFromYaw(float yaw)
	{
		System.Numerics.Quaternion quaternion = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, yaw);
		return new FFXIVClientStructs.FFXIV.Common.Math.Quaternion(quaternion.X, quaternion.Y, quaternion.Z, quaternion.W);
	}

	private static float YawFromQuaternion(FFXIVClientStructs.FFXIV.Common.Math.Quaternion value)
	{
		float x = value.X;
		float y = value.Y;
		float z = value.Z;
		float w = value.W;
		return MathF.Atan2(2f * (w * y + x * z), 1f - 2f * (y * y + x * x));
	}
}
