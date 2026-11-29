#nullable enable
using System.Numerics;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class CameraBakeProbe
{
    internal static void Verify()
    {
        VerifyMultipleAnchors();
        VerifyMissingFollowTrack();
        VerifyUnboundSelectedBake();
    }

    private static void VerifyMultipleAnchors()
    {
        var cameraOutput = new CameraHandoffProbe.Camera();
        using var controller = CameraHandoffProbe.Create(cameraOutput, new CameraHandoffProbe.RecordingRoot());
        controller.CameraPlaybackSpeed = 1.5f;
        controller.ActorRootPlaybackSpeed = .75f;
        var a = AddActor(controller, 71, 10, 21);
        var b = AddActor(controller, 72, -40, -33);
        controller.ActorTimeline.Keyframes.Insert(1, new()
        {
            Id = "root-cut", Time = 1.65f, Position = new(-39, 0, 0), Interpolation = KeyframeInterpolationMode.Cut
        });
        b.LoopPlayback = true;
        b.LoopDuration = 2.5f;
        var unrelated = AddActor(controller, 73, 90, 130);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.CameraTimeline.Keyframes.AddRange([
            Camera("a-start", 0, a.Binding, new(7, 0, 0)),
            Camera("a-end", 1.5f, a.Binding, new(7, 0, 0)),
            Camera("b-start", 3, b.Binding, new(-47, 0, 0)),
            Camera("b-end", 4.5f, b.Binding, new(-47, 0, 0))
        ]);
        float rootBoundary = 1.65f / .75f * 1.5f;
        float[] edges = [1.5f, 3, rootBoundary, 3.75f];
        var times = Enumerable.Range(0, 181).Select(i => i / 40f)
            .Concat(edges.SelectMany(edge => new[] { MathF.BitDecrement(edge), edge, MathF.BitIncrement(edge) }))
            .Order().ToArray();
        var expected = times.Select(time => controller.SampleCameraRoutePosition(time)).ToArray();
        const float previewTime = 3.55f;
        controller.SetCameraCurrentTime(previewTime, evaluate: true);
        var previewBefore = cameraOutput.Last;
        bool baked = controller.RenderRootMotionCamera();
        controller.SetCameraCurrentTime(previewTime, evaluate: true);
        var previewAfter = cameraOutput.Last;
        bool matchedPreview = previewBefore != null && previewAfter != null &&
            Vector3.Distance(previewBefore.Position, previewAfter.Position) < .00001f &&
            Vector3.Distance(previewBefore.LookAt, previewAfter.LookAt) < .00001f;
        var actual = times.Select(time => controller.SampleCameraRoutePosition(time)).ToArray();
        int worst = Enumerable.Range(0, times.Length).MaxBy(i => Vector3.Distance(actual[i], expected[i]));
        float max = Vector3.Distance(actual[worst], expected[worst]);
        bool staticCamera = controller.CameraTimeline.Keyframes.All(key => !key.FollowActorRoot && key.FollowActorBinding == null);
        bool cut = controller.CameraTimeline.Keyframes.Any(key => key.Time == 3.75f && key.Kind == CameraKeyframeKind.Cut);
        bool untouchedActors = a.RootTimeline.Keyframes.Count == 2 && b.RootTimeline.Keyframes.Count == 3 &&
            unrelated.RootTimeline.Keyframes.Count == 2 && controller.SelectedActorWorkspaceEntry?.Id == unrelated.Id;
        bool stored;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-camera-bake-{Guid.NewGuid():N}.gcam");
        try
        {
            TimelineIo.SaveCamera(path, controller.CameraTimeline);
            var reloaded = TimelineIo.LoadCamera(path);
            stored = times.Select(time => TimelineMath.SampleCameraMotion(reloaded, time).Position).SequenceEqual(actual) &&
                reloaded.Keyframes.Any(key => key.Time == MathF.BitDecrement(3.75f));
        }
        finally { File.Delete(path); }

        controller.UndoTimelineEdit();
        bool undo = controller.CameraTimeline.Keyframes.Select(key => key.FollowActorBinding?.GameObjectId)
            .SequenceEqual(new ulong?[] {71, 71, 72, 72}) &&
            times.Select(time => controller.SampleCameraRoutePosition(time)).SequenceEqual(expected);
        controller.RedoTimelineEdit();
        bool redo = times.Select(time => controller.SampleCameraRoutePosition(time)).SequenceEqual(actual);
        Check(baked && max < .00002f && staticCamera && cut && untouchedActors && undo && redo && stored && matchedPreview,
            $"camera bake preserves two bound actors, mixed follow transitions, root cuts and loop seams: baked={baked}, maxError={max:G7}@{times[worst]:R}, preview={matchedPreview}, loopCut={cut}, actors={untouchedActors}, undo={undo}, redo={redo}, stored={stored}");
        var authored = controller.CameraTimeline.Keyframes.Select(key => (key.Id, key.Time)).ToArray();
        bool copied = controller.CopyTimelineTrack("camera") && controller.PasteTimelineTrack("camera");
        bool exact = copied && controller.CameraTimeline.Keyframes.Select(key => key.Time).SequenceEqual(authored.Select(key => key.Time)) &&
            !controller.CameraTimeline.Keyframes.Select(key => key.Id).Intersect(authored.Select(key => key.Id)).Any() &&
            times.Select(time => controller.SampleCameraRoutePosition(time)).SequenceEqual(actual);
        if (copied) controller.UndoTimelineEdit();
        bool trackUndo = controller.CameraTimeline.Keyframes.Select(key => (key.Id, key.Time)).SequenceEqual(authored);
        Check(copied && exact && trackUndo,
            $"camera whole-track paste keeps baked cut guards: pasted={copied}, exact={exact}, undo={trackUndo}, status={controller.TimelineKeyClipboardStatus}");

        controller.CameraPlaybackSpeed = 1.7f;
        float cutTime = (float)(3.75 * 1.7f / 1.5f);
        bool scaled = controller.PasteTimelineTrack("camera") &&
            controller.CameraTimeline.Keyframes.Any(key => key.Kind == CameraKeyframeKind.Cut && key.Time == cutTime) &&
            controller.CameraTimeline.Keyframes.Any(key => key.Time == MathF.BitDecrement(cutTime)) &&
            controller.SampleCameraRoutePosition(cutTime) == actual[Array.IndexOf(times, 3.75f)] &&
            controller.SampleCameraRoutePosition(MathF.BitDecrement(cutTime)) ==
                actual[Array.IndexOf(times, MathF.BitDecrement(3.75f))];
        Check(scaled, $"camera whole-track paste at a new rate keeps distinct left and right poses at the cut, status={controller.TimelineKeyClipboardStatus}");
    }

    private static void VerifyMissingFollowTrack()
    {
        using var controller = ActorToolkitProbe.Create();
        var selected = AddActor(controller, 73, 10, 25);
        var invalid = new ActorBinding { GameObjectId = 71, ObjectIndex = 71, Name = "missing at bake" };
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var start = Camera("missing", 0, invalid, Vector3.Zero);
        var end = Camera("existing", 2, selected.Binding, Vector3.Zero);
        controller.CameraTimeline.Keyframes.AddRange([start, end]);
        bool rejected = !controller.RenderRootMotionCamera(out bool dense, out string? missing) &&
            !dense && missing == invalid.Name;
        bool unchanged = controller.CameraTimeline.Keyframes.SequenceEqual([start, end]);
        Check(rejected && unchanged,
            $"camera bake rejects unresolved explicitly bound actors atomically: rejected={rejected}, unchanged={unchanged}");
    }

    private static void VerifyUnboundSelectedBake()
    {
        using var controller = ActorToolkitProbe.Create();
        AddActor(controller, 73, 10, 25);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.CameraTimeline.Keyframes.AddRange([
            Camera("start", 0, null, Vector3.Zero),
            Camera("end", 2, null, Vector3.Zero)
        ]);
        var original = TimelineMath.SampleCameraMotion(controller.CameraTimeline, 1);
        bool baked = controller.RenderRootMotionCamera();
        var after = TimelineMath.SampleCameraMotion(controller.CameraTimeline, 1);
        Check(baked && Vector3.Distance(after.Position, original.Position + new Vector3(7.5f, 0, 0)) < .001f,
            "unbound camera still bakes the selected actor from the opening root anchor");
    }

    private static TimelineRecorder.Entities.TimelineActorEntity AddActor(TimelineController controller, ushort id, float start, float end)
    {
        var actor = controller.AddActorWorkspaceEntry(new() { GameObjectId = id, ObjectIndex = id, Name = $"actor-{id}" });
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Id = "root-start", Time = 0, Position = new(start, 0, 0) },
            new() { Id = "root-end", Time = 2, Position = new(end, 0, 0) }
        ]);
        return actor;
    }

    private static CameraKeyframe Camera(string id, float time, ActorBinding? binding, Vector3 anchor) => new()
    {
        Id = id, Time = time, FollowActorRoot = binding != null, FollowActorBinding = binding, FollowRootPosition = anchor,
        Position = new(time, 5, 10), LookAt = new(time, 5, 5), Fov = .8f, Distance = 5
    };

    private static void Check(bool pass, string detail)
    {
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {detail}");
        if (!pass) Environment.ExitCode = 1;
    }
}
