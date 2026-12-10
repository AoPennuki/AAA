using System;
using System.Text.Json.Serialization;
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

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LiveTrackingOverride { get; set; }

    internal const float LiveWriteTolerance = .5f;
    internal float EffectiveTrackingIntensity => Tracking ? TrackingIntensity ?? 1f : 0f;

    internal NativeEyeKeyframe? CopyLiveOverride(bool authoredTracking = false)
    {
        bool explicitTracking = LiveTrackingOverride || authoredTracking;
        float intensity = ManualOpening || explicitTracking ? EffectiveTrackingIntensity : 0f;
        if (intensity <= 0 && !ManualOpening) return null;
        return new NativeEyeKeyframe
        {
            Id = string.Empty,
            Tracking = intensity > 0,
            TrackingIntensity = intensity,
            LiveTrackingOverride = explicitTracking && intensity > 0,
            ManualOpening = ManualOpening,
            LeftOpening = ManualOpening ? LeftOpening : 100,
            RightOpening = ManualOpening ? RightOpening : 100,
        };
    }

    internal bool SameLiveControls(NativeEyeKeyframe other) =>
        Tracking == other.Tracking && ManualOpening == other.ManualOpening &&
        Math.Abs(EffectiveTrackingIntensity - other.EffectiveTrackingIntensity) < LiveWriteTolerance &&
        (!ManualOpening || Math.Abs(LeftOpening - other.LeftOpening) < LiveWriteTolerance &&
            Math.Abs(RightOpening - other.RightOpening) < LiveWriteTolerance);
}
