#nullable enable
using System.Numerics;

namespace TimelineRecorder.Timeline;

internal static class ActorBoneRetarget
{
    internal static ActorBoneAdjustment Apply(ActorBoneAdjustment value, ActorBoneAdjustment source, ActorBoneAdjustment target)
    {
        if (source == target) return value;
        Quaternion sourceRotation = source.Rotation ?? Quaternion.Identity;
        Quaternion targetRotation = target.Rotation ?? Quaternion.Identity;
        Quaternion axisChange = targetRotation * Quaternion.Inverse(sourceRotation);
        Vector3? position = value.Position;
        if (position is { } v && source.Position is { } from && target.Position is { } to)
        {
            float referenceLength = from.Length();
            float ratio = referenceLength > .0001f ? to.Length() / referenceLength : 1f;
            position = to + Vector3.Transform((v - from) * ratio, axisChange);
        }

        Quaternion? rotation = value.Rotation is { } r ? Quaternion.Normalize(axisChange * r) : null;
        Vector3? scale = value.Scale;
        if (scale is { } size && source.Scale is { } start && target.Scale is { } end)
            scale = new Vector3(ScaleAxis(size.X, start.X, end.X), ScaleAxis(size.Y, start.Y, end.Y), ScaleAxis(size.Z, start.Z, end.Z));
        return new(position, rotation, scale);
    }

    private static float ScaleAxis(float value, float source, float target) =>
        System.Math.Abs(source) > .0001f ? value / source * target : value;
}
