namespace TimelineRecorder.Timeline;

public sealed class TimelineState
{
	public float CurrentTime { get; set; }

	public float Duration { get; set; }

	public string? SelectedKeyframeId { get; set; }

	public bool PreviewOnSelect { get; set; } = true;
}
