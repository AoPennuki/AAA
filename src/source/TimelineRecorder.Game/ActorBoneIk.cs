#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal readonly record struct ActorBoneIkJoint(ActorBoneId Bone, Vector3 Position, Quaternion Rotation, Quaternion ParentRotation);
internal readonly record struct ActorBoneIkChain(ActorBoneIkJoint Upper, ActorBoneIkJoint Middle, ActorBoneIkJoint End, Matrix4x4 WorldToModel, ActorBoneIkJoint? BodyJoint = null);

internal static class ActorBoneIk
{
    internal static bool IsHand(ActorBoneId bone) =>
        bone.Name is "j_te_l" or "j_te_r" or "j_hand_l" or "j_hand_r";

    internal static int UpperDepth(ActorBoneId bone) => bone.Name switch
    {
        "j_te_l" or "j_te_r" => 2,
        "j_hand_l" or "j_hand_r" => 3,
        "j_asi_d_l" or "j_asi_d_r" => 3,
        _ => 0,
    };

    internal static bool TrySolve(ActorBoneIkChain chain, Vector3 worldTarget,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> edits, Vector3? preferredBend = null, Vector3? localHinge = null, float hingeSign = 1f) =>
        TrySolve(chain, worldTarget, out edits, out _, preferredBend, localHinge, hingeSign);

    internal static bool TrySolve(ActorBoneIkChain chain, Vector3 worldTarget,
        out Dictionary<ActorBoneId, ActorBoneAdjustment> edits, out float reachError,
        Vector3? preferredBend = null, Vector3? localHinge = null, float hingeSign = 1f)
    {
        edits = new();
        reachError = 0;
        var upper = chain.Upper;
        var middle = chain.Middle;
        var end = chain.End;
        Vector3 target = Vector3.Transform(worldTarget, chain.WorldToModel);
        if (!float.IsFinite(target.LengthSquared())) return false;
        var endRotation = end.Rotation;
        ActorBoneAdjustment bodyEdit = default;
        if (chain.BodyJoint is { } body)
        {
            var from = end.Position - body.Position;
            var to = target - body.Position;
            if (from.LengthSquared() > 1e-8f && to.LengthSquared() > 1e-8f)
            {
                float influence = IsHand(end.Bone) ? .35f : .2f;
                var delta = Quaternion.Slerp(Quaternion.Identity, Swing(from, to), influence);
                bodyEdit = Rotation(Quaternion.Inverse(body.ParentRotation) * delta * body.Rotation);
                upper = RotateAround(upper, body.Position, delta);
                middle = RotateAround(middle, body.Position, delta);
                end = RotateAround(end, body.Position, delta);
            }
        }

        Vector3 first = middle.Position - upper.Position;
        Vector3 second = end.Position - middle.Position;
        Vector3 toTarget = target - upper.Position;
        float a = first.Length(), b = second.Length(), distance = toTarget.Length();
        if (!float.IsFinite(a + b + distance) || a < .0001f || b < .0001f) return false;

        if (distance < .0001f) toTarget = end.Position - upper.Position;
        if (toTarget.LengthSquared() < 1e-8f) toTarget = first;
        Vector3 direction = Vector3.Normalize(toTarget);
        Vector3 bend = preferredBend is { } pole ? pole - Vector3.Dot(pole, direction) * direction
            : Vector3.Cross(direction, Vector3.Cross(first, second));
        if (bend.LengthSquared() < 1e-8f)
        {
            Vector3 hinge = Vector3.Transform(Vector3.UnitZ, upper.Rotation);
            bend = Vector3.Cross(direction, hinge);
            if (bend.LengthSquared() < 1e-8f)
                bend = Vector3.Cross(Math.Abs(direction.Y) < .9f ? Vector3.UnitY : Vector3.UnitX, direction);
        }
        bend = Vector3.Normalize(bend);
        float range = Math.Clamp(distance, Math.Abs(a - b) + .00005f, a + b - .00005f);
        float along = (a * a + range * range - b * b) / (2 * range);
        float offset = MathF.Sqrt(Math.Max(0, a * a - along * along));
        Vector3 newFirst = direction * along + bend * offset;
        reachError = MathF.Abs(distance - range);
        Vector3 newSecond = direction * range - newFirst;
        Quaternion upperDelta = Swing(first, newFirst);
        if (localHinge is { } axis)
        {
            // Align the actual local hinge with the bend plane before solving
            // the forearm/shin. Swinging only the first segment would leave
            // part of that bend on the axes locked by the joint limit.
            var firstAxis = Vector3.Normalize(newFirst);
            var planeNormal = Vector3.Cross(newFirst, newSecond) * hingeSign;
            var hinge = Vector3.Transform(axis, upperDelta * middle.Rotation);
            hinge -= Vector3.Dot(hinge, firstAxis) * firstAxis;
            if (hinge.LengthSquared() > 1e-8f && planeNormal.LengthSquared() > 1e-8f)
            {
                hinge = Vector3.Normalize(hinge);
                planeNormal = Vector3.Normalize(planeNormal);
                float twist = MathF.Atan2(Vector3.Dot(firstAxis, Vector3.Cross(hinge, planeNormal)),
                    Vector3.Dot(hinge, planeNormal));
                upperDelta = Quaternion.CreateFromAxisAngle(firstAxis, twist) * upperDelta;
            }
        }
        Quaternion middleDelta = Swing(Vector3.Transform(second, upperDelta), newSecond);

        if (!bodyEdit.IsEmpty && chain.BodyJoint is { } bodyJoint)
            edits[bodyJoint.Bone] = bodyEdit;
        edits[upper.Bone] = Rotation(Quaternion.Inverse(upper.ParentRotation) * upperDelta * upper.Rotation);
        edits[middle.Bone] = Rotation(Quaternion.Inverse(upperDelta * middle.ParentRotation) * middleDelta * upperDelta * middle.Rotation);
        edits[end.Bone] = Rotation(Quaternion.Inverse(middleDelta * upperDelta * end.ParentRotation) * endRotation);
        return true;
    }

    private static ActorBoneIkJoint RotateAround(ActorBoneIkJoint joint, Vector3 pivot, Quaternion delta) =>
        joint with
        {
            Position = pivot + Vector3.Transform(joint.Position - pivot, delta),
            Rotation = delta * joint.Rotation,
            ParentRotation = delta * joint.ParentRotation,
        };

    private static ActorBoneAdjustment Rotation(Quaternion q) => new(null, Quaternion.Normalize(q), null);

    internal static Quaternion Swing(Vector3 a, Vector3 b)
    {
        a = Vector3.Normalize(a);
        b = Vector3.Normalize(b);
        float dot = Vector3.Dot(a, b);
        var cross = Vector3.Cross(a, b);
        // Near-opposite vectors still have a defined actual bend plane.
        // Only use a fixed fallback when the cross-product degenerates.
        if (dot < -.9999f && cross.LengthSquared() < 1e-12f)
        {
            var axis = Vector3.Cross(a, Math.Abs(a.Y) < .9f ? Vector3.UnitY : Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        return Quaternion.Normalize(new Quaternion(cross, 1 + dot));
    }
}
