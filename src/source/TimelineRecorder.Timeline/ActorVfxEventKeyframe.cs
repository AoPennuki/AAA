namespace TimelineRecorder.Timeline;

public sealed class ActorVfxEventKeyframe
{
	public string Id { get; set; } = string.Empty;

	public float Time { get; set; }

	public uint DisplayId { get; set; }

	public string ResourcePath { get; set; } = string.Empty;

	public ActorVfxTargetMode TargetMode { get; set; }
}
