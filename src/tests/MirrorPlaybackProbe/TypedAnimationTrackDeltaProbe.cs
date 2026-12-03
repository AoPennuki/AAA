using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class TypedAnimationTrackDeltaProbe
{
    internal static void Verify()
    {
        var role = Guid.NewGuid();
        var lookTarget = Guid.NewGuid();
        var head = new ActorBoneId("j_kao", 1, ActorBoneSlot.Character);
        var wrist = new ActorBoneId("j_kao", 2, ActorBoneSlot.MainHand);
        Vector3 desired = new(-.125f, .24f, 1.75f);
        var takeover = new ActorBoneAdjustment(desired, Quaternion.Identity, new(1.125f, .95f, 1));
        var take = new ActorBoneTakeRange("rendered", 0, 3);
        var authored = new ActorAnimationTimeline
        {
            Keyframes = [new() { Id = "action", Time = 1, ActionTimelineId = 42, Slot = 2, Speed = 1.125f }],
            LipKeyframes = [new() { Id = "lip", Time = .5f, ActionTimelineId = 12 }],
            NativeEyeKeyframes = [new() { Id = "eye", Time = 1.5f, ManualOpening = true, LeftOpening = .375f, RightOpening = .875f }],
            GazeKeyframes = [new() { Id = "look", Time = 0, NativeMode = 1, TargetActorSlot = 2 }],
            RenderedBoneTakes = [take],
            BoneTracks =
            [
                new() { Bone = head, Keyframes = [new(1.25f, new(Vector3.Zero, Quaternion.Identity, Vector3.One)) { Id = "head" }] },
                new() { Bone = wrist, RenderedCapture = true, RenderedTakeId = take.Id,
                    Keyframes = [new(2, new(null, Quaternion.Identity, Vector3.One)) { Id = "wrist" }] }
            ],
            VfxEvents = [new() { Id = "fx", Time = 2, ResourcePath = "vfx/common/eff/sample.avfx" }]
        };
        var bindingMap = new Dictionary<int, Guid> { [2] = lookTarget };
        var initial = AaaSharedTimeline.ActorAnimation(role, authored, bindingMap);
        authored.Keyframes[0].ActionTimelineId = 63;
        authored.LipKeyframes[0].Speed = .5f;
        authored.NativeEyeKeyframes[0].LeftOpening = .6875f;
        authored.BoneTracks[0].Keyframes[0] = authored.BoneTracks[0].Keyframes[0] with { Value = takeover };
        authored.VfxEvents[0].Time = 2.75f;
        var updated = AaaSharedTimeline.ActorAnimation(role, authored, bindingMap);
        if (!AnimationKeyframeDelta.TryCreate(initial.Payload, updated.Payload, out var delta) ||
            !AnimationKeyframeDelta.TryApply(initial.Payload, delta, out var rebuilt))
            throw new InvalidOperationException("Unable to build typed animation delta.");
        Require(JsonElement.DeepEquals(rebuilt, updated.Payload),
            "the real AAA exporter produces the exact authoritative archive after a multi-lane edit");

        var view = new MirrorReplicaView(9, null, new Dictionary<string, JsonElement> { [updated.Key] = rebuilt }, null)
        {
            ProjectRevisions = new Dictionary<string, long> { [updated.Key] = 9 }
        };
        var mappings = new Dictionary<Guid, MirrorLocalRole>
        {
            [role] = new(1, "self", new(0, "local", "Player", 71, 72, 0, 10), 71),
            [lookTarget] = new(3, "target", new(0, "local target", "Player", 81, 82, 0, 11), 81)
        };
        var target = AaaSharedTimeline.ReadActorTracks(role, view, mappings).Animation ??
            throw new InvalidOperationException("The AAA reader did not install the reconstructed actor track.");
        Require(target.Binding.GameObjectId == 71 && target.Keyframes.Single().ActionTimelineId == 63 &&
            target.LipKeyframes.Single().Speed == .5f && target.NativeEyeKeyframes.Single().LeftOpening == .6875f &&
            target.GazeKeyframes.Single() is { TargetActorSlot: 3, NativeTargetId: 81 } &&
            target.VfxEvents.Single().Time == 2.75f,
            "the receiving AAA track adapter restores actions, facial controls, VFX and a local gaze target");
        Require(target.BoneTracks[0].Bone == head && target.BoneTracks[0].Keyframes[0].Value == takeover &&
            target.BoneTracks[1].Bone == wrist && target.BoneTracks[1].RenderedTakeId == take.Id &&
            target.BoneTracks[1].Keyframes[0].Value.Position == null && target.RenderedBoneTakes.Single() == take,
            "authored FK values and distinct rendered bone wiring survive the real AAA loader");
    }

    private static void Require(bool yes, string label)
    {
        if (!yes) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
