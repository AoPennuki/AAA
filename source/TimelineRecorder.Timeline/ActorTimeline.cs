using System.Collections.Generic;
using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed class ActorTimeline
{
	public int Version { get; set; } = 1;

	public Vector3 AuthoredPositionOffset { get; set; }

	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public Vector3? TrajectoryColor { get; set; }

	public float Duration { get; set; }

	public ActorBinding Binding { get; set; } = new ActorBinding();

	public List<ActorRootKeyframe> Keyframes { get; set; } = new List<ActorRootKeyframe>();

	public List<AnimationEventMarker> AnimationEvents { get; set; } = new List<AnimationEventMarker>();
}
