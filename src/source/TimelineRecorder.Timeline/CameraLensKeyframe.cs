using System;

namespace TimelineRecorder.Timeline;

public sealed class CameraLensKeyframe : ITimedKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; }

	public float Fov { get; set; } = 0.78f;

	public float Distance { get; set; } = 8f;
}
