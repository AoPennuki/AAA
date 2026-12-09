#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

internal static class AaaMirrorFrameInterpolation
{
    internal static AaaMappedFrame Sample(AaaMappedFrame before, AaaMappedFrame after, float amount)
    {
        if (amount <= 0) return before;
        var a = before.Root;
        var b = after.Root;
        if (amount >= 1)
        {
            if (amount == 1 || a.Position == b.Position || Vector3.DistanceSquared(a.Position, b.Position) > 1)
                return after;
            // Legacy playback may extrapolate short translations. The other channels have already arrived.
            var predicted = new ActorRootKeyframe
            {
                Position = LerpVector(a.Position, b.Position, amount),
                Rotation = b.Rotation,
                ModelRotation = b.ModelRotation
            };
            return after with { Root = predicted };
        }
        var root = a.Position == b.Position && a.Rotation == b.Rotation && a.ModelRotation == b.ModelRotation
            ? a : new ActorRootKeyframe
        {
            Position = LerpVector(a.Position, b.Position, amount),
            Rotation = a.Rotation + MathF.IEEERemainder(b.Rotation - a.Rotation, MathF.Tau) * amount,
            ModelRotation = a.ModelRotation.HasValue || b.ModelRotation.HasValue
                ? BlendRotation(a.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Rotation),
                    b.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Rotation), amount)
                : null
        };

        bool samePoseSpace = before.PoseMode && after.PoseMode && before.RigMatches && after.RigMatches &&
            before.BoneOffsets == after.BoneOffsets;
        return before with
        {
            Root = root,
            Bones = samePoseSpace ? BlendBones(before.Bones, after.Bones, amount) : before.Bones,
            IkTargets = samePoseSpace ? BlendIk(before.IkTargets, after.IkTargets, amount) : before.IkTargets,
            Parameters = BlendParameters(before.Parameters, after.Parameters, amount),
            FaceControls = BlendFace(before.FaceControls, after.FaceControls, amount),
            Eyes = BlendEyes(before.Eyes, after.Eyes, amount),
            HeadRotation = before.HeadRotation is { } head && after.HeadRotation is { } nextHead
                ? BlendRotation(head, nextHead, amount) : before.HeadRotation,
            RenderedGaze = BlendRenderedGaze(before.RenderedGaze, after.RenderedGaze, amount),
            Gaze = BlendGaze(before.Gaze, after.Gaze, amount)
        };
    }

    private static IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> BlendBones(
        IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> before, IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> after, float t)
    {
        if (before.Count == 0 || after.Count == 0) return before;
        return before.ToDictionary(item => item.Key, item =>
        {
            var a = item.Value;
            if (!after.TryGetValue(item.Key, out var b) || a == b) return a;
            return new ActorBoneAdjustment(Blend(a.Position, b.Position), a.Rotation is { } ar && b.Rotation is { } br
                ? BlendRotation(ar, br, t) : a.Rotation, Blend(a.Scale, b.Scale));
        });

        Vector3? Blend(Vector3? a, Vector3? b) => a is { } x && b is { } y ? LerpVector(x, y, t) : a;
    }

    private static IReadOnlyDictionary<ActorBoneId, Vector3> BlendIk(
        IReadOnlyDictionary<ActorBoneId, Vector3> before, IReadOnlyDictionary<ActorBoneId, Vector3> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before :
            before.ToDictionary(item => item.Key, item =>
                after.TryGetValue(item.Key, out var point) ? LerpVector(item.Value, point, t) : item.Value);

    private static IReadOnlyList<ActorParameterKeyframe> BlendParameters(
        IReadOnlyList<ActorParameterKeyframe> before, IReadOnlyList<ActorParameterKeyframe> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before : before.Select(value =>
        {
            var next = after.FirstOrDefault(item => item.Channel == value.Channel);
            if (next == null || next.Value == value.Value) return value;
            var result = value.Clone();
            result.Value = LerpVector(value.Value, next.Value, t);
            return result;
        }).ToArray();

    private static IReadOnlyList<ActorFaceOverride> BlendFace(
        IReadOnlyList<ActorFaceOverride> before, IReadOnlyList<ActorFaceOverride> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before : before.Select(value =>
        {
            foreach (var next in after)
                if (next.Control == value.Control) return value with { Amount = Lerp(value.Amount, next.Amount, t) };
            return value;
        }).ToArray();

    private static NativeEyeKeyframe? BlendEyes(NativeEyeKeyframe? a, NativeEyeKeyframe? b, float t)
    {
        if (a == null || b == null || a.Tracking != b.Tracking || a.ManualOpening != b.ManualOpening) return a;
        return new() { Id = a.Id, Time = a.Time, Tracking = a.Tracking, ManualOpening = a.ManualOpening,
            TrackingIntensity = a.TrackingIntensity is { } x && b.TrackingIntensity is { } y ? Lerp(x, y, t) : a.TrackingIntensity,
            LeftOpening = Lerp(a.LeftOpening, b.LeftOpening, t), RightOpening = Lerp(a.RightOpening, b.RightOpening, t) };
    }

    private static IReadOnlyList<ActorRenderedGaze> BlendRenderedGaze(
        IReadOnlyList<ActorRenderedGaze> before, IReadOnlyList<ActorRenderedGaze> after, float t)
    {
        if (before.Count == 0 || after.Count == 0) return before;
        return before.Select(value =>
        {
            foreach (var next in after)
                if (next.Joint == value.Joint)
                    return value with { Rotation = BlendRotation(value.Rotation, next.Rotation, t) };
            return value;
        }).ToArray();
    }

    private static IReadOnlyList<ActorGazeKeyframe> BlendGaze(
        IReadOnlyList<ActorGazeKeyframe> before, IReadOnlyList<ActorGazeKeyframe> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before : before.Select(value =>
        {
            var next = after.FirstOrDefault(item => item.Channel == value.Channel && item.Enabled == value.Enabled &&
                item.NativeMode == value.NativeMode && item.NativeTargetId == value.NativeTargetId);
            if (next == null || next.Target == value.Target) return value;
            return new ActorGazeKeyframe { Id = value.Id, Time = value.Time, Channel = value.Channel, Enabled = value.Enabled,
                Target = LerpVector(value.Target, next.Target, t), NativeMode = value.NativeMode,
                NativeTargetId = value.NativeTargetId, TargetActorSlot = value.TargetActorSlot, FollowCamera = value.FollowCamera };
        }).ToArray();

    // a + (b - a) * t leaves every unchanged world or model axis bit-exact while another axis moves.
    internal static Vector3 LerpVector(Vector3 from, Vector3 to, float t) => from + (to - from) * t;

    internal static Quaternion BlendRotation(Quaternion from, Quaternion to, float t) =>
        from == to || from == -to ? from : Quaternion.Slerp(from, to, t);

    private static float Lerp(float from, float to, float t) => from + (to - from) * t;
}
