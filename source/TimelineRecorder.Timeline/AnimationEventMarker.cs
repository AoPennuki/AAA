namespace TimelineRecorder.Timeline;

public sealed class AnimationEventMarker
{
	public float Time { get; set; }

	public string Type { get; set; } = string.Empty;

	public string Payload { get; set; } = string.Empty;
}
