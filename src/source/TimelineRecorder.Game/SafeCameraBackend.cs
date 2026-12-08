using System;
using System.Numerics;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;

namespace TimelineRecorder.Game;

public sealed class SafeCameraBackend : ICameraDriver
{
	private readonly IPluginLog log;

	private string status = "Safe camera backend: read-only, no hooks initialized.";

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

	public SafeCameraBackend(IPluginLog log)
	{
		this.log = log;
	}

	public unsafe bool TryRead(out CameraKeyframe frame)
	{
		TryGetGameCamera(out var active);
		TryGetSceneCamera(out var visible);
		if (!TryReadFrame(active, visible, out frame)) return false;
		status = "Safe camera backend: read a single scene camera.";
		return true;
	}

	internal static unsafe bool TryReadFrame(GameCamera* active, SceneCamera* visible, out CameraKeyframe frame)
	{
		frame = new CameraKeyframe();
		SceneCamera* activeScene = active == null ? null : &active->SceneCamera;
		SceneCamera* scene = visible == null ? activeScene : visible;
		if (scene == null) return false;

		var position = ToSystem(scene->Position);
		var lookAt = ToSystem(scene->LookAtVector);
		bool matched = active != null && scene == activeScene;
		if (matched)
		{
			frame.HorizontalRotation = float.IsFinite(active->DirH) ? active->DirH : 0f;
			frame.VerticalRotation = float.IsFinite(active->DirV) ? active->DirV : 0f;
		}
		float? distance = matched && float.IsFinite(active->Distance) && active->Distance > .001f ? active->Distance : null;
		Matrix4x4 view = scene->RenderCamera == null ? scene->ViewMatrix : scene->RenderCamera->ViewMatrix;
		bool optical = TryReadOpticalPose(view, out var opticalPosition, out var forward, out var right);
		if (optical)
		{
			float aimDistance = Vector3.Distance(position, lookAt);
			if (!float.IsFinite(aimDistance) || aimDistance <= .001f)
				aimDistance = distance ?? CameraReadMath.DefaultDistance;
			position = opticalPosition;
			lookAt = position + forward * aimDistance;
		}
		if (!IsFinite(position) || !IsFinite(lookAt)) return false;
		frame.Position = position;
		frame.LookAt = lookAt;
		frame.Fov = ReadFov(scene, matched ? active->FoV : float.NaN);
		CameraReadMath.FillOrientationFromLookAt(frame, distance);
		if (optical) CameraReadMath.UpdateRollFromRight(frame, right);
		return true;
	}

	private static bool TryReadOpticalPose(Matrix4x4 view, out Vector3 position, out Vector3 forward, out Vector3 right)
	{
		position = forward = right = default;
		if (!float.IsFinite(view.M44) || MathF.Abs(view.M44 - 1f) > .001f ||
			!(MathF.Abs(view.M14) + MathF.Abs(view.M24) + MathF.Abs(view.M34) <= .001f)) return false;

		right = new Vector3(view.M11, view.M21, view.M31);
		var up = new Vector3(view.M12, view.M22, view.M32);
		var back = new Vector3(view.M13, view.M23, view.M33);
		// Only use an initialized rigid view. A projection, loading frame or
		// zeroed renderer must not replace the SDK scene's pose.
		if (!IsUnit(right) || !IsUnit(up) || !IsUnit(back) ||
			Vector3.DistanceSquared(Vector3.Cross(right, up), back) > .001f) return false;

		position = -view.M41 * right - view.M42 * up - view.M43 * back;
		forward = -Vector3.Normalize(back);
		return IsFinite(position);
	}

	private static bool IsUnit(Vector3 axis) =>
		IsFinite(axis) && MathF.Abs(axis.LengthSquared() - 1f) < .01f;

	private static unsafe float ReadFov(SceneCamera* scene, float nativeFov)
	{
		if (scene->RenderCamera != null)
		{
			float renderFov = scene->RenderCamera->FoV;
			if (float.IsFinite(renderFov) && renderFov is > .01f and <= 3.13f) return renderFov;
		}
		return float.IsFinite(nativeFov) && nativeFov is > .01f and <= 3.13f
			? nativeFov : CameraReadMath.DefaultFov;
	}

	private static bool IsFinite(System.Numerics.Vector3 value) =>
		float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

	public bool TryApply(CameraKeyframe frame)
	{
		return false;
	}

	public bool TryPreview(CameraKeyframe frame)
	{
		return TryApply(frame);
	}

	public void SetFreeCameraEnabled(bool enabled)
	{
		if (enabled)
		{
			status = "Free Cam requires experimental camera hooks. Safe mode keeps hooks disabled.";
		}
	}

	public void UpdateFreeCamera(float deltaSeconds)
	{
	}

	public void StopPlayback()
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
				status = "Safe camera backend: game camera manager is null.";
				return false;
			}
			camera = ptr->GetActiveCamera();
			if (camera == null)
			{
				status = "Safe camera backend: active game camera is null.";
				return false;
			}
			return true;
		}
		catch (Exception ex)
		{
			status = "Safe camera backend read failed: " + ex.GetType().Name;
			log.Debug(ex, "Safe camera backend failed to read game camera.");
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
			log.Debug(exception, "Safe camera backend failed to read scene camera.");
			return false;
		}
	}

	private static System.Numerics.Vector3 ToSystem(FFXIVClientStructs.FFXIV.Common.Math.Vector3 value)
	{
		return new System.Numerics.Vector3(value.X, value.Y, value.Z);
	}
}
