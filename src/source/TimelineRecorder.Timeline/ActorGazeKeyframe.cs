using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed class ActorGazeKeyframe
{
	public string Id { get; set; } = string.Empty;

	public float Time { get; set; }

	public ActorGazeChannel Channel { get; set; }

	public bool Enabled { get; set; } = true;

	public Vector3 Target { get; set; }

	// Null preserves legacy semantics (enabled means world target).
	public uint? NativeMode { get; set; }
	public ulong NativeTargetId { get; set; }
	public int TargetActorSlot { get; set; }
	public bool FollowCamera { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; }
}
