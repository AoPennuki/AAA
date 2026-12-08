using System;
using System.Numerics;

namespace TimelineRecorder.Mirror.Aaa;

// This setting belongs only to the local player's displayed phantom.
internal readonly record struct MirrorRootDisplay(float Smoothing, Vector3 Offset)
{
    internal const float MinSmoothing = .25f;
    internal const float MaxSmoothing = 2f;
    internal const float OffsetLimit = 1000f;
    internal static MirrorRootDisplay Default => new(1f, Vector3.Zero);

    internal MirrorRootDisplay Normalize() => new(
        Bound(Smoothing, 1f, MinSmoothing, MaxSmoothing),
        new(Bound(Offset.X, 0f, -OffsetLimit, OffsetLimit), Bound(Offset.Y, 0f, -OffsetLimit, OffsetLimit),
            Bound(Offset.Z, 0f, -OffsetLimit, OffsetLimit)));

    private static float Bound(float value, float fallback, float min, float max) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
