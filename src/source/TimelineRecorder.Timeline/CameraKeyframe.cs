using System;
using System.Numerics;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class CameraKeyframe : ITimedKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; }

	public CameraKeyframeKind Kind { get; set; }

	public Vector3 Position { get; set; }

	public Vector3 LookAt { get; set; }

	// Incoming segment offset; endpoints remain at their authored positions.
	public float ArcOffsetHorizontal { get; set; }
	public float ArcOffsetVertical { get; set; }

	public float HorizontalRotation { get; set; }

	public float VerticalRotation { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public float Roll { get; set; }

	public float Fov { get; set; }

	public float Distance { get; set; }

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

public readonly record struct CameraOrbitAnchor(Vector3 Position, Vector3 LookAt);

// The original orbit stays in its own parameter space so edits to a key's aim
// do not become changes to the center of the orbit.
public sealed record CameraOrbitSlice(CameraKeyframeKind Kind, CameraOrbitAnchor SourceStart, CameraOrbitAnchor SourceEnd,
	float ArcOffsetHorizontal, float ArcOffsetVertical, float From, float To,
	CameraOrbitAnchor ReferenceStart, CameraOrbitAnchor ReferenceEnd);

// Retains the original endpoint of a shortened orbit or arc. Its binding is
// carried by the visible boundary key so scene rebinding sees the usual key.
public sealed record CameraCurveEnd(float Fraction, CameraKeyframeKind Kind, Vector3 Position, Vector3 LookAt,
	float HorizontalRotation, float VerticalRotation, float Fov, float Distance,
	float ArcOffsetHorizontal, float ArcOffsetVertical, Vector3 FollowRootPosition)
{
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public float Roll { get; init; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public CameraCurveTangents? Tangents { get; init; }

	internal CameraKeyframe SampleEndpoint(CameraKeyframe boundary) => new()
	{
		Kind = Kind, Position = Position, LookAt = LookAt,
		HorizontalRotation = HorizontalRotation, VerticalRotation = VerticalRotation, Roll = Roll, Fov = Fov, Distance = Distance,
		ArcOffsetHorizontal = ArcOffsetHorizontal, ArcOffsetVertical = ArcOffsetVertical,
		FollowActorRoot = boundary.FollowActorRoot, FollowActorBinding = boundary.FollowActorBinding,
		FollowRootPosition = FollowRootPosition,
	};
}

public readonly record struct CameraCurveTangents(Vector3 PositionEntry, Vector3 PositionExit,
	Vector3 LookAtEntry, Vector3 LookAtExit)
{
	// A split arc can carry authored world-space tangents through a follow handoff.
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool PreserveAcrossFollowBoundary { get; init; }
}
