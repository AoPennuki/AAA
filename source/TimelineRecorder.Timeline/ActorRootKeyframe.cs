using System;
using System.Numerics;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class ActorRootKeyframe : ITimedKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; }

	public Vector3 Position { get; set; }

	// Side and height of the incoming smooth interval, in world units.
	public Vector2 IncomingBend { get; set; }

	// Retained when an adjacent interval is edited without changing this segment.
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public RootCurveTangents? IncomingTangents { get; set; }

	public float Rotation { get; set; }

	// Null retains compatibility with the original yaw-only 1.0.2.12 files.
	public Quaternion? ModelRotation { get; set; }

	internal static bool IsFinitePosition(Vector3 position) =>
		float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

	internal static bool IsValidRotation(Quaternion rotation)
	{
		float lengthSquared = rotation.LengthSquared();
		return float.IsFinite(lengthSquared) && lengthSquared > 1e-6f;
	}
}

public readonly record struct RootCurveTangents(Vector3 Entry, Vector3 Exit);
