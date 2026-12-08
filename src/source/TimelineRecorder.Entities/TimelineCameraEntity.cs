using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities;

public sealed class TimelineCameraEntity : TimelineEntity
{
	public CameraTimeline Timeline { get; set; } = new CameraTimeline();

	public TimelineCameraEntity()
		: base("Camera")
	{
	}
}
