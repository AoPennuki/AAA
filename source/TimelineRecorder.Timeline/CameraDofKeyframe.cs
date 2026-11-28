namespace TimelineRecorder.Timeline;

public sealed class CameraDofKeyframe : ITimedKeyframe
{
	public string Id { get; set; } = string.Empty;

	public float Time { get; set; }

	public bool Enabled { get; set; } = true;

	// Null means this value was not present in a legacy project. Playback keeps
	// the current native GPose value instead of replacing it with a fabricated 0.
	public bool? UpdatedRendering { get; set; }
	public bool? ManualFocus { get; set; }
	public bool? FocusDistanceOverride { get; set; }
	public float? NearFocusDistance { get; set; }
	public float? FarFocusDistance { get; set; }
	public float? FarBlurDistance { get; set; }
	public float? NearBlurRate { get; set; }
	public float? FarBlurRate { get; set; }
	public float? EffectMaskRate { get; set; }
	public float FocusDistance { get; set; } = 10f;
	public float? FNumber { get; set; }
	// Recorded focus follows the take's measured distance, even if capture used autofocus.
	public bool ReplayRecordedFocus { get; set; }

	public KeyframeInterpolationMode Interpolation { get; set; } = KeyframeInterpolationMode.Smooth;
}
