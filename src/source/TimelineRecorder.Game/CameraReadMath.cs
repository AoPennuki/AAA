using System;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal static class CameraReadMath
{
	public const float DefaultFov = 0.78f;

	public const float DefaultDistance = 8f;

	public static void FillOrientationFromLookAt(CameraKeyframe frame, float? zoomDistance = null)
	{
		Vector3 vector = frame.LookAt - frame.Position;
		float num = vector.Length();
		if (float.IsFinite(num) && num > 1E-06f)
		{
			Vector3 vector2 = vector / num;
			if (vector2.X * vector2.X + vector2.Z * vector2.Z > 1e-10f)
                frame.HorizontalRotation = MathF.Atan2(-vector2.X, -vector2.Z);
			frame.VerticalRotation = MathF.Asin(Math.Clamp(vector2.Y, -1f, 1f));
		}
		CameraKeyframe cameraKeyframe = frame;
		float distance;
		if (zoomDistance.HasValue && zoomDistance.GetValueOrDefault() > 0.001f)
		{
			distance = zoomDistance.Value;
		}
		else
		{
			distance = ((float.IsFinite(num) && num > 0.001f) ? num : DefaultDistance);
		}
		cameraKeyframe.Distance = distance;
		if (frame.Fov <= 0.01f)
		{
			frame.Fov = 0.78f;
		}
	}

	public static Vector3 DirectionFromYawPitch(float yaw, float pitch)
	{
		return new Vector3((0f - MathF.Sin(yaw)) * MathF.Cos(pitch), MathF.Sin(pitch), (0f - MathF.Cos(yaw)) * MathF.Cos(pitch));
	}

	internal static bool TryReadCameraAxes(CameraKeyframe frame, out Vector3 right, out Vector3 up, out Vector3 back)
	{
		up = default;
		if (!TryReadUprightAxes(frame, out right, out back) || !float.IsFinite(frame.Roll)) return false;
		if (frame.Roll != 0f)
			right = Vector3.Transform(right, Quaternion.CreateFromAxisAngle(-back, frame.Roll));
		up = Vector3.Cross(back, right);
		return true;
	}

	internal static void UpdateRollFromRight(CameraKeyframe frame, Vector3 renderedRight)
	{
		if (!TryReadUprightAxes(frame, out var right, out var back)) return;
		var up = Vector3.Cross(back, right);
		frame.Roll = MathF.Atan2(-Vector3.Dot(renderedRight, up), Vector3.Dot(renderedRight, right));
	}

	private static bool TryReadUprightAxes(CameraKeyframe frame, out Vector3 right, out Vector3 back)
	{
		right = back = default;
		var delta = frame.LookAt - frame.Position;
		float lengthSquared = delta.LengthSquared();
		if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-8f) return false;
		back = -Vector3.Normalize(delta);
		right = Vector3.Cross(Vector3.UnitY, back);
		if (right.LengthSquared() < 1e-10f)
		{
			float yaw = float.IsFinite(frame.HorizontalRotation) ? frame.HorizontalRotation : 0;
			right = new(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));
		}
		right = Vector3.Normalize(right);
		return true;
	}
}
