namespace TimelineRecorder.Timeline;

public sealed class SmartKeyframeSettings
{
	public float PositionThreshold { get; set; } = 0.005f;

	public float RotationThresholdRadians { get; set; } = 0.0025f;

	public float FovThreshold { get; set; } = 0.0005f;

	public float MinTimeBetweenKeyframes { get; set; } = 0.03f;

	public float MaxTimeBetweenKeyframes { get; set; } = 0.5f;
}
