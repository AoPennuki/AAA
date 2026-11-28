using System;

namespace TimelineRecorder.Timeline;

public sealed class ActorAnimationTrack
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public ActorBinding Binding { get; set; } = new ActorBinding();

	public ActorAnimationTimeline Timeline { get; set; } = new ActorAnimationTimeline();
}
