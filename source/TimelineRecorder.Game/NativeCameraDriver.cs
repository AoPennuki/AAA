using System;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Common.Math;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

[Obsolete("Deprecated legacy direct camera writer. Use the active timeline camera driver.")]
public sealed class NativeCameraDriver : ICameraDriver
{
	private readonly IPluginLog log;

	private string status = "尚未检查相机状态。";

	public unsafe bool IsAvailable
	{
		get
		{
			FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera* camera2;
			if (!TryGetGameCamera(out var _))
			{
				return TryGetSceneCamera(out camera2);
			}
			return true;
		}
	}

	public string Status => status;

	public bool IsFreeCameraEnabled => false;

	public NativeCameraDriver(IPluginLog log)
	{
		this.log = log;
	}

	public unsafe bool TryRead(out CameraKeyframe frame)
	{
		frame = new CameraKeyframe();
		bool flag = TryGetGameCamera(out var camera);
		bool flag2 = TryGetSceneCamera(out var camera2);
		if (!flag && !flag2)
		{
			return false;
		}
		if (flag2)
		{
			frame.Position = ToSystem(camera2->Position);
			frame.LookAt = ToSystem(camera2->LookAtVector);
		}
		else
		{
			frame.Position = ToSystem(camera->SceneCamera.Position);
			frame.LookAt = ToSystem(camera->SceneCamera.LookAtVector);
		}
		if (flag)
		{
			frame.HorizontalRotation = camera->DirH;
			frame.VerticalRotation = camera->DirV;
			frame.Fov = camera->FoV;
			frame.Distance = camera->Distance;
		}
		return true;
	}

	public unsafe bool TryApply(CameraKeyframe frame)
	{
		bool flag = TryGetGameCamera(out var camera);
		bool flag2 = TryGetSceneCamera(out var camera2);
		if (!flag && !flag2)
		{
			return false;
		}
		FFXIVClientStructs.FFXIV.Common.Math.Vector3 vector = ToClient(frame.Position);
		FFXIVClientStructs.FFXIV.Common.Math.Vector3 vector2 = ToClient(frame.LookAt);
		FFXIVClientStructs.FFXIV.Common.Math.Quaternion rotation = QuaternionFromYawPitch(frame.HorizontalRotation, frame.VerticalRotation);
		if (flag)
		{
			camera->SceneCamera.Position = vector;
			camera->SceneCamera.LookAtVector = vector2;
			camera->SceneCamera.Rotation = rotation;
			camera->LastPosition = vector;
			camera->LastLookAtVector = vector2;
			camera->DirH = frame.HorizontalRotation;
			camera->DirV = frame.VerticalRotation;
			camera->FoV = frame.Fov;
			camera->Distance = frame.Distance;
			camera->InterpDistance = frame.Distance;
		}
		if (flag2)
		{
			camera2->Position = vector;
			camera2->LookAtVector = vector2;
			camera2->Rotation = rotation;
		}
		status = "正在播放相机时间轴：写入活动相机和渲染相机。";
		return true;
	}

	public void StopPlayback()
	{
	}

	public bool TryPreview(CameraKeyframe frame)
	{
		return TryApply(frame);
	}

	public void SetFreeCameraEnabled(bool enabled)
	{
	}

	public void UpdateFreeCamera(float deltaSeconds)
	{
	}

	private unsafe bool TryGetGameCamera(out FFXIVClientStructs.FFXIV.Client.Game.Camera* camera)
	{
		camera = null;
		try
		{
			FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager* ptr = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
			if (ptr == null)
			{
				status = "游戏相机管理器为空。";
				return false;
			}
			camera = ptr->GetActiveCamera();
			if (camera == null)
			{
				status = "当前活动相机指针为空。";
				return false;
			}
			status = "游戏活动相机可用。";
			return true;
		}
		catch (Exception ex)
		{
			status = "游戏相机驱动失败：" + ex.GetType().Name;
			log.Debug(ex, "解析游戏活动相机失败。");
			return false;
		}
	}

	private unsafe bool TryGetSceneCamera(out FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera* camera)
	{
		camera = null;
		try
		{
			FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager* ptr = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
			if (ptr == null)
			{
				return false;
			}
			camera = ptr->CurrentCamera;
			return camera != null;
		}
		catch (Exception exception)
		{
			log.Debug(exception, "解析渲染相机失败。");
			return false;
		}
	}

	private static System.Numerics.Vector3 ToSystem(FFXIVClientStructs.FFXIV.Common.Math.Vector3 value)
	{
		return new System.Numerics.Vector3(value.X, value.Y, value.Z);
	}

	private static FFXIVClientStructs.FFXIV.Common.Math.Vector3 ToClient(System.Numerics.Vector3 value)
	{
		return new FFXIVClientStructs.FFXIV.Common.Math.Vector3(value.X, value.Y, value.Z);
	}

	private static FFXIVClientStructs.FFXIV.Common.Math.Quaternion QuaternionFromYawPitch(float yaw, float pitch)
	{
		System.Numerics.Quaternion quaternion = System.Numerics.Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0f);
		return new FFXIVClientStructs.FFXIV.Common.Math.Quaternion(quaternion.X, quaternion.Y, quaternion.Z, quaternion.W);
	}
}
