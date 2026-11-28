using System;

namespace TimelineRecorder.Timeline;

public sealed class ActorLipKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public string Preset { get; set; } = string.Empty;

	public ushort ActionTimelineId { get; set; }

	public float Speed { get; set; } = 1f;
}
