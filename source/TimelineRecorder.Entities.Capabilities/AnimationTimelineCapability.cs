using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities.Capabilities;

public sealed class AnimationTimelineCapability(TimelineActorEntity entity) : TimelineCapability(entity)
{
	public TimelineActorEntity Actor => entity;

	public override string Name => "Animation Timeline";

	public ActorAnimationTimeline Timeline
	{
		get
		{
			return Actor.AnimationTimeline;
		}
		set
		{
			Actor.AnimationTimeline = value;
		}
	}

	public int KeyframeCount => Timeline.Keyframes.Count;

	public float Duration => Timeline.Duration;
}
