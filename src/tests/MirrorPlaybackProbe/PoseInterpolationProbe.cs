using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

internal static class PoseInterpolationProbe
{
    internal static void Verify()
    {
        var head = new ActorBoneId("j_kao", 0, ActorBoneSlot.Character);
        var wrist = new ActorBoneId("j_te_l", 0, ActorBoneSlot.Character);
        var before = Frame(0);
        var after = Frame(2);
        var halfway = AaaMirrorFrameInterpolation.Sample(before, after, .5f);
        var blended = halfway.Bones[head];
        Require(halfway.Root.Position == new Vector3(1, 0, 0) && blended.Position == new Vector3(1, 0, 0) &&
            blended.Scale == new Vector3(2) && blended.Rotation is { } rotation &&
            MathF.Abs(Quaternion.Dot(rotation, Quaternion.CreateFromAxisAngle(Vector3.UnitY, .5f))) > .99999f &&
            halfway.IkTargets[wrist] == Vector3.One, "same-space samples interpolate FK translation, shortest rotation, scale and IK");

        var headOrientation = Quaternion.CreateFromYawPitchRoll(.7f, .14f, -.11f);
        var destinationNeck = Quaternion.CreateFromYawPitchRoll(-.35f, .24f, .15f);
        Require(BrioActorBoneDriver.TryConvertModelRotation(headOrientation, destinationNeck, out var localHead) &&
            MathF.Abs(Quaternion.Dot(destinationNeck * localHead, headOrientation)) > .99999f &&
            !BrioActorBoneDriver.TryConvertModelRotation(headOrientation, default, out _),
            "model-space head output accounts for the receiver's neck orientation and rejects an invalid parent");
        var halfHead = AaaMirrorFrameInterpolation.Sample(before with { HeadRotation = Quaternion.Identity },
            after with { HeadRotation = headOrientation }, .5f);
        Require(halfHead.HeadRotation is { } blendedHead &&
            MathF.Abs(Quaternion.Dot(Quaternion.Slerp(Quaternion.Identity, headOrientation, .5f), blendedHead)) > .99999f,
            "head rotation interpolates independently of gaze targets and the pose rig");

        var afterEyes = new ActorRenderedGaze[]
        {
            new(ActorRenderedGazeJoint.LeftEye, headOrientation),
            new(ActorRenderedGazeJoint.RightEye, destinationNeck),
        };
        var known = before with { RenderedGaze = afterEyes.Select(item => item with { Rotation = Quaternion.Identity }).ToArray() };
        var next = after with { RenderedGaze = afterEyes };
        var mixed = AaaMirrorFrameInterpolation.Sample(known, next, .5f);
        Require(mixed.RenderedGaze.Count == 2 && mixed.RenderedGaze.Zip(afterEyes, (a, b) => a.Joint == b.Joint &&
            MathF.Abs(Quaternion.Dot(a.Rotation, Quaternion.Slerp(Quaternion.Identity, b.Rotation, .5f))) > .99999f).All(same => same),
            "both eyeballs interpolate independently in their face rig");
        Require(AaaMirrorFrameInterpolation.Sample(next, after, .5f).RenderedGaze.Count == 2 &&
            AaaMirrorFrameInterpolation.Sample(next, after, 1).RenderedGaze.Count == 0,
            "a missing rendered channel releases at its source sample boundary");

        var newSpace = after with { BoneOffsets = true };
        var justBefore = AaaMirrorFrameInterpolation.Sample(before, newSpace, .99f);
        Require(!justBefore.BoneOffsets && ReferenceEquals(justBefore.Bones, before.Bones) &&
            ReferenceEquals(justBefore.IkTargets, before.IkTargets) && MathF.Abs(justBefore.Root.Position.X - 1.98f) < 1e-5,
            "root motion stays continuous while FK and IK hold their last complete pose space");
        var edge = AaaMirrorFrameInterpolation.Sample(before, newSpace, 1);
        Require(edge.BoneOffsets && ReferenceEquals(edge.Bones, newSpace.Bones) &&
            ReferenceEquals(edge.IkTargets, newSpace.IkTargets), "offset pose and IK activate together at the selected sample");
        var native = Frame(3) with
        {
            PoseMode = false, Bones = new Dictionary<ActorBoneId, ActorBoneAdjustment>(),
            IkTargets = new Dictionary<ActorBoneId, Vector3>()
        };
        var exiting = AaaMirrorFrameInterpolation.Sample(newSpace, native, 1);
        Require(exiting.Bones.Count == 0 && exiting.IkTargets.Count == 0 && !exiting.PoseMode,
            "native mode releases the entire precise pose and preserves root motion");
        var rebuilt = AaaMirrorFrameInterpolation.Sample(before, after with { RigMatches = false }, .5f);
        Require(ReferenceEquals(rebuilt.Bones, before.Bones) && ReferenceEquals(rebuilt.IkTargets, before.IkTargets),
            "a sample with an unresolved rig cannot influence the preceding precise pose");

        AaaMappedFrame Frame(float t) => new(new() { Position = new(t, 0, 0) }, [], [], true, null, null, [],
            true, new Dictionary<ActorBoneId, ActorBoneAdjustment>
            {
                [head] = new(new Vector3(t, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, t / 2), new Vector3(1 + t))
            }, true, new Dictionary<ActorBoneId, Vector3> { [wrist] = new(t) });
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
