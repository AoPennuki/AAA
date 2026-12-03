using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities.Capabilities;

public sealed class RootTimelineCapability(TimelineActorEntity entity) : TimelineCapability(entity)
{
	public TimelineActorEntity Actor => entity;

	public override string Name => "Root Timeline";

	public ActorTimeline Timeline
	{
		get
		{
			return Actor.RootTimeline;
		}
		set
		{
			Actor.RootTimeline = value;
		}
	}

	public int KeyframeCount => Timeline.Keyframes.Count;

	public float Duration => Timeline.Duration;
}
