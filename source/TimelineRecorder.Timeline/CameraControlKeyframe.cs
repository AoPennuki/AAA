using System;
using System.Numerics;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class CameraControlKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; }

	public CameraKeyframeKind Kind { get; set; }
	public float ArcOffsetHorizontal { get; set; }
	public float ArcOffsetVertical { get; set; }

	public CameraControlState State { get; set; } = new CameraControlState();

	public bool FollowActorRoot { get; set; }

	public ActorBinding? FollowActorBinding { get; set; }

	public Vector3 FollowRootPosition { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public CameraCurveEnd? TrimmedIncomingCurve { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public CameraCurveTangents? IncomingTangents { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public CameraOrbitSlice? IncomingOrbit { get; set; }
}
