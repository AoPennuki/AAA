using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal sealed class CameraOverrideStateStore
{
	private readonly record struct SavedCameraState(float Distance, float InterpDistance, float FoV, float MinDistance, float MaxDistance, float MinFoV, float MaxFoV, float DirVMin, float DirVMax, float SavedDistance, CameraZoomMode ZoomMode, FFXIVClientStructs.FFXIV.Client.Game.CameraControlMode ControlMode, float TiltOffset, bool IsEventCameraAutoControl, float DirH, float DirV, FFXIVClientStructs.FFXIV.Common.Math.Vector3 Position, FFXIVClientStructs.FFXIV.Common.Math.Vector3 LookAt, FFXIVClientStructs.FFXIV.Common.Math.Quaternion Rotation, FFXIVClientStructs.FFXIV.Common.Math.Vector3 LastPosition, FFXIVClientStructs.FFXIV.Common.Math.Vector3 LastLookAt);

	public const float DetachedCameraAnchorDistance = 0.05f;

	private const float FreeCameraMinVerticalRotation = -1.559f;

	private const float FreeCameraMaxVerticalRotation = 1.559f;

	private readonly Dictionary<nint, SavedCameraState> savedStates = new Dictionary<nint, SavedCameraState>();

	public unsafe void Save(FFXIVClientStructs.FFXIV.Client.Game.Camera* camera)
	{
		if (camera != null && !savedStates.ContainsKey((nint)camera))
		{
			savedStates[(nint)camera] = new SavedCameraState(camera->Distance, camera->InterpDistance, camera->FoV, camera->MinDistance, camera->MaxDistance, camera->MinFoV, camera->MaxFoV, camera->DirVMin, camera->DirVMax, camera->SavedDistance, camera->ZoomMode, camera->ControlMode, camera->TiltOffset, camera->IsEventCameraAutoControl, camera->DirH, camera->DirV, camera->SceneCamera.Position, camera->SceneCamera.LookAtVector, camera->SceneCamera.Rotation, camera->LastPosition, camera->LastLookAtVector);
		}
	}

	public unsafe void ApplyDetachedCameraState(FFXIVClientStructs.FFXIV.Client.Game.Camera* camera, CameraKeyframe frame)
	{
		if (camera != null)
		{
			Save(camera);
			float num = Math.Max(0.01f, frame.Fov);
			camera->ControlMode = FFXIVClientStructs.FFXIV.Client.Game.CameraControlMode.ThirdPersonLegacy;
			camera->ZoomMode = CameraZoomMode.ThirdPerson;
			camera->MinDistance = 0.05f;
			camera->MaxDistance = 0.05f;
			camera->Distance = 0.05f;
			camera->InterpDistance = 0.05f;
			camera->SavedDistance = 0.05f;
			camera->MinFoV = num;
			camera->MaxFoV = num;
			camera->FoV = num;
			camera->DirVMin = -1.559f;
			camera->DirVMax = 1.559f;
			camera->IsEventCameraAutoControl = false;
			SuppressNativeCameraInput(camera);
		}
	}

	public unsafe void SuppressNativeCameraInput(FFXIVClientStructs.FFXIV.Client.Game.Camera* camera)
	{
		if (camera != null)
		{
			camera->InputDeltaH = 0f;
			camera->InputDeltaV = 0f;
			camera->InputDeltaHAdjusted = 0f;
			camera->InputDeltaVAdjusted = 0f;
			camera->ShouldResetAngles = false;
		}
	}

	public unsafe void RestoreAll(Action<Exception>? onRestoreFailure = null)
	{
		if (savedStates.Count == 0)
		{
			return;
		}
		foreach (var (num2, savedCameraState2) in savedStates)
		{
			if (num2 != IntPtr.Zero)
			{
				try
				{
					FFXIVClientStructs.FFXIV.Client.Game.Camera* ptr = (FFXIVClientStructs.FFXIV.Client.Game.Camera*)num2;
					ptr->Distance = savedCameraState2.Distance;
					ptr->InterpDistance = savedCameraState2.InterpDistance;
					ptr->FoV = savedCameraState2.FoV;
					ptr->MinDistance = savedCameraState2.MinDistance;
					ptr->MaxDistance = savedCameraState2.MaxDistance;
					ptr->MinFoV = savedCameraState2.MinFoV;
					ptr->MaxFoV = savedCameraState2.MaxFoV;
					ptr->DirVMin = savedCameraState2.DirVMin;
					ptr->DirVMax = savedCameraState2.DirVMax;
					ptr->SavedDistance = savedCameraState2.SavedDistance;
					ptr->ZoomMode = savedCameraState2.ZoomMode;
					ptr->ControlMode = savedCameraState2.ControlMode;
					ptr->TiltOffset = savedCameraState2.TiltOffset;
					ptr->IsEventCameraAutoControl = savedCameraState2.IsEventCameraAutoControl;
					ptr->DirH = savedCameraState2.DirH;
					ptr->DirV = savedCameraState2.DirV;
					ptr->SceneCamera.Position = savedCameraState2.Position;
					ptr->SceneCamera.LookAtVector = savedCameraState2.LookAt;
					ptr->SceneCamera.Rotation = savedCameraState2.Rotation;
					ptr->LastPosition = savedCameraState2.LastPosition;
					ptr->LastLookAtVector = savedCameraState2.LastLookAt;
					SuppressNativeCameraInput(ptr);
				}
				catch (Exception obj)
				{
					onRestoreFailure?.Invoke(obj);
				}
			}
		}
		savedStates.Clear();
	}
}
