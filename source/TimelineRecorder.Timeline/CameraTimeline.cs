using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

public sealed class CameraTimeline
{
	public const uint DefaultRouteColor = 0xCCFFCC47;

	public int Version { get; set; } = 5;

	public uint RouteColor { get; set; } = DefaultRouteColor;

    public HashSet<string> DisabledTracks { get; set; } = new();

	public float Duration { get; set; }

	public List<CameraKeyframe> Keyframes { get; set; } = new List<CameraKeyframe>();

	public List<CameraLensKeyframe> LensKeyframes { get; set; } = new List<CameraLensKeyframe>();

	public List<CameraLensKeyframe> FovKeyframes { get; set; } = new List<CameraLensKeyframe>();

	public List<CameraLensKeyframe> DistanceKeyframes { get; set; } = new List<CameraLensKeyframe>();

	public List<CameraDofKeyframe> DofKeyframes { get; set; } = new List<CameraDofKeyframe>();
}
