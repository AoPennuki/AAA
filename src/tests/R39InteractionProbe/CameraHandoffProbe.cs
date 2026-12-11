#nullable enable
using System.Numerics;
using System.Reflection;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Camera.NativeControl;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class CameraHandoffProbe
{
    internal static void Verify()
    {
        VerifyReleaseAcrossTransports();
        VerifyRecordAtSceneEnd();
        VerifyCameraStopSample(punchIn: false);
        VerifyCameraStopSample(punchIn: true);
        VerifyCameraCaptureRejectsInvalidPose();
        VerifyCameraRollRoundTrip();
        VerifyRecordingFrameworkGap();
        VerifyRecordWhileDirectorPlays();
        VerifyRecordingPreservesAuthoredPrefix("orbit", 1.6f);
        VerifyRecordingPreservesAuthoredPrefix("curve", 1.6f);
        VerifyRecordingPreservesAuthoredPrefix("curve", 2f);
        VerifyRecordingPreservesAuthoredPrefix("cut", 1.6f);
        VerifyViewportFrameEditing(30);
        VerifyViewportFrameEditing(60);
        VerifyViewportCameraStepAtCut();
        VerifyCameraExactKeyEditing();
        VerifyDirectorCameraCutTransport();
        foreach (string kind in new[] { "curve", "recorded", "arc", "trimmed", "cut", "follow-transition" })
            VerifyCameraPunchIn(kind);
        foreach (var kind in new[] { CameraKeyframeKind.OrbitLeft, CameraKeyframeKind.OrbitRight,
                     CameraKeyframeKind.OrbitUp, CameraKeyframeKind.OrbitDown })
            VerifyCameraPunchIn(kind.ToString());
        VerifyCameraPunchIn("trimmed-orbit");
        VerifyRecordedCameraTurns();
        VerifyCameraFollowReads();
        VerifyDenseCameraFollowCost();
        foreach (bool director in new[] { false, true })
        foreach (bool wasFree in new[] { false, true })
        {
            var camera = new Camera();
            using var editor = Create(camera);
            bool passed = true;
            editor.CameraTimeline.Keyframes.AddRange([
                new() { Id = "first", Time = 0, Position = new(1, 2, 3), LookAt = new(1, 2, 5), Fov = .7f, Distance = 2 },
                new() { Id = "last", Time = 1, Position = new(2, 2, 3), LookAt = new(2, 2, 5), Fov = .7f, Distance = 2 }
            ]);
            camera.SetFreeCameraEnabled(wasFree);
            if (director) editor.PlayDirector();
            else editor.PlayCamera();
            if (camera.IsFreeCameraEnabled || camera.Last == null) Fail("timeline did not acquire camera");
            editor.Update(.25f);
            float cursor = director ? editor.DirectorCurrentTime : editor.CameraState.CurrentTime;
            var before = camera.Last?.Position;
            editor.PausePlayback();
            if (!editor.IsPlaybackPaused || camera.IsFreeCameraEnabled || camera.Last?.Position != before)
                Fail("plain pause did not hold the playback frame");
            editor.PausePlaybackAndResetAnimations();
            if (!editor.IsPlaybackPaused || camera.IsFreeCameraEnabled != wasFree ||
                camera.Last?.Position != (wasFree ? before : null))
                Fail("pause/reset left the camera held by playback");
            if (Math.Abs((director ? editor.DirectorCurrentTime : editor.CameraState.CurrentTime) - cursor) > .00001f)
                Fail("pause/reset moved the playhead");
            editor.PlayDirector(); // The transport play button resumes the paused transport.
            editor.Update(.2f);
            if (editor.IsPlaybackPaused || camera.IsFreeCameraEnabled || !(camera.Last?.Position.X > before?.X))
                Fail("resume did not reacquire the timeline camera");
            editor.Update(.9f);
            if (editor.IsCameraPlaying || editor.IsDirectorPlaying || camera.IsFreeCameraEnabled != wasFree ||
                !wasFree && camera.Last != null)
                Fail("playback completion did not restore camera ownership");
            if (passed) Console.WriteLine($"PASS camera reset, resume, and completion director={director} wasFree={wasFree}");

            void Fail(string message)
            {
                passed = false;
                Environment.ExitCode = 1;
                Console.WriteLine($"FAIL director={director} wasFree={wasFree}: {message}");
            }
        }

        foreach (bool syncCamera in new[] { false, true })
        {
            var camera = new Camera();
            using var recording = Create(camera, new RecordingRoot());
            recording.AddActorWorkspaceEntry(new() { ObjectIndex = 4, GameObjectId = 900, Name = "recording actor" });
            recording.SyncCameraWithActorRecording = syncCamera;
            recording.SyncActorAnimationWithActorRecording = false;
            recording.SyncActorGazeWithActorRecording = false;
            camera.SetFreeCameraEnabled(true);
            recording.StartActorWorkspaceRecord();
            bool recordersStarted = recording.IsActorWorkspaceRecording && recording.IsCameraRecording == syncCamera;
            camera.MoveOnUpdate = true;
            recording.Update(.25f);
            recording.StopActorWorkspaceRecord();
            if (!recordersStarted || !camera.IsFreeCameraEnabled || camera.Last?.Position.X != 1 ||
                syncCamera && recording.CameraTimeline.Keyframes.LastOrDefault()?.Position.X != camera.Last?.Position.X)
            {
                Console.WriteLine($"FAIL record all actors released independent FreeCam or missed its camera sample, sync={syncCamera}");
                Environment.ExitCode = 1;
            }
            else Console.WriteLine($"PASS record all actors preserves independent FreeCam, sync={syncCamera}");
        }
    }

    private static void VerifyReleaseAcrossTransports()
    {
        foreach (string path in new[] { "camera-muted", "director-release", "actor-root-end", "actor-root-stop" })
        {
            var backend = new Camera();
            using var editor = Create(backend, new RecordingRoot());
            var first = Pose(1, .7f, 2);
            var last = Pose(2, .7f, 2);
            last.Time = 1;
            editor.CameraTimeline.Keyframes.AddRange([first, last]);
            if (path.StartsWith("actor-root", StringComparison.Ordinal))
            {
                editor.SyncCameraWithActorPlayback = true;
                editor.AddActorWorkspaceEntry(new() { ObjectIndex = 90, GameObjectId = 90, Name = "Actor" });
                editor.ActorTimeline.Keyframes.AddRange([
                    new() { Position = Vector3.Zero },
                    new() { Time = 1, Position = Vector3.UnitX }
                ]);
                editor.PlayActor();
            }
            else if (path == "director-release") editor.PlayDirector();
            else editor.PlayCamera();
            editor.Update(.2f);
            bool acquired = backend.Last != null;
            switch (path)
            {
                case "camera-muted":
                    editor.SetCameraTrackEnabled("camera", false);
                    break;
                case "director-release":
                    editor.ReleaseCameraControl();
                    editor.Update(.25f);
                    break;
                case "actor-root-stop":
                    editor.StopActorPlayback();
                    break;
                default:
                    editor.Update(.85f);
                    break;
            }
            bool released = backend.Last == null && !backend.IsFreeCameraEnabled;
            bool directorContinued = path != "director-release" || editor.IsDirectorPlaying;
            if (path == "director-release")
            {
                editor.StopDirectorPlayback();
                editor.SetDirectorCurrentTime(0, evaluate: false);
                editor.PlayDirector();
                directorContinued &= backend.Last != null;
            }
            bool pass = acquired && released && directorContinued;
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera release [{path}] acquired={acquired} released={released} directorContinued={directorContinued}");
            if (!pass) Environment.ExitCode = 1;
        }
    }

    private static void VerifyCameraStopSample(bool punchIn)
    {
        var camera = new Camera();
        using var editor = Create(camera);
        camera.TryApply(Pose(1, .6f, 2));
        if (punchIn)
        {
            var prefix = Pose(-5, .52f, 2);
            prefix.Time = 0;
            editor.CameraTimeline.Keyframes.Add(prefix);
            editor.SetDirectorCurrentTime(.5f, evaluate: false);
            editor.StartCameraRecordFromDirectorCurrentTime();
        }
        else
        {
            editor.StartCameraRecord();
            camera.TryApply(Pose(2, .7f, 3));
            editor.Update(.125f);
        }
        var track = editor.CameraTimeline;
        var last = track.Keyframes[^1];
        string lastId = last.Id;
        float lastTime = last.Time;
        int before = track.Keyframes.Count;
        CameraKeyframe latest = Pose(3, .85f, 4);
        camera.TryApply(latest);
        editor.StopCameraRecord();
        var final = track.Keyframes[^1];
        bool saved = track.Keyframes.Count == before && final.Id == lastId && final.Time == lastTime &&
            final.Interpolation == last.Interpolation && final.Position == latest.Position && final.LookAt == latest.LookAt &&
            track.FovKeyframes[^1] is { } fov && fov.Time == lastTime && fov.Fov == latest.Fov &&
            track.DistanceKeyframes[^1] is { } distance && distance.Time == lastTime && distance.Distance == latest.Distance;
        editor.SetCameraCurrentTime(lastTime, evaluate: true);
        bool preview = camera.Last is { } previewed && previewed.Position == latest.Position &&
            previewed.LookAt == latest.LookAt && previewed.Fov == latest.Fov && previewed.Distance == latest.Distance;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-camera-final-{Guid.NewGuid():N}.gcam");
        bool reopened;
        try
        {
            TimelineIo.SaveCamera(path, track);
            var restored = TimelineIo.LoadCamera(path);
            var end = TimelineMath.Sample(restored, lastTime);
            reopened = restored.Keyframes.Count == before && restored.Keyframes[^1].Id == lastId &&
                end.Position == latest.Position && end.LookAt == latest.LookAt &&
                end.Fov == latest.Fov && end.Distance == latest.Distance &&
                (!punchIn || end.Interpolation == KeyframeInterpolationMode.Cut);
        }
        finally { File.Delete(path); }
        bool pass = saved && preview && reopened;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera final sample at existing timestamp punchIn={punchIn}: captured={saved}, preview={preview}, reopened={reopened}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyCameraCaptureRejectsInvalidPose()
    {
        var camera = new Camera();
        using var editor = Create(camera);
        var original = Pose(9, .8f, 3);
        editor.CameraTimeline.Keyframes.Add(original);
        camera.TryApply(Pose(float.NaN, .8f, 3));
        editor.StartCameraRecord();
        bool invalidStart = !editor.IsCameraRecording && editor.CameraTimeline.Keyframes.Single() == original &&
            editor.CameraRecordingStartFailed;
        if (editor.IsCameraRecording) editor.StopCameraRecord();

        camera.TryApply(Pose(1, .6f, 2));
        editor.StartCameraRecord();
        camera.TryApply(Pose(float.NaN, .7f, 3));
        editor.Update(.125f);
        camera.ReadUnavailable = true;
        editor.Update(.125f);
        camera.ReadUnavailable = false;
        camera.TryApply(Pose(3, .8f, 4));
        editor.Update(.125f);
        camera.ReadUnavailable = true;
        editor.StopCameraRecord();
        var keys = editor.CameraTimeline.Keyframes;
        bool interval = keys.Select(key => key.Time).SequenceEqual([0, .375f]) && keys[^1].Position.X == 3 &&
            editor.CameraTimeline.FovKeyframes.Count == 2 && editor.CameraTimeline.DistanceKeyframes.Count == 2;
        bool reported = !editor.CameraRecordingStartFailed && editor.CameraRecordingMissedFrames == 2 &&
            editor.CameraRecordingFinalReadFailed;
        bool pass = invalidStart && interval && reported;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera capture rejects invalid pose and retains elapsed time: start={invalidStart}, valid interval={interval}, missed={editor.CameraRecordingMissedFrames}, final read failed={editor.CameraRecordingFinalReadFailed}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static CameraKeyframe Pose(float x, float fov, float distance) =>
        new() { Position = new(x, 2, 3), LookAt = new(x + 1, 2, 5), Fov = fov, Distance = distance };

    private static void VerifyRecordAtSceneEnd()
    {
        foreach (bool keepOffset in new[] { false, true })
        foreach (bool completed in new[] { false, true })
        {
            var camera = new Camera();
            using var controller = Create(camera);
            controller.CameraPlaybackSpeed = 1.5f;
            controller.CameraRecordPreserveDirectorOffset = keepOffset;
            controller.CameraTimeline.Keyframes.AddRange([
                new() { Id = "first", Time = 0, Position = new(0, 2, 3), LookAt = new(0, 2, 5), Fov = .7f, Distance = 2 },
                new() { Id = "last", Time = 3, Position = new(2, 2, 3), LookAt = new(2, 2, 5), Fov = .7f, Distance = 2 }
            ]);
            if (completed)
            {
                controller.PlayDirector();
                for (int i = 0; i < 8; i++) controller.Update(.25f);
                if (controller.IsDirectorPlaying) throw new InvalidOperationException("Scene fixture did not reach its last key.");
            }
            else controller.SetDirectorCurrentTime(2, evaluate: false);
            camera.SetFreeCameraEnabled(true);
            controller.StartCameraRecordFromDirectorCurrentTime();
            float start = controller.DirectorCurrentTime;
            camera.MoveOnUpdate = true;
            for (int i = 0; i < 60; i++) controller.Update(1f / 60);
            controller.StopCameraRecord();
            float end = controller.DirectorCurrentTime;
            var recorded = controller.CameraTimeline.Keyframes.Where(k => k.Kind == CameraKeyframeKind.Recorded).ToArray();
            float firstKey = keepOffset ? 3 : 0;
            bool samples = recorded.Length == 61 && Math.Abs(recorded[0].Time - firstKey) < .0001f &&
                Math.Abs(recorded[^1].Time - firstKey - 1.5f) < .0001f &&
                recorded[^1].Position.X == 1 && camera.IsFreeCameraEnabled;
            bool passed = Math.Abs(start - 2) < .0001f && Math.Abs(end - 3) < .0001f && samples;
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} camera record at scene end, completed={completed}, offset={keepOffset}, cursor={start:F3}->{end:F3}, samples={samples}");
            if (!passed) Environment.ExitCode = 1;
        }
    }

    private static void VerifyRecordWhileDirectorPlays()
    {
        var camera = new Camera();
        using var controller = Create(camera);
        controller.CameraTimeline.Keyframes.AddRange([
            new() { Id = "first", Time = 0, Position = new(0, 2, 3), LookAt = new(0, 2, 5), Fov = .7f, Distance = 2 },
            new() { Id = "last", Time = 2, Position = new(8, 2, 3), LookAt = new(8, 2, 5), Fov = .7f, Distance = 2 }
        ]);
        controller.ActorTimeline.Keyframes.Add(new() { Id = "root", Time = 1 });
        camera.SetFreeCameraEnabled(true);
        controller.PlayDirector();
        controller.Update(.5f);
        if (camera.IsFreeCameraEnabled || camera.Last?.Position.X != 2)
            throw new InvalidOperationException("Playback fixture did not take over the camera.");
        controller.StartCameraRecordFromDirectorCurrentTime();
        bool releasedToFreeCamera = camera.IsFreeCameraEnabled;
        bool sceneStillPlaying = controller.IsDirectorPlaying && controller.DirectorCurrentTime == .5f;
        camera.MoveOnUpdate = true;
        controller.Update(.25f);
        controller.Update(.25f);
        controller.Update(.25f);
        controller.StopCameraRecord();
        bool captureContinued = controller.DirectorCurrentTime == 1.25f &&
            controller.CameraTimeline.Keyframes[^1].Time == 1.25f &&
            controller.CameraTimeline.Keyframes[^1].Position.X == 1;
        bool passed = releasedToFreeCamera && sceneStillPlaying && captureContinued && !controller.IsDirectorPlaying;
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} camera record handoff during director playback: free={releasedToFreeCamera}, scene={sceneStillPlaying}, take={captureContinued}, sceneEnded={!controller.IsDirectorPlaying}");
        if (!passed) Environment.ExitCode = 1;
    }

    private static void VerifyRecordingPreservesAuthoredPrefix(string shape, float splice)
    {
        var camera = new Camera();
        using var editor = Create(camera);
        var timeline = editor.CameraTimeline;
        timeline.Keyframes.AddRange(Enumerable.Range(0, 4).Select(i => new CameraKeyframe
        {
            Id = $"old-{i}", Time = i, Position = new(i * 3, 2 + i * i, i % 2 == 0 ? 2 : 4),
            LookAt = new(7 + i, 3 + i, 10), Distance = 4 + i, Fov = .7f + i * .1f,
            Kind = i == 2 && shape == "orbit" ? CameraKeyframeKind.OrbitLeft :
                i == 2 && shape == "cut" ? CameraKeyframeKind.Cut : CameraKeyframeKind.Smooth,
            Interpolation = shape == "curve" ? KeyframeInterpolationMode.Curve : KeyframeInterpolationMode.Smooth
        }));
        timeline.FovKeyframes.AddRange([new() { Id = "fov-start", Time = 0, Fov = .55f },
            new() { Id = "fov-end", Time = 2, Fov = .9f }]);
        timeline.DistanceKeyframes.AddRange([new() { Id = "distance-start", Time = .2f, Distance = 4 },
            new() { Id = "distance-end", Time = 2.2f, Distance = 6 }]);
        var times = Enumerable.Range(0, (int)(splice * 60)).Select(i => i / 60f)
            .Append(MathF.BitDecrement(splice)).ToArray();
        var prior = times.Select(t => TimelineMath.Sample(timeline, t)).ToArray();
        var incoming = new CameraKeyframe
        {
            Position = new(10, 20, 30), LookAt = new(10, 22, 34), Distance = 7, Fov = 1.1f
        };
        camera.SetFreeCameraEnabled(true);
        camera.TryApply(incoming);
        editor.SetDirectorCurrentTime(splice, evaluate: false);
        editor.StartCameraRecordFromDirectorCurrentTime();
        camera.TryApply(new CameraKeyframe { Position = incoming.Position, LookAt = incoming.LookAt,
            Distance = incoming.Distance, Fov = incoming.Fov });
        editor.Update(1f / 60);
        editor.StopCameraRecord();
        var fromTake = TimelineMath.Sample(timeline, splice);
        var now = times.Select(t => TimelineMath.Sample(timeline, t)).ToArray();
        float posError = prior.Zip(now, (a, b) => Vector3.Distance(a.Position, b.Position)).Max();
        float aimError = prior.Zip(now, (a, b) => Vector3.Distance(a.LookAt, b.LookAt)).Max();
        float fovError = prior.Zip(now, (a, b) => MathF.Abs(a.Fov - b.Fov)).Max();
        float distanceError = prior.Zip(now, (a, b) => MathF.Abs(a.Distance - b.Distance)).Max();
        bool sample = fromTake.Position == incoming.Position && fromTake.LookAt == incoming.LookAt &&
            fromTake.Distance == incoming.Distance && fromTake.Fov == incoming.Fov;
        bool roundtrip;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-camera-record-splice-{Guid.NewGuid():N}.gacam");
        try
        {
            TimelineIo.SaveCamera(path, timeline);
            var loaded = TimelineIo.LoadCamera(path);
            roundtrip = times.Append(splice).All(t =>
            {
                var before = TimelineMath.Sample(timeline, t);
                var after = TimelineMath.Sample(loaded, t);
                return Vector3.Distance(before.Position, after.Position) < .0001f &&
                    Vector3.Distance(before.LookAt, after.LookAt) < .0001f &&
                    before.Fov == after.Fov && before.Distance == after.Distance;
            }) && loaded.Keyframes.Single(key => key.Time == splice).Position == incoming.Position;
        }
        finally { File.Delete(path); }
        bool pass = posError < .0001f && aimError < .0001f && fovError < .00001f && distanceError < .00001f && sample && roundtrip;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera recording prefix shape={shape} splice={splice:F1}: pos={posError:F6}, aim={aimError:F6}, fov={fovError:F6}, distance={distanceError:F6}, exactTake={sample}, roundtrip={roundtrip}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyViewportFrameEditing(int fps)
    {
        var camera = new Camera();
        using var editor = Create(camera);
        editor.CameraPlaybackSpeed = 1.5f;
        var inspection = new CameraKeyframe { Position = new(10, 20, 30), LookAt = new(10, 20, 40) };
        camera.SetFreeCameraEnabled(true);
        camera.TryApply(inspection);
        var timeline = editor.CameraTimeline;
        timeline.Keyframes.AddRange([
            new() { Id = "from", Time = 0, Position = new(0, 2, 0), LookAt = new(0, 2, 2) },
            new() { Id = "turn", Time = 1, Position = new(2, 2, 0), LookAt = new(2, 2, 2),
                Interpolation = KeyframeInterpolationMode.Curve },
            new() { Id = "next-shot", Time = 2, Position = new(5, 2, 5), LookAt = new(5, 2, 7),
                Kind = CameraKeyframeKind.Cut }
        ]);
        timeline.FovKeyframes.Add(new() { Id = "fov", Time = .6f, Fov = .8f });
        editor.SetDirectorCurrentTime(.201f, evaluate: false);
        float expected = (MathF.Floor(.201f * fps) + 1) / fps * 1.5f;
        bool step = editor.StepViewportCameraFrame(fps, 1) &&
            MathF.Abs(editor.CameraState.CurrentTime - expected) < .0001f;
        var sampled = editor.ReadViewportCameraKey(out bool authored) ??
            throw new InvalidOperationException("Viewport cursor did not provide an intermediate camera pose.");
        bool pathSample = !authored && Vector3.Distance(sampled.Position, TimelineMath.SampleCameraMotion(timeline, expected).Position) < .0001f;
        bool noClickKey = !editor.TryEditViewportCameraKey(sampled, Vector3.Zero, Quaternion.Identity, true, insertAtCursor: true) &&
            timeline.Keyframes.Count == 3;
        var shift = new Vector3(.3f, -.15f, .2f);
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .2f);
        bool dragged = editor.TryEditViewportCameraKey(sampled, shift, turn, true, insertAtCursor: true) &&
            editor.TryEditViewportCameraKey(sampled, shift * 2, turn, false, insertAtCursor: true);
        var final = timeline.Keyframes.Single(key => key.Id == sampled.Id);
        bool sameKey = timeline.Keyframes.Count == 4 && timeline.Keyframes[1].Id == final.Id &&
            editor.CameraState.SelectedKeyframeId == final.Id &&
            Vector3.Distance(final.Position, sampled.Position + shift * 2) < .0001f &&
            Vector3.Distance(final.LookAt - final.Position, Vector3.Transform(sampled.LookAt - sampled.Position, turn)) < .0001f;
        bool played = Vector3.Distance(TimelineMath.SampleCameraMotion(timeline, expected).Position, final.Position) < .0001f;
        editor.UndoTimelineEdit();
        bool undone = timeline.Keyframes.Select(key => key.Id).SequenceEqual(["from", "turn", "next-shot"]);
        editor.RedoTimelineEdit();
        bool redone = timeline.Keyframes.Count == 4 && timeline.Keyframes[1].Id == final.Id &&
            timeline.FovKeyframes.Single().Id == "fov";
        bool keepView = camera.IsFreeCameraEnabled && ReferenceEquals(camera.Last, inspection);

        editor.SetCameraCurrentTime(1.5f, evaluate: false);
        var cut = editor.ReadViewportCameraKey(out authored);
        bool cutPreserved = !authored && cut is { Interpolation: KeyframeInterpolationMode.Cut } &&
            editor.TryEditViewportCameraKey(cut, shift, Quaternion.Identity, true, insertAtCursor: true) &&
            TimelineMath.SampleCameraMotion(timeline, 1.49f).Position == new Vector3(2, 2, 0) &&
            timeline.Keyframes[^1].Kind == CameraKeyframeKind.Cut;
        bool pass = step && pathSample && noClickKey && dragged && sameKey && played && undone && redone && keepView && cutPreserved;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera viewport {fps}fps: step={step}, pathSample={pathSample}, noClickKey={noClickKey}, singleKey={sameKey}, played={played}, undo={undone}, redo={redone}, inspectionUnchanged={keepView}, hardCuts={cutPreserved}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyViewportCameraStepAtCut()
    {
        var camera = new Camera();
        using var controller = Create(camera);
        controller.CameraPlaybackSpeed = 1.3f;
        const float end = 3.75f;
        var guard = new CameraKeyframe { Id = "guard", Time = MathF.BitDecrement(end), Position = Vector3.UnitX, LookAt = Vector3.UnitX + Vector3.UnitZ };
        var cut = new CameraKeyframe { Id = "cut", Time = end, Position = Vector3.UnitY, LookAt = Vector3.UnitY + Vector3.UnitZ, Kind = CameraKeyframeKind.Cut };
        controller.CameraTimeline.Keyframes.AddRange([new() { Id = "first", Time = 0, LookAt = Vector3.UnitZ }, guard, cut]);
        camera.SetFreeCameraEnabled(true);
        camera.TryApply(new() { Position = new(10, 20, 30), LookAt = new(10, 20, 40) });
        var inspection = camera.Last;
        controller.SelectCameraKeyframe(1, preview: false);
        bool stepped = controller.StepViewportCameraFrame(60, 1);
        var active = controller.ReadViewportCameraKey(out bool authored);
        bool exact = authored && ReferenceEquals(active, cut) && controller.CameraState.CurrentTime == end;
        bool edited = exact && controller.TryEditViewportCameraKey(active!, Vector3.UnitZ, Quaternion.Identity, true);
        bool onlyCut = controller.CameraTimeline.Keyframes[1].Position == Vector3.UnitX &&
            controller.CameraTimeline.Keyframes[2].Position == Vector3.UnitY + Vector3.UnitZ;
        bool pass = stepped && exact && edited && onlyCut && ReferenceEquals(camera.Last, inspection) &&
            !controller.StepViewportCameraFrame(60, 1);
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera frame stepping onto cut: stepped={stepped}, picked={active?.Id}, onlyCut={onlyCut}, inspectionUnchanged={ReferenceEquals(camera.Last, inspection)}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyCameraExactKeyEditing()
    {
        var output = new Camera();
        var dof = new RecordingDof();
        using var controller = Create(output, dof: dof);
        controller.CameraPlaybackSpeed = 1.3f;
        controller.LiveCameraMonitor = false;
        const float cutTime = 3.75f;
        float guardTime = MathF.BitDecrement(cutTime);
        var track = controller.CameraTimeline;
        var guard = Pose(1, .4f, 2);
        guard.Id = "motion-guard";
        guard.Time = guardTime;
        var cut = Pose(9, .4f, 2);
        cut.Id = "motion-cut";
        cut.Time = cutTime;
        cut.Kind = CameraKeyframeKind.Cut;
        cut.Interpolation = KeyframeInterpolationMode.Cut;
        track.Keyframes.AddRange([guard, cut]);
        track.FovKeyframes.AddRange([
            new() { Id = "fov-guard", Time = guardTime, Fov = .65f },
            new() { Id = "fov-cut", Time = cutTime, Fov = .9f, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        track.DistanceKeyframes.AddRange([
            new() { Id = "distance-guard", Time = guardTime, Distance = 2 },
            new() { Id = "distance-cut", Time = cutTime, Distance = 5, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        track.DofKeyframes.AddRange([
            new() { Id = "dof-guard", Time = guardTime, Enabled = true, FocusDistance = 2 },
            new() { Id = "dof-cut", Time = cutTime, Enabled = true, FocusDistance = 7, Interpolation = KeyframeInterpolationMode.Cut }
        ]);

        controller.SetCameraCurrentTime(guardTime, evaluate: true);
        bool scrub = controller.ToDirectorCameraTime(guardTime) == controller.ToDirectorCameraTime(cutTime) &&
            controller.CameraState.CurrentTime == guardTime && output.Last?.Position == guard.Position;
        controller.SelectCameraKeyframe(1, preview: true);
        var expected = TimelineMath.Sample(track, cutTime);
        TimelineController.ApplyOpticalDolly(expected, cut.Distance, 5);
        bool preview = controller.CameraState.CurrentTime == cutTime && output.Last?.Position == expected.Position &&
            output.Last?.Fov == .9f && output.Last?.Distance == 5 && dof.Last?.FocusDistance == 7;
        controller.SetCameraTrackEnabled("dof", false);
        int previews = dof.ApplyCount;
        controller.SelectCameraDofKeyframe(0, preview: true);
        bool muted = previews == dof.ApplyCount && controller.DirectorCurrentTime == controller.ToDirectorCameraTime(guardTime) &&
            controller.CameraDofState.CurrentTime == guardTime;

        controller.SelectCameraKeyframe(1, preview: false);
        controller.ManualCameraFrame.Position = new(11, 2, 3);
        controller.OverwriteCameraKeyframeAtCurrentTime();
        bool motion = track.Keyframes[0] == guard && track.Keyframes[0].Time == guardTime &&
            track.Keyframes[1].Id == "motion-cut" && track.Keyframes[1].Position.X == 11;
        controller.SelectCameraFovKeyframe(1, preview: false);
        controller.ManualCameraFrame.Fov = .99f;
        controller.OverwriteCameraFovKeyframeAtCurrentTime();
        bool fov = track.FovKeyframes[0].Time == guardTime && track.FovKeyframes[0].Fov == .65f &&
            track.FovKeyframes[1].Time == cutTime && track.FovKeyframes[1].Fov == .99f;
        controller.SelectCameraDistanceKeyframe(1, preview: false);
        controller.ManualCameraFrame.Distance = 8;
        controller.OverwriteCameraDistanceKeyframeAtCurrentTime();
        bool distance = track.DistanceKeyframes[0].Time == guardTime && track.DistanceKeyframes[0].Distance == 2 &&
            track.DistanceKeyframes[1].Time == cutTime && track.DistanceKeyframes[1].Distance == 8;
        controller.SelectCameraDofKeyframe(1, preview: false);
        controller.ManualCameraDofFrame.FocusDistance = 12;
        controller.OverwriteCameraDofKeyframeAtCurrentTime();
        bool depth = track.DofKeyframes[0].Time == guardTime && track.DofKeyframes[0].FocusDistance == 2 &&
            track.DofKeyframes[1].Time == cutTime && track.DofKeyframes[1].FocusDistance == 12;
        output.SetFreeCameraEnabled(true);
        var inspection = Pose(99, .5f, 3);
        output.TryApply(inspection);
        controller.SelectCameraKeyframe(0, preview: true);
        bool free = output.IsFreeCameraEnabled && ReferenceEquals(output.Last, inspection);
        bool pass = scrub && preview && muted && motion && fov && distance && depth && free;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} exact camera cut editing: scrub={scrub}, preview optics={preview}, mute={muted}, motion={motion}, fov={fov}, distance={distance}, depth={depth}, free camera={free}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyDirectorCameraCutTransport()
    {
        var output = new Camera();
        var dof = new RecordingDof();
        using var director = Create(output, dof: dof);
        director.CameraPlaybackSpeed = 1.3f;
        const float cutTime = 3.75f;
        float guardTime = MathF.BitDecrement(cutTime);
        var track = director.CameraTimeline;
        track.Keyframes.AddRange([Key(0, 0), Key(2, guardTime), Key(9, cutTime), Key(10, 5)]);
        track.FovKeyframes.AddRange([
            new() { Time = guardTime, Fov = .5f },
            new() { Time = cutTime, Fov = .9f, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        track.DofKeyframes.AddRange([
            new() { Time = guardTime, Enabled = true, FocusDistance = 3 },
            new() { Time = cutTime, Enabled = true, FocusDistance = 8, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        bool guard = StartsAt(1, guardTime, 2, .5f, 3);
        bool cut = StartsAt(2, cutTime, 9, .9f, 8);

        const float lastTime = 41f / 60;
        float lastGuardTime = MathF.BitDecrement(lastTime);
        track.Keyframes.Clear();
        track.Keyframes.AddRange([Key(0, 0), Key(3, lastGuardTime), Key(12, lastTime)]);
        track.FovKeyframes.Clear();
        track.FovKeyframes.AddRange([
            new() { Time = lastGuardTime, Fov = .5f },
            new() { Time = lastTime, Fov = .95f, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        track.DofKeyframes.Clear();
        track.DofKeyframes.AddRange([
            new() { Time = lastGuardTime, Enabled = true, FocusDistance = 3 },
            new() { Time = lastTime, Enabled = true, FocusDistance = 9, Interpolation = KeyframeInterpolationMode.Cut }
        ]);
        director.SetDirectorCurrentTime(0, evaluate: false);
        director.PlayDirector();
        director.Update(director.DirectorDuration + .01f);
        bool terminal = !director.IsDirectorPlaying && director.CameraState.CurrentTime == lastTime &&
            output.LastApplied?.Position.X == 12 && output.LastApplied.Fov == .95f && dof.Last?.FocusDistance == 9;
        bool pass = guard && cut && terminal;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} director camera cut transport: guard={guard}, cut={cut}, terminal={terminal}, last={director.CameraState.CurrentTime:R}");
        if (!pass) Environment.ExitCode = 1;

        bool StartsAt(int index, float time, float x, float fov, float depth)
        {
            director.SelectCameraKeyframe(index, preview: false);
            director.PlayDirector();
            bool started = director.CameraState.CurrentTime == time &&
                output.Last?.Position.X == x && output.Last.Fov == fov && dof.Last?.FocusDistance == depth;
            director.StopDirectorPlayback();
            return started;
        }

        static CameraKeyframe Key(float x, float time)
        {
            var key = Pose(x, .7f, 2);
            key.Id = $"cut-transport-{x}";
            key.Time = time;
            if (x == 9 || x == 12)
                key.Interpolation = KeyframeInterpolationMode.Cut;
            return key;
        }
    }

    private static void VerifyCameraPunchIn(string kind)
    {
        var output = new Camera();
        using var editor = Create(output, new RecordingRoot());
        var track = editor.CameraTimeline;
        var a = AddRoot(71, 11);
        var b = AddRoot(72, -16);
        bool followTransition = kind == "follow-transition";
        bool trimmedOrbit = kind == "trimmed-orbit";
        bool orbit = Enum.TryParse<CameraKeyframeKind>(kind, out var orbitKind) || trimmedOrbit;
        if (trimmedOrbit) orbitKind = CameraKeyframeKind.OrbitRight;
        bool useArc = kind == "arc" || followTransition || orbit;
        track.Keyframes.AddRange(new[] { 0f, 1, 5, 8, 15 }.Select((x, i) =>
        {
            Vector3 position = new(x, i % 2, i * .3f);
            return new CameraKeyframe
            {
                Id = $"camera-{i}", Time = i, Position = position, LookAt = position + new Vector3(.2f * i, .4f, 2),
                Kind = i == 2 ? orbit ? orbitKind : kind == "recorded" ? CameraKeyframeKind.Recorded : CameraKeyframeKind.Smooth :
                    CameraKeyframeKind.Smooth,
                Interpolation = i == 2 && kind == "cut" ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Curve,
                ArcOffsetHorizontal = i == 2 && useArc ? 1.2f : 0,
                ArcOffsetVertical = i == 2 && useArc ? 1.7f : 0,
                FollowActorRoot = followTransition,
                FollowActorBinding = !followTransition ? null : i <= 1 ? a : b,
                Fov = .6f + i * .02f, Distance = 2 + i * .1f
            };
        }));
        if (kind == "trimmed" || trimmedOrbit)
        {
            var boundary = TimelineMath.SampleCameraRecordingBoundary(track, 1.8f);
            boundary.Id = "camera-2";
            if (trimmedOrbit) boundary.Position += Vector3.UnitX * 2;
            track.Keyframes[2] = boundary;
        }
        track.FovKeyframes.Add(new() { Id = "lens", Time = .7f, Fov = .8f });
        const float time = 1.4f;
        var before = Samples(track);
        var worldBefore = Enumerable.Range(0, 241).Select(i => editor.SampleCameraRoutePosition(i / 60f)).ToArray();
        editor.SetCameraCurrentTime(time, evaluate: false);
        var original = editor.ReadViewportCameraKey(out var authored) ?? throw new InvalidOperationException("Missing camera punch-in pose.");
        var firstTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .5f);
        var lastTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        var translation = kind == "cut" ? Vector3.UnitX * 3 : Vector3.Zero;
        bool empty = !editor.TryEditViewportCameraKey(original, Vector3.Zero, Quaternion.Identity, true, insertAtCursor: true);
        bool edited = !authored && editor.TryEditViewportCameraKey(original, translation, firstTurn, true, insertAtCursor: true) &&
            editor.TryEditViewportCameraKey(original, translation, lastTurn, false, insertAtCursor: true);
        var inserted = track.Keyframes.Find(key => key.Id == original.Id);
        var direction = Vector3.Transform(original.LookAt - original.Position, lastTurn);
        bool key = inserted?.Time == time && track.Keyframes.Count == 6 && inserted.Position == original.Position + translation &&
            Vector3.Distance(inserted.LookAt - inserted.Position, direction) < .00001f;
        var after = Samples(track);
        bool follow = !followTransition ||
            track.Keyframes.Select(frame => frame.FollowActorBinding?.GameObjectId).SequenceEqual(new ulong?[] { 71, 71, null, 72, 72, 72 }) &&
            Enumerable.Range(0, 241).All(i => Vector3.Distance(worldBefore[i], editor.SampleCameraRoutePosition(i / 60f)) < .00001f);
        if (followTransition)
        {
            const float recordFrom = 1.25f;
            var prefix = new CameraTimeline
            {
                Keyframes = track.Keyframes.Take(2).Append(TimelineMath.SampleCameraRecordingBoundary(track, recordFrom)).ToList()
            };
            follow &= Enumerable.Range(61, 13).All(i =>
                Vector3.Distance(TimelineMath.SampleCameraMotion(prefix, i / 60f).Position, after[i].Position) < .00001f);
        }
        float maxPosition = 0, maxOutsideAim = 0;
        for (int i = 0; i < before.Length; i++)
        {
            float at = i / 60f;
            var expected = before[i].Position + (kind == "cut" && at >= time && at < 2 ? translation : Vector3.Zero);
            maxPosition = Math.Max(maxPosition, Vector3.Distance(after[i].Position, expected));
            if (at <= 1 || at >= track.Keyframes[3].Time)
                maxOutsideAim = Math.Max(maxOutsideAim, Vector3.Distance(after[i].LookAt, before[i].LookAt));
        }
        editor.UndoTimelineEdit();
        bool undo = track.Keyframes.Count == 5 && Samples(track).SequenceEqual(before);
        editor.RedoTimelineEdit();
        bool redo = track.Keyframes.Count == 6 && track.FovKeyframes.Single().Id == "lens" && Samples(track).SequenceEqual(after);
        string path = Path.Combine(Path.GetTempPath(), $"aaa-camera-punch-{Guid.NewGuid():N}.gcam");
        bool saved;
        try
        {
            TimelineIo.SaveCamera(path, track);
            saved = Samples(TimelineIo.LoadCamera(path)).SequenceEqual(after);
        }
        finally { File.Delete(path); }
        if (trimmedOrbit)
        {
            float exact = track.Keyframes[3].Time;
            var atBoundary = TimelineMath.SampleCameraMotion(track, exact);
            var beforeBoundary = TimelineMath.SampleCameraMotion(track, MathF.BitDecrement(exact));
            key &= Vector3.Distance(atBoundary.Position, beforeBoundary.Position) > 1.99f;
        }
        bool pass = empty && edited && key && maxPosition < .00001f && maxOutsideAim < .00001f && undo && redo && saved && follow;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera punch-in {kind}: no-op={empty}, edited={edited}, key={key}, position error={maxPosition:G7}, outside aim error={maxOutsideAim:G7}, undo={undo}, redo={redo}, saved={saved}, follow={follow}");
        if (!pass) Environment.ExitCode = 1;
        if (kind == "OrbitRight") VerifyRepeatedOrbitEdits(editor);

        static (Vector3 Position, Vector3 LookAt)[] Samples(CameraTimeline trajectory) => Enumerable.Range(0, 241).Select(i =>
        {
            var sample = TimelineMath.SampleCameraMotion(trajectory, i / 60f);
            return (sample.Position, sample.LookAt);
        }).ToArray();

        ActorBinding AddRoot(ushort id, float x)
        {
            var actor = editor.AddActorWorkspaceEntry(new() { GameObjectId = id, ObjectIndex = id, Name = $"camera follow {id}" });
            editor.ActorTimeline.Keyframes.AddRange([
                new() { Time = 0, Position = new(x, 0, 0) },
                new() { Time = 4, Position = new(x + 4, 0, 0) }
            ]);
            editor.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            return actor.Binding;
        }
    }

    private static void VerifyRepeatedOrbitEdits(TimelineController editor)
    {
        var track = editor.CameraTimeline;
        float[] times = Enumerable.Range(0, 241).Select(i => i / 60f).ToArray();
        var before = times.Select(t => TimelineMath.SampleCameraMotion(track, t).Position).ToArray();
        const float time = 1.25f;
        const float right = 1.4f;
        editor.SetCameraCurrentTime(time, evaluate: false);
        var initial = editor.ReadViewportCameraKey(out bool authored) ??
            throw new InvalidOperationException("Missing repeated orbit sample.");
        var shift = new Vector3(.5f, -.25f, .75f);
        bool edited = !authored && editor.TryEditViewportCameraKey(initial, shift, Quaternion.Identity, true, insertAtCursor: true);
        var after = times.Select(t => TimelineMath.SampleCameraMotion(track, t).Position).ToArray();
        float error = times.Select((t, i) =>
        {
            float weight = t <= 1f || t >= right ? 0 : t < time ? (t - 1f) / (time - 1f) : (right - t) / (right - time);
            return Vector3.Distance(before[i] + weight * shift, after[i]);
        }).Max();

        var prefix = new CameraTimeline
        {
            Keyframes = track.Keyframes.Take(3).Append(TimelineMath.SampleCameraRecordingBoundary(track, 1.35f)).ToList()
        };
        bool recording = times.TakeWhile(t => t <= 1.35f).Select((t, i) =>
            Vector3.Distance(TimelineMath.SampleCameraMotion(prefix, t).Position, after[i])).Max() < .00001f;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-orbit-{Guid.NewGuid():N}.gaaa");
        bool saved;
        try
        {
            editor.SceneProjectPath = path;
            editor.SaveSceneProject();
            var restored = TimelineIo.LoadSceneProject(path).Camera;
            saved = times.Select(t => TimelineMath.SampleCameraMotion(restored, t).Position).SequenceEqual(after);
        }
        finally { File.Delete(path); }
        bool pass = edited && error < .00001f && recording && saved;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} repeated orbit edit: edited={edited}, position error={error:G7}, recording prefix={recording}, scene={saved}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyRecordingFrameworkGap()
    {
        const float delay = 1.5f;
        var camera = new Camera();
        var dof = new RecordingDof();
        using var standalone = Create(camera, dof: dof);
        standalone.SyncCameraDofWithRecording = true;
        standalone.StartCameraRecord();
        camera.TryApply(Pose(1, .7f, 2));
        standalone.Update(.25f);
        int inputBeforeDelay = camera.FreeCameraUpdates;
        camera.ReadUnavailable = true;
        standalone.Update(delay);
        bool inputSkipped = camera.FreeCameraUpdates == inputBeforeDelay;
        camera.ReadUnavailable = false;
        camera.TryApply(Pose(3, 1.1f, 5));
        dof.FixtureFocusDistance = 19;
        standalone.Update(.25f);
        standalone.StopCameraRecord();
        var track = standalone.CameraTimeline;
        bool alone = standalone.DirectorCurrentTime == 2 &&
            track.Keyframes.Select(key => key.Time).SequenceEqual([0f, .25f, 2f]) &&
            track.Keyframes[^1].Position.X == 3 && track.FovKeyframes[^1].Time == 2 &&
            track.DistanceKeyframes[^1].Time == 2 && track.DofKeyframes[^1].Time == 2 &&
            standalone.CameraRecordingMissedFrames == 1 && track.DofKeyframes[^1].FocusDistance == 19 &&
            standalone.CameraRecordingFrameworkGaps == 1 && standalone.CameraRecordingLongestFrameworkGap == delay;
        int idle = camera.FreeCameraUpdates;
        standalone.Update(delay);
        standalone.Update(float.PositiveInfinity);
        bool idleSkipped = camera.FreeCameraUpdates == idle;

        var coupledCamera = new Camera();
        var root = new RecordingRoot();
        using var workspace = Create(coupledCamera, root);
        workspace.SyncCameraWithActorRecording = true;
        workspace.SyncActorAnimationWithActorRecording = false;
        workspace.SyncActorGazeWithActorRecording = false;
        workspace.ActorRootPlaybackSpeed = 1.25f;
        workspace.CameraPlaybackSpeed = .75f;
        var a = workspace.AddActorWorkspaceEntry(new() { ObjectIndex = 90, GameObjectId = 90, Name = "A" });
        var b = workspace.AddActorWorkspaceEntry(new() { ObjectIndex = 91, GameObjectId = 91, Name = "B" });
        workspace.StartActorWorkspaceRecord();
        root.Position = Vector3.UnitX;
        coupledCamera.TryApply(Pose(1, .7f, 2));
        workspace.Update(.25f);
        root.Position = Vector3.UnitX * 7;
        coupledCamera.TryApply(Pose(7, .9f, 3));
        workspace.Update(delay);
        workspace.StopActorWorkspaceRecord();
        float rootEnd = 1.75f * 1.25f;
        bool grouped = workspace.DirectorCurrentTime == 1.75f &&
            a.RootTimeline.Keyframes[^1].Time == rootEnd && b.RootTimeline.Keyframes[^1].Time == rootEnd &&
            a.RootTimeline.Keyframes[^1].Position.X == 7 && b.RootTimeline.Keyframes[^1].Position.X == 7 &&
            workspace.CameraTimeline.Keyframes.Select(key => key.Time).SequenceEqual([0f, .25f * .75f, 1.75f * .75f]);

        var punchCamera = new Camera();
        using var punch = Create(punchCamera, new RecordingRoot());
        var actor = punch.AddActorWorkspaceEntry(new() { ObjectIndex = 92, GameObjectId = 92, Name = "Guide" });
        punch.ActorTimeline.Keyframes.AddRange([
            new() { Id = "root-start", Position = Vector3.Zero },
            new() { Id = "root-end", Time = 5, Position = new(5, 0, 0) }
        ]);
        punch.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        punch.SetDirectorCurrentTime(.5f, evaluate: false);
        punch.StartCameraRecordFromDirectorCurrentTime();
        punchCamera.TryApply(Pose(4, .8f, 3));
        punch.Update(delay);
        punch.StopCameraRecord();
        bool director = punch.IsDirectorPlaying && punch.DirectorCurrentTime == 2 &&
            punch.CameraTimeline.Keyframes.Select(key => key.Time).SequenceEqual([.5f, 2f]) &&
            actor.RootTimeline.Keyframes[^1].Id == "root-end";
        bool pass = alone && inputSkipped && idleSkipped && grouped && director;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} recording framework gap: camera/lens/dof={alone}, actor workspace={grouped}, director punch-in={director}, delayed input skipped={inputSkipped}, idle preserved={idleSkipped}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static unsafe void VerifyCameraRollRoundTrip()
    {
        var position = new Vector3(2, 3, 4);
        var forward = Vector3.Normalize(new Vector3(-.3f, .2f, -1));
        var upright = Vector3.Normalize(Vector3.Cross(Vector3.Cross(forward, Vector3.UnitY), forward));
        var expectedUp = Vector3.Transform(upright, Quaternion.CreateFromAxisAngle(forward, .7f));
        var nativeView = Matrix4x4.CreateLookAt(position, position + forward, expectedUp);
        var scene = new FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera { ViewMatrix = nativeView };
        if (!SafeCameraBackend.TryReadFrame(null, &scene, out var captured))
            throw new InvalidOperationException("Could not read the banked camera fixture.");
        bool read = SameView(captured, nativeView);
        var output = new Camera();
        output.TryApply(captured);
        using var editor = Create(output);
        editor.StartCameraRecord();
        output.TryApply(AaaCameraDriver.CopyPose(captured));
        editor.Update(.2f);
        editor.StopCameraRecord();
        bool recorded = editor.CameraTimeline.Keyframes.Count == 2 && editor.CameraTimeline.Keyframes.All(frame => SameView(frame, nativeView));
        string path = Path.Combine(Path.GetTempPath(), $"aaa-camera-roll-{Guid.NewGuid():N}.gacam");
        bool reopened;
        try
        {
            TimelineIo.SaveCamera(path, editor.CameraTimeline);
            var saved = TimelineIo.LoadCamera(path);
            reopened = SameView(TimelineMath.Sample(saved, .1f), nativeView);
        }
        finally { File.Delete(path); }

        editor.SetDirectorCurrentTime(0, evaluate: false);
        editor.PlayDirector();
        editor.Update(.1f);
        bool playback = output.Last is { } displayed && SameView(displayed, nativeView);
        editor.StopDirectorPlayback();
        var key = editor.CameraTimeline.Keyframes[0];
        var axial = Quaternion.CreateFromAxisAngle(forward, .4f);
        var movedView = Matrix4x4.CreateLookAt(position, position + forward, Vector3.Transform(expectedUp, axial));
        bool edited = editor.TryEditViewportCameraKey(key, Vector3.Zero, axial, beginEdit: true) &&
            SameView(editor.CameraTimeline.Keyframes[0], movedView);
        editor.UndoTimelineEdit();
        bool undo = SameView(editor.CameraTimeline.Keyframes[0], nativeView);

        var first = AaaCameraDriver.CopyPose(captured);
        first.Time = 0;
        first.Roll = MathF.PI - .1f;
        var last = AaaCameraDriver.CopyPose(captured);
        last.Time = 1;
        last.Roll = -MathF.PI + .1f;
        var wrapping = new CameraTimeline { Keyframes = [first, last] };
        var upsideDown = Matrix4x4.CreateLookAt(position, position + forward, -upright);
        bool shortest = SameView(TimelineMath.Sample(wrapping, .5f), upsideDown);
        last.Interpolation = KeyframeInterpolationMode.Cut;
        bool cut = TimelineMath.Sample(wrapping, .99f).Roll == first.Roll && TimelineMath.Sample(wrapping, 1).Roll == last.Roll;
        bool pass = read && recorded && reopened && playback && edited && undo && shortest && cut;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera roll: rendered read={read}, capture={recorded}, reopen={reopened}, playback={playback}, axial gizmo={edited}, undo={undo}, shortest={shortest}, cut={cut}");
        if (!pass) Environment.ExitCode = 1;

        static bool SameView(CameraKeyframe key, Matrix4x4 expected)
        {
            if (!AaaCameraScene.TryBuildView(key, out var actual)) return false;
            return Vector3.Distance(new(actual.M11, actual.M21, actual.M31), new(expected.M11, expected.M21, expected.M31)) < .0001f &&
                Vector3.Distance(new(actual.M12, actual.M22, actual.M32), new(expected.M12, expected.M22, expected.M32)) < .0001f &&
                Vector3.Distance(new(actual.M13, actual.M23, actual.M33), new(expected.M13, expected.M23, expected.M33)) < .0001f;
        }
    }

    private static void VerifyRecordedCameraTurns()
    {
        var line = new CameraTimeline();
        line.Keyframes.AddRange([
            new() { Id = "back", Time = 0, LookAt = -Vector3.UnitZ, Kind = CameraKeyframeKind.Recorded },
            new() { Id = "front", Time = 1, LookAt = Vector3.UnitZ, Kind = CameraKeyframeKind.Recorded },
            new() { Id = "cut", Time = 2, LookAt = -Vector3.UnitZ, Kind = CameraKeyframeKind.Cut }
        ]);
        float worstDot = 1;
        Vector3 prior = -Vector3.UnitZ;
        for (int i = 1; i <= 120; i++)
        {
            var frame = TimelineMath.SampleCameraMotion(line, i / 120f);
            if (!AaaCameraScene.TryBuildView(frame, out var view)) { worstDot = -1; break; }
            Vector3 forward = -new Vector3(view.M13, view.M23, view.M33);
            worstDot = MathF.Min(worstDot, Vector3.Dot(forward, prior));
            prior = forward;
        }
        bool cut = TimelineMath.SampleCameraMotion(line, 1.99f).LookAt == Vector3.UnitZ &&
            TimelineMath.SampleCameraMotion(line, 2).LookAt == -Vector3.UnitZ;
        bool pass = worstDot > .999f && cut;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} recorded camera 180-degree turn: minimum adjacent view dot={worstDot:F6}, explicitCut={cut}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyCameraFollowReads()
    {
        var camera = new Camera();
        var root = new RecordingRoot();
        using var editor = Create(camera, root);
        var actor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 42, GameObjectId = 42, Name = "Follow target" });
        editor.CameraPresetsFollowActorRoot = true;
        int reads = root.ReadCount;
        editor.AddCameraMotionPreset(CameraMotionPreset.OrbitLeft, 20, 2, 30);
        int presetReads = root.ReadCount - reads;
        var keys = editor.CameraTimeline.Keyframes;
        bool followKeys = keys.Count >= 200 && keys.All(key => key.FollowActorRoot && key.FollowActorBinding?.GameObjectId == 42);
        var cache = new TimelineController.CameraFollowSampleCache();
        reads = root.ReadCount;
        bool equal = true;
        var times = Enumerable.Range(0, 901).Select(i => i / 60f).ToArray();
        var observed = times.Select(t => editor.SampleCameraRoutePosition(t, follow: cache)).ToArray();
        int drawReads = root.ReadCount - reads;
        reads = root.ReadCount;
        for (int i = 0; i < times.Length; i++) equal &= observed[i] == editor.SampleCameraRoutePosition(times[i]);
        int uncached = root.ReadCount - reads;
        root.Position = new(1, 2, 3);
        var moved = editor.SampleCameraRoutePosition(times[500], follow: new());
        bool refreshed = Vector3.Distance(observed[500] + root.Position, moved) < .0001f;
        bool pass = followKeys && presetReads <= 3 && drawReads == 1 && uncached == times.Length && equal && refreshed;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} camera following root: keys={keys.Count}, preset reads={presetReads}, viewport reads={uncached}->{drawReads}, unchanged={equal}, nextDrawRefreshes={refreshed}");
        if (!pass) Environment.ExitCode = 1;
    }

    private static void VerifyDenseCameraFollowCost()
    {
        var output = new Camera();
        using var controller = Create(output, new RecordingRoot());
        controller.CameraPlaybackSpeed = 1.5f;
        controller.ActorRootPlaybackSpeed = .75f;
        var target = controller.AddActorWorkspaceEntry(new() { GameObjectId = 42, ObjectIndex = 42, Name = "Looping actor" });
        target.LoopPlayback = true;
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Time = 0, Position = new(10, 0, 3) },
            new() { Time = .4f, Position = new(10, 1, 8), Interpolation = KeyframeInterpolationMode.Curve },
            new() { Time = .8f, Position = new(11, 1, 6), Interpolation = KeyframeInterpolationMode.Cut },
            new() { Time = 1.5f, Position = new(16, 0, 1), Interpolation = KeyframeInterpolationMode.Curve }
        ]);
        controller.ActorTimeline.AuthoredPositionOffset = new(2, 1, 5);
        for (int i = 0; i < 160; i++)
        {
            var bone = new ActorBoneTrack { Bone = new($"j_fixture_{i}", 0, ActorBoneSlot.Character) };
            bone.Keyframes.Add(new(0, new(Vector3.Zero, null, null)));
            bone.Keyframes.Add(new(1, new(Vector3.UnitX, null, null)));
            controller.ActorAnimationTimeline.BoneTracks.Add(bone);
        }
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        const int count = 3_601;
        var camera = controller.CameraTimeline;
        for (int i = 0; i < count; i++)
        {
            float t = i / 60f;
            var position = new Vector3(t, 2, 3 + MathF.Sin(t));
            camera.Keyframes.Add(new()
            {
                Time = t, Position = position, LookAt = position + new Vector3(.5f, .2f, 1.7f),
                Distance = 3, Fov = .7f, FollowActorRoot = true, FollowActorBinding = target.Binding,
                FollowRootPosition = new(13, 1, 6)
            });
        }
        camera.FovKeyframes.AddRange([new() { Time = 0, Fov = .7f }, new() { Time = 60, Fov = .9f }]);
        camera.DistanceKeyframes.AddRange([new() { Time = 0, Distance = 2 }, new() { Time = 60, Distance = 5 }]);

        var actual = new Vector3[count];
        double timeMs = 0;
        long bytes = 0;
        for (int repeat = 0; repeat < 5; repeat++)
        {
            var follow = new TimelineController.CameraFollowSampleCache();
            long startBytes = GC.GetAllocatedBytesForCurrentThread();
            long startTime = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                var key = camera.Keyframes[i];
                actual[i] = controller.SampleCameraRoutePosition(key.Time, key, follow);
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
            timeMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        }
        float max = 0;
        for (int i = 0; i < count; i++)
        {
            var key = camera.Keyframes[i];
            float local = key.Time / 1.5f * .75f;
            float display = local / .75f;
            if (display >= 2f) local = display % 2f * .75f;
            var root = TimelineMath.Sample(target.RootTimeline, local).Position;
            var delta = root - key.FollowRootPosition;
            var expected = new CameraKeyframe { Position = key.Position + delta, LookAt = key.LookAt + delta };
            TimelineController.ApplyOpticalDolly(expected, key.Distance, TimelineMath.SampleDistance(camera, key.Time));
            max = MathF.Max(max, Vector3.Distance(expected.Position, actual[i]));
        }
        bool pass = max < .00001f && bytes < 16_384;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} dense camera follow route: nodes={count}, bytes={bytes}, elapsed={timeMs:F3}ms, error={max:G7}");
        if (!pass) Environment.ExitCode = 1;
    }

    internal static TimelineController Create(Camera camera, IActorRootDriver? root = null, ICameraDofDriver? dof = null,
        IWorldDriver? world = null) =>
        new(new SwitchingCameraDriver(Stub<ICameraDriver>(), camera, Stub<IPluginLog>())
            { UseSafeCameraBackend = false, EnableExperimentalCameraHooks = true },
            root ?? Stub<IActorRootDriver>(), Stub<IActorAnimationDriver>(), Stub<IActorGazeDriver>(),
            dof ?? Stub<ICameraDofDriver>(), Stub<IActorVfxDriver>(), Path.GetTempPath(), Stub<IPluginLog>(),
            new NativeEyeDriver(Stub<IClientState>(), Stub<IGameConfig>()), worldDriver: world);

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, RootSourceProbe.NullProxy>();

    internal static void VerifyStickyDof()
    {
        var camera = new Camera();
        var dof = new RecordingDof { FixtureFocusDistance = 8 };
        using var controller = Create(camera, dof: dof);
        controller.ReadCurrentCameraDofToManual();
        controller.ManualCameraDofFrame.FocusDistance = 20;
        controller.ManualCameraDofFrame.ManualFocus = true;
        CheckFocused(controller.ApplyManualCameraDof(), "manual DoF preview applies");
        dof.FixtureFocusDistance = 80;
        CheckFocused(controller.ReadCurrentCameraDofToManual() && controller.ManualCameraDofFrame.FocusDistance == 20,
            "live readback retains authored focus while manual preview is active");
        controller.ManualCameraDofFrame.FNumber = 2;
        CheckFocused(controller.ApplyManualCameraDof() && dof.Last is { FocusDistance: 20, FNumber: 2 },
            "adjusting the aperture preserves the manual focus");
        CheckFocused(controller.ResetCameraDofToCurrentDefaults() && controller.ManualCameraDofFrame.FocusDistance == 80,
            "reset releases the manual preview");
        camera.SetFreeCameraEnabled(true);
        controller.CameraTimeline.DofKeyframes.AddRange([new() { Time = 0, FocusDistance = 10 },
            new() { Time = 1, FocusDistance = 20 }]);
        controller.PlayDirector();
        controller.Update(.1f);
        CheckFocused(camera.IsFreeCameraEnabled && camera.LastApplied == null && dof.Last?.FocusDistance > 10,
            "DoF-only playback advances with free camera still in control of motion");
        Console.WriteLine("PASS stable manual DoF preview and DoF-only playback with free camera");
    }

    internal static void VerifyDofTrackPreview()
    {
        var camera = new Camera();
        var dof = new RecordingDof { FixtureFocusDistance = 80 };
        using var controller = Create(camera, dof: dof);
        controller.UseSafeCameraBackend = true;
        controller.CameraTimeline.DofKeyframes.AddRange([
            new() { Id = "near", Time = 0, Enabled = true, ManualFocus = true, FocusDistance = 10, FNumber = 2 },
            new() { Id = "far", Time = 2, Enabled = true, ManualFocus = true, FocusDistance = 30, FNumber = 6 },
        ]);

        controller.SetDirectorCurrentTime(.5f, evaluate: true);
        CheckFocused(!controller.IsUsingExperimentalCameraBackend && camera.LastApplied == null &&
            dof.Last is { Enabled: true, ManualFocus: true, FocusDistance: 15, FNumber: 3 },
            "unified timeline scrubs native DoF with the safe camera backend");
        CheckFocused(controller.ReadCurrentCameraDofToManual() &&
            controller.ManualCameraDofFrame is { FocusDistance: 15, FNumber: 3 },
            "inspector readback keeps the previewed key sample");

        int writes = dof.ApplyCount;
        controller.SetDirectorCurrentTime(1, evaluate: false);
        CheckFocused(dof.ApplyCount == writes, "a passive cursor move leaves DoF output untouched");
        controller.SelectCameraDofKeyframe(1, preview: true);
        CheckFocused(dof.Last is { FocusDistance: 30, FNumber: 6 }, "selecting a DoF key previews its exact values");

        controller.SetDirectorCurrentTime(0, evaluate: true);
        controller.PlayDirector();
        controller.ReleaseCameraControl();
        writes = dof.ApplyCount;
        controller.Update(.1f);
        CheckFocused(dof.ApplyCount == writes, "background playback respects released camera control");
        controller.SetDirectorCurrentTime(.5f, evaluate: true);
        CheckFocused(controller.IsPlaybackPaused && dof.Last is { FocusDistance: 15 },
            "explicit scrubbing previews DoF after camera control was released");
        controller.SetCameraCurrentTime(1, evaluate: true);
        CheckFocused(dof.Last is { FocusDistance: 20 }, "the camera timeline previews DoF after release");
        controller.SetCameraDofCurrentTime(1.5f, preview: true);
        CheckFocused(dof.Last is { FocusDistance: 25 } && camera.LastApplied == null,
            "the DoF editor previews without taking over camera motion");

        controller.SetCameraTrackEnabled("dof", false);
        writes = dof.ApplyCount;
        controller.SetDirectorCurrentTime(.5f, evaluate: true);
        controller.SelectCameraDofKeyframe(0, preview: true);
        CheckFocused(dof.ApplyCount == writes, "muted DoF is not applied by scrubbing or selecting a key");
        Console.WriteLine("PASS DoF track preview with safe camera, released camera, key selection, and mute");
    }

    private static void CheckFocused(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException(scenario);
    }

    private sealed class RecordingDof : ICameraDofDriver
    {
        public string Status => "";
        public bool IsGPosing => true;
        internal int ApplyCount { get; private set; }
        internal CameraDofKeyframe? Last { get; private set; }
        internal float FixtureFocusDistance { get; set; }
        public bool TryRead(out CameraDofKeyframe frame) { frame = new() { FocusDistance = FixtureFocusDistance }; return true; }
        public bool TryApply(CameraDofKeyframe frame) { Last = frame; ApplyCount++; return true; }
        public void Reset() { }
        public void Dispose() { }
    }

    internal sealed class Camera : ICameraDriver
    {
        public bool IsAvailable => true;
        public string Status => "";
        public bool IsFreeCameraEnabled { get; private set; }
        internal CameraKeyframe? Last { get; private set; }
        internal CameraKeyframe? LastApplied { get; private set; }
        internal bool MoveOnUpdate { get; set; }
        internal bool ReadUnavailable { get; set; }
        internal int FreeCameraUpdates { get; private set; }
        internal float LastFreeCameraDelta { get; private set; }
        public bool TryRead(out CameraKeyframe frame)
        {
            frame = Last ?? new() { Position = new(0, 2, 3), LookAt = new(0, 2, 5), Fov = .7f, Distance = 2 };
            return !ReadUnavailable;
        }
        public bool TryApply(CameraKeyframe frame) { Last = LastApplied = frame; return true; }
        public bool TryPreview(CameraKeyframe frame) => TryApply(frame);
        public void SetFreeCameraEnabled(bool enabled)
        {
            if (!enabled && IsFreeCameraEnabled) StopPlayback();
            IsFreeCameraEnabled = enabled;
        }
        public void UpdateFreeCamera(float deltaSeconds)
        {
            LastFreeCameraDelta = deltaSeconds;
            FreeCameraUpdates++;
            if (!IsFreeCameraEnabled || !MoveOnUpdate) return;
            Last = new() { Position = new(1, 2, 3), LookAt = new(1, 2, 5), Fov = .7f, Distance = 2 };
        }
        public void StopPlayback() { IsFreeCameraEnabled = false; Last = null; }
    }

    internal sealed class RecordingRoot : IActorRootDriver
    {
        public string Status => "";
        public ActorBinding? CurrentBinding { get; private set; }
        internal ActorRootKeyframe? LastApplied { get; private set; }
        internal int ReadCount { get; private set; }
        internal Vector3 Position { get; set; }
        internal Action<ActorBinding, ActorRootKeyframe>? Applied { get; set; }
        public IReadOnlyList<ActorBinding> EnumerateActors() => [];
        public bool TryBindCurrentTarget() => false;
        public bool TryBindActor(ActorBinding binding) { CurrentBinding = binding; return true; }
        public bool TryRead(out ActorRootKeyframe frame) { ReadCount++; frame = new() { Position = Position }; return CurrentBinding != null; }
        public bool TryApply(ActorBinding binding, ActorRootKeyframe frame)
        {
            LastApplied = frame;
            Applied?.Invoke(binding, frame);
            return true;
        }
        public bool TryReset(ActorBinding binding) => true;
        public void ResetAll() { }
        public void ForgetSceneState() { }
    }
}
