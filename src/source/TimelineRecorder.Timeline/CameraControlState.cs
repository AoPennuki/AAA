using System.Numerics;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class CameraControlState
{
	private const float DefaultFov = 0.78f;

	private const float DefaultDistance = 8f;

	public CameraControlMode Mode { get; set; }

	public Vector3 Position { get; set; }

	public Vector3 LookAt { get; set; }

	public float Yaw { get; set; }

	public float Pitch { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public float Roll { get; set; }

	public float Fov { get; set; } = 0.78f;

	public float Zoom { get; set; } = 8f;

	public float Distance { get; set; } = 8f;

	[JsonIgnore]
	public bool HasCameraValue { get; set; }

	public CameraKeyframe ToKeyframe(float time = 0f)
	{
		return new CameraKeyframe
		{
			Time = time,
			Position = Position,
			LookAt = LookAt,
			HorizontalRotation = Yaw,
			VerticalRotation = Pitch,
			Roll = Roll,
			Fov = Fov,
			Distance = Distance
		};
	}

	public static CameraControlState FromKeyframe(CameraKeyframe frame, CameraControlMode mode)
	{
		return new CameraControlState
		{
			Mode = mode,
			Position = frame.Position,
			LookAt = frame.LookAt,
			Yaw = frame.HorizontalRotation,
			Pitch = frame.VerticalRotation,
			Roll = frame.Roll,
			Fov = frame.Fov,
			Zoom = frame.Distance,
			Distance = frame.Distance,
			HasCameraValue = true
		};
	}

	public void CopyFrom(CameraKeyframe frame)
	{
		Position = frame.Position;
		LookAt = frame.LookAt;
		Yaw = frame.HorizontalRotation;
		Pitch = frame.VerticalRotation;
		Roll = frame.Roll;
		Fov = frame.Fov;
		Distance = frame.Distance;
		Zoom = Distance;
		HasCameraValue = true;
	}
}
