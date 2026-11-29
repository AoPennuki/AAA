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
        var selected = amount >= 1 ? after : before;
        var a = before.Root;
        var b = after.Root;
        bool extrapolate = amount > 1 && Vector3.DistanceSquared(a.Position, b.Position) <= 1;
        var root = new ActorRootKeyframe
        {
            Position = Vector3.Lerp(a.Position, b.Position, extrapolate ? amount : Math.Min(amount, 1)),
            Rotation = a.Rotation + MathF.IEEERemainder(b.Rotation - a.Rotation, MathF.Tau) * Math.Min(amount, 1),
            ModelRotation = a.ModelRotation.HasValue || b.ModelRotation.HasValue
                ? Quaternion.Slerp(a.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Rotation),
                    b.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Rotation), Math.Min(amount, 1))
                : null
        };
        if (amount <= 0 || amount >= 1)
            return selected with { Root = root };

        return before with
        {
            Root = root,
            Bones = before.PoseMode && after.PoseMode && before.BoneOffsets == after.BoneOffsets
                ? BlendBones(before.Bones, after.Bones, amount) : before.Bones,
            IkTargets = BlendIk(before.IkTargets, after.IkTargets, amount),
            Parameters = BlendParameters(before.Parameters, after.Parameters, amount),
            FaceControls = BlendFace(before.FaceControls, after.FaceControls, amount),
            Eyes = BlendEyes(before.Eyes, after.Eyes, amount),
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
                ? Quaternion.Slerp(ar, br, t) : a.Rotation, Blend(a.Scale, b.Scale));
        });

        Vector3? Blend(Vector3? a, Vector3? b) => a is { } x && b is { } y ? Vector3.Lerp(x, y, t) : a;
    }

    private static IReadOnlyDictionary<ActorBoneId, Vector3> BlendIk(
        IReadOnlyDictionary<ActorBoneId, Vector3> before, IReadOnlyDictionary<ActorBoneId, Vector3> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before :
            before.ToDictionary(item => item.Key, item =>
                after.TryGetValue(item.Key, out var point) ? Vector3.Lerp(item.Value, point, t) : item.Value);

    private static IReadOnlyList<ActorParameterKeyframe> BlendParameters(
        IReadOnlyList<ActorParameterKeyframe> before, IReadOnlyList<ActorParameterKeyframe> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before : before.Select(value =>
        {
            var next = after.FirstOrDefault(item => item.Channel == value.Channel);
            if (next == null || next.Value == value.Value) return value;
            var result = value.Clone();
            result.Value = Vector3.Lerp(value.Value, next.Value, t);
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

    private static IReadOnlyList<ActorGazeKeyframe> BlendGaze(
        IReadOnlyList<ActorGazeKeyframe> before, IReadOnlyList<ActorGazeKeyframe> after, float t) =>
        before.Count == 0 || after.Count == 0 ? before : before.Select(value =>
        {
            var next = after.FirstOrDefault(item => item.Channel == value.Channel && item.Enabled == value.Enabled &&
                item.NativeMode == value.NativeMode && item.NativeTargetId == value.NativeTargetId);
            if (next == null || next.Target == value.Target) return value;
            return new ActorGazeKeyframe { Id = value.Id, Time = value.Time, Channel = value.Channel, Enabled = value.Enabled,
                Target = Vector3.Lerp(value.Target, next.Target, t), NativeMode = value.NativeMode,
                NativeTargetId = value.NativeTargetId, TargetActorSlot = value.TargetActorSlot, FollowCamera = value.FollowCamera };
        }).ToArray();

    private static float Lerp(float from, float to, float t) => from + (to - from) * t;
}
