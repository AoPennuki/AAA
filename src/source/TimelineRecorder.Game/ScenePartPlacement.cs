using System;
using System.Numerics;
using Brio.Core;
using Brio.Services.Timeline;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// Authored is local to the immediate prefab parent. World is the currently rendered placement.
public readonly record struct ScenePartPlacement(SceneObjectPart Part, Transform Parent, Transform Authored, Transform World)
{
    internal static Transform Compose(Transform parent, Transform local) => new()
    {
        Position = parent.Position + Vector3.Transform(local.Position * parent.Scale, parent.Rotation),
        Rotation = Quaternion.Normalize(parent.Rotation * local.Rotation),
        Scale = parent.Scale * local.Scale,
    };

    internal bool TryGetOffset(Vector3 position, Quaternion rotation, ref WorldObjectKeyframe value)
    {
        if (!ActorRootKeyframe.IsValidRotation(rotation) || !ActorRootKeyframe.IsValidRotation(Parent.Rotation) ||
            !ActorRootKeyframe.IsValidRotation(Authored.Rotation) ||
            MathF.Min(MathF.Abs(Parent.Scale.X), MathF.Min(MathF.Abs(Parent.Scale.Y), MathF.Abs(Parent.Scale.Z))) < .000001f)
            return false;
        var toParent = Quaternion.Inverse(Parent.Rotation);
        var local = Vector3.Transform(position - Parent.Position, toParent) / Parent.Scale - Authored.Position;
        if (!float.IsFinite(local.X) || !float.IsFinite(local.Y) || !float.IsFinite(local.Z)) return false;
        value.Position = local;
        value.Rotation = Quaternion.Normalize(Quaternion.Inverse(Authored.Rotation) * toParent * rotation);
        return true;
    }
}
