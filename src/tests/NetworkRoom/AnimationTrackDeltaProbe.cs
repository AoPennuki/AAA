using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class AnimationTrackDeltaProbe
{
    private static readonly Guid Target = Guid.Parse("22e13b14-4385-463c-95a8-3af1466d71fc");

    internal static async Task RunAsync(Uri relay, CancellationToken token)
    {
        var initial = Track(0);
        var updated = Track(1);
        var third = Track(2);
        var packed = MirrorTimelinePayload.Pack(initial);
        Require(TimelineTrackEnvelope.IsPacked(packed), "animation fixture uses the full compressed track");
        Require(AnimationKeyframeDelta.TryCreate(initial, updated, out var delta) &&
            AnimationKeyframeDelta.TryApply(packed, delta, out var merged) && JsonElement.DeepEquals(merged, updated),
            "one revision reconstructs action, expression, eye, VFX and exact bone edits together");

        var invalid = TransportSocket.PayloadElement(new
        {
            Lanes = new[]
            {
                new { Name = "BoneTracks", BoneIndex = 50000, Set = new[] { new { Id = "b1-k-008", Time = 2 } }, Remove = Array.Empty<string>() }
            }
        });
        Require(!AnimationKeyframeDelta.TryApply(initial, invalid, out _), "a patch cannot reference a missing bone lane");
        var crossBoneDuplicate = TransportSocket.PayloadElement(new
        {
            Lanes = new[] { new { Name = "BoneTracks", BoneIndex = 4,
                Set = new[] { new { Id = "b1-k-008", Time = 2 } }, Remove = Array.Empty<string>() } }
        });
        Require(!AnimationKeyframeDelta.TryApply(initial, crossBoneDuplicate, out _), "bone key identity stays unique across authored and rendered lanes");
        var repeated = TransportSocket.PayloadElement(new
        {
            Lanes = Enumerable.Range(0, 2).Select(_ => new { Name = "LipKeyframes",
                Set = new[] { new { Id = "k-000", Time = 0, LipTimelineId = 7 } }, Remove = Array.Empty<string>() }).ToArray()
        });
        Require(!AnimationKeyframeDelta.TryApply(initial, repeated, out _), "duplicate lanes cannot overwrite one another");
        Require(!AnimationKeyframeDelta.TryCreate(initial, Track(1, replaceTarget: true), out _),
            "replacing a gaze-role mapping uses the full authoritative document");
        Require(!AnimationKeyframeDelta.TryCreate(initial, Track(1, addBone: true), out _),
            "inserting a new bone track replaces the complete binding table");
        Require(!AnimationKeyframeDelta.TryCreate(initial, Track(1, dense: true), out _),
            "an edit exceeding the bounded per-frame patch uses full delivery");

        await RootTrackDeltaProbe.VerifyWireAsync(relay, token, "animation", initial, updated, third, invalid,
            "480 authored bone keys plus animation lanes");
    }

    private static JsonElement Track(int step, bool replaceTarget = false, bool addBone = false, bool dense = false)
    {
        string Id(int i) => $"k-{i:D3}";
        var actions = Enumerable.Range(0, 144).Select(i => new
        {
            Id = Id(i), Time = i * .25f, ActionTimelineId = i == 7 && step > 0 ? 915 : 120 + i,
            Slot = i % 2, Speed = 1 + i % 3 * .1f, PlayMode = 0
        }).ToArray();
        var boneTracks = Enumerable.Range(0, addBone ? 9 : 8).Select(bone => new
        {
            Bone = new { Name = "j_kao", Partial = bone % 4, Slot = bone / 4 },
            RenderedCapture = bone >= 4, RenderedTakeId = bone >= 4 ? "rendered-take" : "",
            Keyframes = Enumerable.Range(0, 60).Select(i =>
            {
                float x = (i - bone) / 75f;
                if (dense || bone == 1 && i == 8 && step > 0) x = -x;
                if (bone == 6 && i == 11 && step > 0) x = step / 124f;
                return new
                {
                    Id = $"b{bone}-{Id(i)}", Time = i * .25f, Interpolation = 1,
                    Value = new { Position = new { X = x, Y = .5f, Z = -.25f }, Rotation = new { X = 0, Y = 0, Z = 0, W = 1 },
                        Scale = new { X = 1f, Y = 1 + i / 200f, Z = .95f } },
                    SourceRest = new { Position = new { X = -.6f, Y = .1f, Z = .4f }, Rotation = (object?)null, Scale = (object?)null }
                };
            }).ToArray()
        }).ToArray();
        var vfx = new List<object> { new { Id = "fx-keep", Time = 1.5f, ResourcePath = "vfx/common/eff/sample.avfx" } };
        if (step > 0) vfx.Add(new { Id = "fx-add", Time = 36f, ResourcePath = "vfx/common/eff/sample2.avfx" });
        return JsonSerializer.SerializeToElement(new
        {
            Track = new
            {
                Version = 1, Duration = step > 0 ? 36f : 35.75f, Binding = new { },
                Keyframes = actions,
                LipKeyframes = new[] { new { Id = "k-007", Time = 1.5f, LipTimelineId = step > 0 ? 9 : 7 } },
                GazeKeyframes = new[] { new { Id = "gaze", Time = 0f, NativeMode = 1, TargetActorSlot = 2 } },
                NativeEyeKeyframes = step > 0 ? Array.Empty<object>() : [new { Id = "eye-remove", Time = 4f, LeftOpening = .9f }],
                ParameterKeyframes = new[] { new { Id = "parameter", Time = .75f, Value = new { X = step > 0 ? .1f : .7f } } },
                RaceKeyframes = Array.Empty<object>(), BoneTracks = boneTracks,
                RenderedBoneTakes = new[] { new { Id = "rendered-take", StartTime = 0f, EndTime = 15f } },
                VfxEvents = vfx, EyeLeadSeconds = 0f
            },
            GazeTargets = new Dictionary<int, Guid> { [2] = replaceTarget ? Guid.Empty : Target }
        });
    }

    private static void Require(bool yes, string label)
    {
        if (!yes) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
