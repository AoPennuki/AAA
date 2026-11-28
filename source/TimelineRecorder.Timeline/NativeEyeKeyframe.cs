using System;
namespace TimelineRecorder.Timeline;
public sealed class NativeEyeKeyframe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public float Time { get; set; }
    public bool Tracking { get; set; }
    // Native GroupPoseEyelidTracking is a 0..100 intensity, not a boolean.
    // Null denotes an older project that only saved the boolean field.
    public float? TrackingIntensity { get; set; }
    public bool ManualOpening { get; set; }
    public float LeftOpening { get; set; }
    public float RightOpening { get; set; }
    public KeyframeInterpolationMode Interpolation { get; set; }
}
