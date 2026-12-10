using System.Numerics;
using TimelineRecorder.Mirror.V3;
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
        Require(BrioActorBoneDriver.TryConvertHeadRotation(headOrientation, destinationNeck, out var localHead) &&
            MathF.Abs(Quaternion.Dot(destinationNeck * localHead, headOrientation)) > .99999f &&
            !BrioActorBoneDriver.TryConvertHeadRotation(headOrientation, default, out _),
            "model-space head output accounts for the receiver's neck orientation and rejects an invalid parent");
        var profile = new MirrorActorProfile(Guid.NewGuid(), "fixture.lvb", "rig", [], default);
        var packet = AaaMirrorPayloads.Frame(profile, new(), [], new(true, [], null, null,
            [new(ActorGazeChannel.Head, true, new(3, 4, 5), 3, null, false)]));
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(packet.Effects.GetRawText())!.AsObject();
        legacy["HeadRotation"] = System.Text.Json.Nodes.JsonNode.Parse("""{"X":0,"Y":0.6,"Z":0,"W":0.8}""");
        var parsed = AaaMirrorPayloads.ReadFrame(profile, packet with
        {
            Effects = System.Text.Json.JsonSerializer.SerializeToElement(legacy)
        }, profile.RigId);
        Require(parsed.Gaze.Single().Target == new Vector3(3, 4, 5) && parsed.Bones.Count == 0,
            "legacy head rotation leaves the native gaze parameters and pose independent");

        VerifyLiveEyes();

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

    private static void VerifyLiveEyes()
    {
        var profile = new MirrorActorProfile(Guid.NewGuid(), "fixture.lvb", "rig", [], default);
        AaaMappedFrame Decode(NativeEyeKeyframe? eyes)
        {
            var frame = AaaMirrorPayloads.Frame(profile, new(), [], new AaaLiveEffects(true, [], null, eyes, []));
            return AaaMirrorPayloads.ReadFrame(profile, frame, profile.RigId);
        }
        var ambient = new NativeEyeKeyframe { Tracking = true, TrackingIntensity = 100, LeftOpening = 11, RightOpening = 30 };
        Require(ambient.CopyLiveOverride() == null && Decode(ambient).Eyes == null,
            "neither new capture nor legacy ambient tracking takes ownership of mirrored eyelids");
        var tracking = Decode(ambient.CopyLiveOverride(authoredTracking: true));
        Require(tracking.Eyes is { LiveTrackingOverride: true, TrackingIntensity: 100, ManualOpening: false,
            LeftOpening: 100, RightOpening: 100 }, "an authored tracking key sends its intensity without automatic eyelid samples");

        var start = Decode(new NativeEyeKeyframe { ManualOpening = true, LeftOpening = 20, RightOpening = 40 });
        var end = Decode(new NativeEyeKeyframe { ManualOpening = true, LeftOpening = 60, RightOpening = 80 });
        var half = AaaMirrorFrameInterpolation.Sample(start, end, .5f);
        Require(half.Eyes is { ManualOpening: true, LeftOpening: 40, RightOpening: 60 } eyes &&
            eyes.SameLiveControls(new NativeEyeKeyframe { ManualOpening = true, LeftOpening = 40.1f, RightOpening = 60.1f }) &&
            !eyes.SameLiveControls(new NativeEyeKeyframe { ManualOpening = true, LeftOpening = 42, RightOpening = 60 }),
            "manual eyelids interpolate independently and ignore sub-threshold write noise");
        var release = Decode(null);
        Require(AaaMirrorFrameInterpolation.Sample(end, release, .99f).Eyes != null &&
            AaaMirrorFrameInterpolation.Sample(end, release, 1f).Eyes == null,
            "the room releases explicit eyelid control at the authored sample boundary");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
