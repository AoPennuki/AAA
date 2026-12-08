#nullable enable
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using TimelineRecorder.Recording;
using TimelineRecorder.Ui;

internal static partial class TrajectoryProbe
{
    private static readonly Vector3 Drag = new(.37f, -.14f, .22f);

    internal static void Verify()
    {
        foreach (int fps in new[] { 30, 60 })
        {
            VerifyCamera(fps);
            VerifyRoot(fps);
            VerifyFrameStepRoundoff(fps);
        }
        VerifyOverlappingRootSelection();
        VerifyRootPickAndOffsetDrag();
        VerifyDefaultTransformHandles();
        VerifyRootEditFrameStep();
        VerifyLoopRootKeyPreview();
        VerifyRootCutTransport();
        VerifyRootDragPreservesDenseBoneIndex();
        VerifyRootPunchInKeepsPath("curve");
        VerifyRootPunchInKeepsPath("bend");
        VerifyRootPunchInKeepsPath("cut");
        VerifyViewportRootUndoScope();
        VerifyViewportRootUndoPreview();
        VerifyDenseSceneSampling();
        VerifyOverlappingSceneSelection();
        VerifySceneTrajectoryDrag();
        VerifyFurnitureGroup();
        VerifyFurnitureBlueprint();
        VerifyFurnitureGroupViewportTransform();
        VerifySceneVfxLifecycle();
        VerifyNativeVfxStartPolicy();
        VerifyStaticVfxTint();
        VerifyDecimatedCutBoundaries();
        VerifyCurveToolReadCost();
        VerifyTrajectorySelection(Enumerable.Range(0, 5)
            .Select(i => new CameraKeyframe { Id = "camera" + i, Time = i }).ToArray());
        VerifyTrajectorySelection(Enumerable.Range(0, 5)
            .Select(i => new ActorRootKeyframe { Id = "root" + i, Time = i }).ToArray());
        VerifyShapeBoundaries(camera: true);
        VerifyShapeBoundaries(camera: false);
        foreach (bool camera in new[] { false, true })
        foreach (bool resample in new[] { false, true })
            VerifyUntouchedSplineIntervals(camera, resample);
        foreach (bool camera in new[] { false, true })
        foreach (bool enable in new[] { false, true })
            VerifyCurveToolScope(camera, enable);
    }

    private static void VerifyDefaultTransformHandles()
    {
        using var editor = ActorToolkitProbe.Create();
        var panel = new DirectorPropertiesPanel(editor, new PluginWindow(editor, null!), new DirectorConsoleState());
        Check(!Enabled("moveRootSceneHandles") && !Enabled("rotateRootSceneHandles") &&
            Enabled("moveObjectHandles") && Enabled("rotateObjectHandles") &&
            Enabled("moveCameraRouteNode") && Enabled("rotateCameraRouteNode"), "only root move and rotate handles default off");
        bool Enabled(string field) => (bool)typeof(DirectorPropertiesPanel)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    }

    private static void VerifyFrameStepRoundoff(int fps)
    {
        var rootDriver = new CameraHandoffProbe.RecordingRoot();
        using var editor = ActorToolkitProbe.Create(rootDriver);
        editor.CameraPlaybackSpeed = editor.ActorRootPlaybackSpeed = 1.3f;
        var actor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 74, GameObjectId = 74, Name = "frame step actor" });
        float display = 7f / fps;
        float roundTrip = display * 1.3f;
        float cameraTime = MathF.BitIncrement(roundTrip);
        float rootTime = MathF.BitDecrement(roundTrip);
        editor.CameraTimeline.Keyframes.AddRange([
            new() { Id = "start", Time = 0, LookAt = Vector3.UnitZ },
            new() { Id = "camera-key", Time = cameraTime, Position = Vector3.UnitX, LookAt = Vector3.UnitX + Vector3.UnitZ },
            new() { Id = "end", Time = 2, LookAt = Vector3.UnitZ }
        ]);
        editor.ActorTimeline.Keyframes.AddRange([
            new() { Id = "start", Time = 0 },
            new() { Id = "root-key", Time = rootTime, Position = Vector3.UnitX },
            new() { Id = "end", Time = 2 }
        ]);
        editor.CaptureCurrentEditorsToSelectedWorkspaceEntry();

        editor.SetDirectorCurrentTime(display - .5f / fps, evaluate: false);
        bool cameraPicked = editor.StepViewportCameraFrame(fps, 1) && editor.CameraState.CurrentTime == cameraTime &&
            editor.CameraState.SelectedKeyframeId == "camera-key";
        var camera = editor.ReadViewportCameraKey(out bool authored);
        bool cameraEdited = cameraPicked && authored && camera?.Id == "camera-key" &&
            editor.TryEditViewportCameraKey(camera, Vector3.UnitY, Quaternion.Identity, true) &&
            editor.CameraTimeline.Keyframes.Count == 3 && editor.CameraTimeline.Keyframes[1].Position == Vector3.One - Vector3.UnitZ;
        bool cameraMovedOn = editor.StepViewportCameraFrame(fps, 1) && editor.CameraState.CurrentTime > cameraTime &&
            editor.StepViewportCameraFrame(fps, -1) && editor.CameraState.SelectedKeyframeId == "camera-key";

        editor.SetDirectorCurrentTime(display - .5f / fps, evaluate: false);
        bool rootPicked = editor.StepViewportRootFrame(fps, 1) && editor.ViewportRootTime == rootTime &&
            editor.ActorState.SelectedKeyframeId == "root-key";
        bool rootEdited = rootPicked && editor.TryEditViewportRoot(editor.ViewportRootTime, editor.ActorState.SelectedKeyframeId,
            Vector3.UnitX + Vector3.UnitY, Quaternion.Identity, true, out var edited) && edited == "root-key" &&
            editor.ActorTimeline.Keyframes.Count == 3 && editor.ActorTimeline.Keyframes[1].Position == Vector3.UnitX + Vector3.UnitY;
        bool rootMovedOn = editor.StepViewportRootFrame(fps, 1) && editor.ViewportRootTime > rootTime &&
            editor.StepViewportRootFrame(fps, -1) && editor.ActorState.SelectedKeyframeId == "root-key";
        Check(cameraPicked && cameraEdited && cameraMovedOn && rootPicked && rootEdited && rootMovedOn,
            $"trajectory step roundoff {fps}fps for {actor.DisplayName}: camera={cameraPicked}/{cameraEdited}/{cameraMovedOn}, root={rootPicked}/{rootEdited}/{rootMovedOn}");
    }

    private static void VerifyCamera(int fps)
    {
        using var c = ActorToolkitProbe.Create();
        c.CameraPlaybackSpeed = 1.5f;
        var line = c.CameraTimeline;
        line.Keyframes.AddRange(Enumerable.Range(0, 4).Select(i => new CameraKeyframe
        {
            Id = "c" + i, Time = i * 1.5f, Position = new(i, i == 2 ? 3 : 0, 1),
            LookAt = new(i + 1, i == 2 ? 3 : 0, 3), Fov = .7f, Distance = 2,
            Kind = i == 2 ? CameraKeyframeKind.Cut : CameraKeyframeKind.Smooth,
            ArcOffsetVertical = i == 1 ? .46f : 0,
        }));
        var ids = line.Keyframes.Select(k => k.Id).ToHashSet();
        if (!c.CreateTimelineKeyGroup(ids.Select(id => "camera:" + id))) throw new InvalidOperationException("Camera group fixture unavailable.");
        var expected = Enumerable.Range(1, fps - 1).SelectMany(i => new[] { i, i + 2 * fps })
            .ToDictionary(frame => frame, frame => TimelineMath.SampleCameraMotion(line, frame * 1.5f / fps).Position);
        var added = c.ResampleViewportCamera(ids, fps);
        bool sampled = ValidSamples(added.Select(key => (key.Time, key.Position)), expected, fps);
        bool cut = line.Keyframes.Single(k => k.Id == "c2").Kind == CameraKeyframeKind.Cut;
        bool grouped = c.TimelineKeyGroups.Single().Members.Count == 4 + added.Count;
        c.UndoTimelineEdit();
        bool undone = line.Keyframes.Count == 4 && c.TimelineKeyGroups.Single().Members.Count == 4;
        c.RedoTimelineEdit();
        bool redone = line.Keyframes.Count == 4 + added.Count &&
            c.TimelineKeyGroups.Single().Members.Count == 4 + added.Count;
        var range = line.Keyframes.Where(key => key.Time <= 1.5f).ToArray();
        var pivot = range.Single(key => key.Time == .75f);
        var following = line.Keyframes.FirstOrDefault(key => key.Time > range[^1].Time);
        bool shaped = c.TryShapeViewportCamera(range, pivot, Drag, true, following) &&
            Near(line.Keyframes.Single(k => k.Id == pivot.Id).Position, pivot.Position + Drag) &&
            Near(line.Keyframes.Single(k => k.Id == pivot.Id).LookAt, pivot.LookAt + Drag) &&
            line.Keyframes[0].Position == range[0].Position &&
            line.Keyframes.Single(k => k.Id == "c1").Position == range[^1].Position;
        Check(sampled && cut && grouped && undone && redone && shaped,
            $"camera route {fps} fps: {added.Count} samples, cut={cut}, group={grouped}, undo={undone}, redo={redone}, XYZ={shaped}");
    }

    private static void VerifyRoot(int fps)
    {
        using var c = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        c.ActorRootPlaybackSpeed = 1.5f;
        var actor = c.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "route" });
        c.ActorTimeline.Keyframes.AddRange(Enumerable.Range(0, 4).Select(i => new ActorRootKeyframe
        {
            Id = "r" + i, Time = i * 1.5f, Position = new(i, i == 2 ? 3 : 0, 1),
            Interpolation = i == 2 ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth,
            IncomingBend = i == 1 ? new(.23f, .46f) : Vector2.Zero,
        }));
        c.SetRootPathShape(new(6, -1, 3));
        var ids = c.ActorTimeline.Keyframes.Select(k => k.Id).ToHashSet();
        if (!c.CreateTimelineKeyGroup(ids.Select(id => TimelineKeyReference.Actor(actor.Id, "root", id))))
            throw new InvalidOperationException("Root group fixture unavailable.");
        var expected = Enumerable.Range(1, fps - 1).SelectMany(i => new[] { i, i + 2 * fps })
            .ToDictionary(frame => frame, frame => TimelineMath.SampleRoot(c.ActorTimeline, frame * 1.5f / fps).Position);
        var added = c.ResampleViewportRoot(ids, fps);
        bool sampled = ValidSamples(added.Select(key => (key.Time, key.Position)), expected, fps);
        bool cut = c.ActorTimeline.Keyframes.Single(k => k.Id == "r2").Interpolation == KeyframeInterpolationMode.Cut;
        bool grouped = c.TimelineKeyGroups.Single().Members.Count == 4 + added.Count;
        c.UndoTimelineEdit();
        bool undone = c.ActorTimeline.Keyframes.Count == 4 && c.TimelineKeyGroups.Single().Members.Count == 4;
        c.RedoTimelineEdit();
        bool redone = c.ActorTimeline.Keyframes.Count == 4 + added.Count &&
            c.TimelineKeyGroups.Single().Members.Count == 4 + added.Count;
        var range = c.ActorTimeline.Keyframes.Where(key => key.Time <= 1.5f).ToArray();
        var pivot = range.Single(key => key.Time == .75f);
        var following = c.ActorTimeline.Keyframes.FirstOrDefault(key => key.Time > range[^1].Time);
        bool shaped = c.TryShapeViewportRoot(range, pivot.Id, Drag, true, following) &&
            Near(c.ActorTimeline.Keyframes.Single(k => k.Id == pivot.Id).Position, pivot.Position + Drag) &&
            c.ActorTimeline.Keyframes[0].Position == range[0].Position &&
            c.ActorTimeline.Keyframes.Single(k => k.Id == "r1").Position == range[^1].Position &&
            c.ActorTimeline.AuthoredPositionOffset == new Vector3(6, -1, 3);
        Check(sampled && cut && grouped && undone && redone && shaped,
            $"root route {fps} fps: {added.Count} samples, cut={cut}, group={grouped}, undo={undone}, redo={redone}, XYZ={shaped}");
    }

    private static bool ValidSamples(IEnumerable<(float Time, Vector3 Position)> added, Dictionary<int, Vector3> expected, int fps)
    {
        var samples = added.ToArray();
        return samples.Length == expected.Count && samples.All(key =>
        {
            float frame = key.Time * fps / 1.5f;
            int grid = (int)MathF.Round(frame);
            return MathF.Abs(frame - grid) < .0001f && expected.TryGetValue(grid, out var position) && Near(key.Position, position);
        });
    }

    private static void VerifyOverlappingRootSelection()
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var actors = new[] { Add(7), Add(8) };
        var visited = new List<ulong>();
        for (int i = 0; i < 3; i++)
        {
            int current = controller.ActorState.SelectedKeyframeId == "shared"
                ? Array.FindIndex(actors, actor => actor.Id == controller.SelectedActorWorkspaceEntry?.Id) : -1;
            int next = DirectorPropertiesPanel.TrajectoryNodeHitIndex(actors.Length, current, pivot: -1, extend: false);
            if (!controller.SelectViewportRootKey(actors[next].Id, "shared"))
                throw new InvalidOperationException("Controller rejected a visible actor root key.");
            visited.Add(controller.SelectedActorWorkspaceEntry!.Binding.GameObjectId);
        }
        Check(visited.SequenceEqual([7UL, 8UL, 7UL]), $"overlapping root node clicks cycle actor bindings: {string.Join(',', visited)}");

        TimelineRecorder.Entities.TimelineActorEntity Add(ushort index)
        {
            var actor = controller.AddActorWorkspaceEntry(new() { ObjectIndex = index, GameObjectId = index, Name = $"route-{index}" });
            controller.ActorTimeline.Keyframes.Add(new() { Id = "shared", Time = 1, Position = new(1, 2, 3) });
            controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            return actor;
        }
    }

    private static void VerifyRootPickAndOffsetDrag()
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var actor = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "root picker" });
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Id = "first", Time = 0 },
            new() { Id = "pick", Time = 1, Position = Vector3.UnitX },
            new() { Id = "last", Time = 2, Position = Vector3.UnitZ }
        ]);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.PlayDirector();
        bool playing = controller.IsDirectorPlaying;
        bool picked = controller.SelectViewportRootKey(actor.Id, "pick") && controller.ActorState.SelectedKeyframeId == "pick" &&
            controller.DirectorCurrentTime == 1 && !controller.IsDirectorPlaying;
        bool edits = controller.SetRootPathShape(new Vector3(1, 2, 3)) &&
            controller.SetRootPathShape(new Vector3(4, 5, 6), beginEdit: false);
        var changed = TimelineMath.Sample(actor.RootTimeline, 1).Position;
        controller.UndoTimelineEdit();
        bool undo = TimelineMath.Sample(actor.RootTimeline, 1).Position == Vector3.UnitX;
        controller.RedoTimelineEdit();
        bool redo = TimelineMath.Sample(actor.RootTimeline, 1).Position == changed;
        Check(playing && picked && edits && changed == new Vector3(5, 5, 6) && undo && redo,
            $"root click during playback and offset drag: playback={playing}, keySelected={picked}, continuousDrag={edits}, undo={undo}, redo={redo}");
    }

    private static void VerifyRootEditFrameStep()
    {
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = ActorToolkitProbe.Create(root);
        controller.ActorRootPlaybackSpeed = .75f;
        var actor = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 74, GameObjectId = 74, Name = "step actor" });
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Id = "start", Time = 0, Position = new(2, 0, 0) },
            new() { Id = "end", Time = 1.5f, Position = new(14, 0, 0) }
        ]);
        actor.LoopPlayback = true;
        actor.LoopDuration = 2;
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var state = new DirectorConsoleState();
        var panel = new DirectorPropertiesPanel(controller, new PluginWindow(controller, null!), state);
        var step = typeof(DirectorPropertiesPanel).GetMethod("StepRootFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var selected = TimelineKeyReference.Actor(actor.Id, "root", "start");
        controller.SelectViewportRootKey(actor.Id, "start");
        state.SelectedTimelineKeys.Add(selected);
        step.Invoke(panel, [1]);
        float time = .75f / 60;
        bool moved = MathF.Abs(controller.ViewportRootTime - time) < .000001f &&
            controller.ActorState.SelectedKeyframeId == null && !state.SelectedTimelineKeys.Contains(selected) &&
            MathF.Abs(root.LastApplied!.Position.X - 2.1f) < .00001f;
        var pose = root.LastApplied!;
        bool edited = controller.TryEditViewportRoot(controller.ViewportRootTime, null, pose.Position + Vector3.UnitY,
            Quaternion.Identity, true, out string? inserted) && inserted != null && inserted != "start" &&
            controller.ActorTimeline.Keyframes.Count == 3 && controller.ActorTimeline.Keyframes[0].Position == new Vector3(2, 0, 0);
        controller.UndoTimelineEdit();
        bool undone = controller.ActorTimeline.Keyframes.Count == 2;
        controller.SetActorWorkspaceCurrentTime(1.49f, evaluate: true);
        step.Invoke(panel, [1]);
        bool exactLast = controller.ViewportRootTime == 1.5f && root.LastApplied!.Position.X == 14 &&
            controller.ActorState.SelectedKeyframeId == "end";
        int endWrites = 0;
        root.Applied = (_, _) => endWrites++;
        step.Invoke(panel, [1]);
        bool clamped = controller.ViewportRootTime == 1.5f && endWrites == 0;
        controller.SetDirectorCurrentTime(2f, evaluate: true);
        bool playbackWraps = controller.ViewportRootTime == 0 && root.LastApplied!.Position.X == 2;
        actor.LoopDuration = 1;
        controller.SetActorWorkspaceCurrentTime(1.25f, evaluate: true);
        step.Invoke(panel, [-1]);
        bool pastLoopSeam = controller.ViewportRootTime is > 1.2f and < 1.25f &&
            controller.ActorState.SelectedKeyframeId == null &&
            controller.TryReadViewportRoot(out var cursor) && cursor.Time == controller.ViewportRootTime &&
            MathF.Abs(cursor.Position.X - (2 + cursor.Time * 8)) < .00001f;
        Check(moved && edited && undone && exactLast && clamped && playbackWraps && pastLoopSeam,
            $"root frame stepping from selected node: intermediate={moved}, newKey={edited}, undo={undone}, loopEnd={exactLast}, bounded={clamped}, normalScrubWrap={playbackWraps}, editBeyondLoopSeam={pastLoopSeam}");
    }

    private static void VerifyRootCutTransport()
    {
        var output = new CameraHandoffProbe.Camera();
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = CameraHandoffProbe.Create(output, root);
        controller.ActorRootPlaybackSpeed = 1.3f;
        const float cutTime = 3.75f;
        float guardTime = MathF.BitDecrement(cutTime);
        const float terminal = 41f / 60;
        float terminalGuard = MathF.BitDecrement(terminal);
        var peer = AddActor(81, Key("peer-first", 0f, 4), Key("peer-end", terminal / 2, 15, true));
        var actor = AddActor(82, Key("first", 0f, 1), Key("guard", guardTime, 2),
            Key("cut", cutTime, 9, true), Key("end", 5, 10));
        var writes = new Dictionary<ulong, float>();
        root.Applied = (binding, frame) => writes[binding.GameObjectId] = frame.Position.X;
        bool guard = Start("guard", 2);
        bool cut = Start("cut", 9);

        controller.SelectViewportRootKey(actor.Id, "cut");
        controller.ManualActorFrame.Position = new(17, 0, 0);
        controller.OverwriteActorKeyframeAtCurrentTime();
        var keys = controller.ActorTimeline.Keyframes;
        bool overwrite = keys.Exists(k => k.Id == "guard" && k.Time == guardTime && k.Position.X == 2) &&
            keys.Exists(k => k.Id == "cut" && k.Time == cutTime && k.Position.X == 17);
        keys.Clear();
        keys.AddRange([Key("first", 0f, 1), Key("last-guard", terminalGuard, 3), Key("last", terminal, 12, true)]);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.SyncCameraWithActorPlayback = true;
        controller.CameraTimeline.Keyframes.Add(new()
        {
            Id = "follow-root", FollowActorRoot = true, FollowActorBinding = actor.Binding,
            Position = Vector3.UnitZ, LookAt = Vector3.UnitZ * 2, Fov = .7f, Distance = 2
        });
        controller.SetDirectorCurrentTime(0, evaluate: false);
        controller.PlayDirector();
        controller.Update(controller.DirectorDuration + .01f);
        bool directorEnd = !controller.IsDirectorPlaying && HasLastPositions() && output.LastApplied?.Position.X == 12;

        writes.Clear();
        controller.PlayActorWorkspace();
        controller.Update(controller.DirectorDuration + .01f);
        bool workspaceEnd = !controller.IsActorWorkspacePlaying && controller.ActorWorkspaceState.CurrentTime == terminal &&
            HasLastPositions() && output.LastApplied?.Position.X == 12;
        Check(guard && cut && overwrite && directorEnd && workspaceEnd,
            $"root cut transport: guard={guard}, cut={cut}, overwrite={overwrite}, director end={directorEnd}, workspace end={workspaceEnd}");

        bool HasLastPositions() => writes.GetValueOrDefault(actor.Binding.GameObjectId) == 12 &&
            writes.GetValueOrDefault(peer.Binding.GameObjectId) == 15;

        bool Start(string id, float x)
        {
            bool picked = controller.SelectViewportRootKey(actor.Id, id);
            controller.PlayDirector();
            bool applied = picked && controller.IsDirectorPlaying && writes.GetValueOrDefault(actor.Binding.GameObjectId) == x;
            controller.StopDirectorPlayback();
            return applied;
        }

        TimelineRecorder.Entities.TimelineActorEntity AddActor(ushort id, params ActorRootKeyframe[] keys)
        {
            var entry = controller.AddActorWorkspaceEntry(new() { ObjectIndex = id, GameObjectId = id, Name = $"root-{id}" });
            controller.ActorTimeline.Keyframes.AddRange(keys);
            controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            return entry;
        }

        static ActorRootKeyframe Key(string id, float time, float x, bool cut = false) => new()
        {
            Id = id, Time = time, Position = new(x, 0, 0),
            Interpolation = cut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth
        };
    }

    private static void VerifyLoopRootKeyPreview()
    {
        var output = new CameraHandoffProbe.Camera();
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = CameraHandoffProbe.Create(output, root);
        controller.ActorRootPlaybackSpeed = .75f;
        controller.CameraPlaybackSpeed = 1.5f;
        var peer = AddLoopingActor(73, 21, 48);
        var actor = AddLoopingActor(74, 3, 13);
        foreach (float time in new[] { 0f, 6f })
            controller.CameraTimeline.Keyframes.Add(new()
            {
                Id = $"camera-{time}", Time = time, Position = Vector3.UnitZ * 4, LookAt = Vector3.UnitZ * 5,
                FollowActorRoot = true, FollowActorBinding = actor.Binding, Fov = .8f, Distance = 2
            });
        var writes = new List<(ulong Actor, float X)>();
        root.Applied = (binding, frame) => writes.Add((binding.GameObjectId, frame.Position.X));
        controller.PlayDirector();
        controller.Update(.25f);
        writes.Clear();

        bool selected = controller.SelectViewportRootKey(actor.Id, "loop-end");
        var cursor = controller.ViewportRootTime;
        float? cameraAtPick = output.Last?.Position.X;
        var actorWrites = writes.Where(write => write.Actor == 74).Select(write => write.X).ToArray();
        bool picked = selected && controller.IsPlaybackPaused && controller.DirectorCurrentTime == 2f && cursor == 1.5f &&
            cameraAtPick == 13 && actorWrites.SequenceEqual([13f]) && writes.Contains((peer.Binding.GameObjectId, 21));
        bool playbackRouteWraps = controller.SampleCameraRoutePosition(3).X == 3;
        bool edited = controller.TryEditViewportRoot(cursor, "loop-end", new(15, 0, 0), Quaternion.Identity, true, out var id) &&
            id == "loop-end" && output.Last?.Position.X == 15;
        bool offset = controller.SetRootPathShape(Vector3.UnitX) && controller.ViewportRootTime == 1.5f &&
            writes.Last(write => write.Actor == 74).X == 16 && output.Last?.Position.X == 16;
        controller.UndoTimelineEdit();
        bool undoOffset = writes.Last(write => write.Actor == 74).X == 15 && output.Last?.Position.X == 15;
        controller.UndoTimelineEdit();
        bool undo = writes.Last(write => write.Actor == 74).X == 13 && output.Last?.Position.X == 13;
        controller.RedoTimelineEdit();
        bool redo = writes.Last(write => write.Actor == 74).X == 15 && output.Last?.Position.X == 15;

        controller.SetDirectorCurrentTime(2, evaluate: true);
        bool scrubWraps = controller.ViewportRootTime == 0 && output.Last?.Position.X == 3 && writes.Last(write => write.Actor == 74).X == 3;
        controller.SelectViewportRootKey(actor.Id, "loop-end");
        controller.PlayDirector();
        controller.Update(.1f);
        bool resumedWraps = controller.IsDirectorPlaying && output.Last?.Position.X < 5 && writes.Last(write => write.Actor == 74).X < 5;
        output.SetFreeCameraEnabled(true);
        output.TryApply(new() { Position = new(99, 2, 3), LookAt = new(98, 2, 3) });
        var freeFrame = output.Last;
        bool freeCamera = controller.SelectViewportRootKey(actor.Id, "loop-end") &&
            controller.TryEditViewportRoot(1.5f, "loop-end", new(17, 0, 0), Quaternion.Identity, true, out _) &&
            writes.Last(write => write.Actor == 74).X == 17 && output.IsFreeCameraEnabled && ReferenceEquals(output.Last, freeFrame);
        Check(picked && edited && offset && undoOffset && undo && redo && scrubWraps && resumedWraps && playbackRouteWraps && freeCamera,
            $"loop endpoint editor: selected={selected}, time={cursor}, camera={cameraAtPick}, actor writes={string.Join(',', actorWrites)}, edit={edited}, offset={offset}, undo={undo && undoOffset}, redo={redo}, scrub={scrubWraps}, resume={resumedWraps}, playback route={playbackRouteWraps}, free camera={freeCamera}");

        TimelineRecorder.Entities.TimelineActorEntity AddLoopingActor(ushort id, float first, float last)
        {
            var entry = controller.AddActorWorkspaceEntry(new() { ObjectIndex = id, GameObjectId = id, Name = $"role-{id}" });
            controller.ActorTimeline.Keyframes.AddRange([
                new() { Id = "loop-start", Time = 0, Position = new(first, 0, 0) },
                new() { Id = "loop-end", Time = 1.5f, Position = new(last, 0, 0) }
            ]);
            entry.LoopPlayback = true;
            entry.LoopDuration = 2;
            controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            return entry;
        }
    }

    private static void VerifyRootDragPreservesDenseBoneIndex()
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var peer = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 7, Name = "dense peer" });
        var dense = new ActorBoneTrack { Bone = new("j_te_l", 0, ActorBoneSlot.Character), RenderedCapture = true };
        dense.Keyframes.AddRange(Enumerable.Range(0, 3600).Select(frame =>
            new ActorBoneKeyframe(frame / 60f, new(new Vector3(frame / 600f, 0, 0), null, null))));
        controller.ActorAnimationTimeline.BoneTracks.Add(dense);
        var role = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 8, GameObjectId = 8, Name = "dragged root" });
        controller.ActorTimeline.Keyframes.AddRange([
            new() { Id = "first", Time = 0, Position = Vector3.Zero },
            new() { Id = "moving", Time = 1, Position = Vector3.One },
            new() { Id = "last", Time = 2, Position = new(3, 5, 2) }
        ]);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var peerTrack = peer.AnimationTimeline.BoneTracks.Single();
        var otherKey = role.RootTimeline.Keyframes[0];
        int beforeVersion = peerTrack.MutationVersion;
        long allocationStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 24; i++)
        {
            if (!controller.TryEditViewportRoot(1, "moving", new(1 + i * .1f, 1, 1), Quaternion.Identity, i == 1, out string? id) ||
                id != "moving") throw new InvalidOperationException("Viewport root drag fixture was rejected.");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
        int invalidations = peerTrack.MutationVersion - beforeVersion;
        bool sameOtherKey = ReferenceEquals(otherKey, role.RootTimeline.Keyframes[0]);
        bool saved = Math.Abs(role.RootTimeline.Keyframes[1].Position.X - 3.4f) < 1e-5f &&
            role.RootTimeline.Keyframes[1].Id == "moving" && role.RootTimeline.Keyframes[1].Time == 1;
        Check(saved && invalidations == 0 && sameOtherKey,
            $"24 root viewport drag updates, 3600 peer bone keys: peer invalidations={invalidations}, same other root key={sameOtherKey}, bytes={allocated}, saved={saved}");
        bool inserted = controller.TryEditViewportRoot(1.5f, null, new(5, 4, 3), Quaternion.Identity, true, out string? added);
        bool kept = added != null && controller.TryEditViewportRoot(1.5f, added, new(6, 4, 3), Quaternion.Identity, false, out _);
        Check(inserted && kept && role.RootTimeline.Keyframes.Select(key => key.Time).SequenceEqual([0f, 1f, 1.5f, 2f]) &&
            role.RootTimeline.Keyframes[2].Position == new Vector3(6, 4, 3) && peerTrack.MutationVersion == beforeVersion,
            "viewport root frame insertion stays sorted and reuses the new ID without touching peer bone indexes");
    }

    private static void VerifyRootPunchInKeepsPath(string kind)
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var actor = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "punch-in" });
        controller.ActorTimeline.Keyframes.AddRange(new[] { 0f, 1, 5, 8, 15 }.Select((x, i) => new ActorRootKeyframe
        {
            Id = $"root-{i}", Time = i, Position = new(x, i % 2, i * .3f), Rotation = i * .1f,
            Interpolation = (i, kind) switch
            {
                (2, "cut") => KeyframeInterpolationMode.Cut,
                (2, "bend") => KeyframeInterpolationMode.Smooth,
                _ => KeyframeInterpolationMode.Curve,
            },
            IncomingBend = i == 2 && kind == "bend" ? new(1.2f, 1.7f) : Vector2.Zero
        }));
        controller.SetRootPathShape(new(8, 2, -3));
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        const float at = 1.4f;
        var before = Samples(actor.RootTimeline);
        var frame = TimelineMath.Sample(controller.ActorTimeline, at);
        var sampledRotation = frame.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame.Rotation);
        bool noChange = !controller.TryEditViewportRoot(at, null, frame.Position, sampledRotation, true, out _) &&
            actor.RootTimeline.Keyframes.Count == 5;
        if (!noChange) controller.UndoTimelineEdit();
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        var position = frame.Position + (kind == "cut" ? Vector3.UnitX * 3 : Vector3.Zero);
        bool edited = controller.TryEditViewportRoot(at, null, position, rotation, true, out var keyId);
        var inserted = actor.RootTimeline.Keyframes.Find(key => key.Id == keyId);
        bool key = edited && inserted?.Time == at && actor.RootTimeline.Keyframes.Count == 6 &&
            TimelineMath.Sample(actor.RootTimeline, at).Position == position && inserted.ModelRotation is { } value &&
            Quaternion.Dot(value, rotation) > .99999f;
        var expected = before.ToArray();
        if (kind == "cut")
            for (int i = 0; i < expected.Length; i++)
                if (Time(i) >= at && Time(i) < 2) expected[i] = position;
        var after = Samples(actor.RootTimeline);
        float error = after.Zip(expected).Max(pair => Vector3.Distance(pair.First, pair.Second));
        bool preservesCut = kind != "cut" || inserted?.Interpolation == KeyframeInterpolationMode.Cut &&
            actor.RootTimeline.Keyframes.Single(frame => frame.Id == "root-2").Interpolation == KeyframeInterpolationMode.Cut;
        controller.UndoTimelineEdit();
        bool undo = actor.RootTimeline.Keyframes.Count == 5 && Samples(actor.RootTimeline).SequenceEqual(before);
        controller.RedoTimelineEdit();
        bool redo = actor.RootTimeline.Keyframes.Count == 6 && Samples(actor.RootTimeline).SequenceEqual(after);
        string path = Path.Combine(Path.GetTempPath(), $"aaa-root-punch-{Guid.NewGuid():N}.gaaa");
        bool saved;
        try
        {
            controller.SceneProjectPath = path;
            controller.SaveSceneProject();
            saved = Samples(TimelineIo.LoadSceneProject(path).Actors.Single().RootTimeline).SequenceEqual(after);
        }
        finally { File.Delete(path); }
        Check(noChange && key && error < .00001f && preservesCut && undo && redo && saved,
            $"root punch-in {kind}: no-op={noChange}, inserted={key}, path error={error:G7}, cut held={preservesCut}, undo={undo}, redo={redo}, scene={saved}");

        static float Time(int index) => index / 60f;
        static Vector3[] Samples(ActorTimeline timeline) =>
            Enumerable.Range(0, 241).Select(i => TimelineMath.Sample(timeline, Time(i)).Position).ToArray();
    }

    private static void VerifyViewportRootUndoScope()
    {
        foreach (string operation in new[] { "drag", "insert", "shape", "curve", "bend", "connect", "offset" })
        {
            using var c = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
            var actor = c.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 7, Name = "root editor" });
            c.ActorTimeline.Keyframes.AddRange([
                new() { Id = "r0", Time = 0 },
                new() { Id = "r1", Time = 1, Position = Vector3.UnitX,
                    Interpolation = operation == "connect" ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth },
                new() { Id = "r2", Time = 2, Position = Vector3.UnitX * 2 }
            ]);
            c.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            var before = Snapshot();
            bool edited = operation switch
            {
                "drag" => c.TryEditViewportRoot(1, "r1", new(1, 2, 3), Quaternion.Identity, true, out _),
                "insert" => c.TryEditViewportRoot(1.5f, null, new(1, 2, 3), Quaternion.Identity, true, out _),
                "shape" => c.TryShapeViewportRoot(c.ActorTimeline.Keyframes.ToArray(), "r1", Drag, true, null),
                "curve" => c.SetViewportRootCurve(new HashSet<string> { "r1" }, true),
                "connect" => c.ConnectRootCutKey("r1"),
                "bend" => Change(translation: false),
                "offset" => Change(translation: true),
                _ => false
            };
            var after = Snapshot();
            if (!edited || before.Offset == after.Offset && before.Keys.SequenceEqual(after.Keys))
                throw new InvalidOperationException($"Root scope fixture did not apply {operation}.");

            c.CameraTimeline.Keyframes.Add(new() { Id = "later-camera", Time = 3 });
            c.ActorAnimationTimeline.Keyframes.Add(new() { Id = "later-action", Time = 3, ActionTimelineId = 22 });
            c.ActorTimeline.Keyframes.Add(new() { Id = "later-root", Time = 3 });
            c.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            c.UndoTimelineEdit();
            var undone = Snapshot();
            bool undo = undone.Offset == before.Offset && undone.Keys.SequenceEqual(before.Keys);
            bool undoIsolated = UnrelatedStillHere();
            c.RedoTimelineEdit();
            var redone = Snapshot();
            bool redo = redone.Offset == after.Offset && redone.Keys.SequenceEqual(after.Keys);
            bool redoIsolated = UnrelatedStillHere();
            Check(undo && redo && undoIsolated && redoIsolated,
                $"root {operation} undo/redo, own keys={undo}/{redo}, independent later camera/action/root={undoIsolated}/{redoIsolated}");

            bool Change(bool translation)
            {
                if (translation) c.SetRootPathShape(new Vector3(3, 4, 5));
                else c.SetRootPathShape(Vector3.Zero, "r1", new Vector2(3, 4));
                return true;
            }

            (Vector3 Offset, (string Id, float Time, Vector3 Position, KeyframeInterpolationMode Mode, Vector2 Bend)[] Keys) Snapshot() =>
                (actor.RootTimeline.AuthoredPositionOffset, actor.RootTimeline.Keyframes.Where(root => root.Id != "later-root")
                    .Select(root => (root.Id, root.Time, root.Position, root.Interpolation, root.IncomingBend)).ToArray());

            bool UnrelatedStillHere() => c.CameraTimeline.Keyframes.Any(key => key.Id == "later-camera") &&
                actor.AnimationTimeline.Keyframes.Any(key => key.Id == "later-action") &&
                actor.RootTimeline.Keyframes.Any(key => key.Id == "later-root");
        }
    }

    private static void VerifyViewportRootUndoPreview()
    {
        var root = new CameraHandoffProbe.RecordingRoot();
        using var c = ActorToolkitProbe.Create(root);
        c.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 7, Name = "root preview" });
        c.ActorTimeline.Keyframes.AddRange([
            new() { Id = "preview-start", Time = 0 },
            new() { Id = "preview-edit", Time = 1, Position = Vector3.One }
        ]);
        c.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        if (!c.SelectViewportRootKey("preview-edit")) throw new InvalidOperationException("Cannot seek the selected root key.");
        var edited = new Vector3(3, 4, 5);
        bool moved = c.TryEditViewportRoot(1, "preview-edit", edited, Quaternion.Identity, true, out _) &&
            root.LastApplied?.Position == edited;
        c.UndoTimelineEdit();
        bool undo = root.LastApplied?.Position == Vector3.One;
        c.RedoTimelineEdit();
        bool redo = root.LastApplied?.Position == edited;
        Check(moved && undo && redo, $"root-key preview output during drag, undo and redo={moved}/{undo}/{redo}");
    }

    private static void VerifyDenseSceneSampling()
    {
        var entry = new SceneObjectEntry();
        var random = new Random(612);
        entry.Keys.AddRange(Enumerable.Range(0, 3600).Select(i => new SceneObjectFrame
        {
            Time = i / 60f, Speed = 1 + i / 3600f, LightRange = 5 + i / 1800f,
            Interpolation = i % 137 == 0 ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth,
            Value = new() { Position = new(i / 60f, i % 7, i % 3), Rotation = Quaternion.Identity, Scale = Vector3.One }
        }).OrderBy(_ => random.Next()));
        entry.Keys.Add(new() { Time = 4, Speed = 8, Value = new() { Position = new(10, 20, 30), Rotation = Quaternion.Identity, Scale = Vector3.One } });
        entry.Cues.AddRange([new() { Time = 18 }, new() { Time = 2 }, new() { Time = 64 }]);
        var times = Enumerable.Range(0, 60).Select(i => .15f + i * .79f)
            .Concat([-1f, 0f, 4f, 4.001f, 137 / 60f - .001f, 137 / 60f, 65f]).ToArray();
        var expected = times.Select(ReferenceSample).ToArray();
        entry.Sample(1);
        _ = entry.Duration;
        long start = GC.GetAllocatedBytesForCurrentThread();
        bool same = true;
        for (int i = 0; i < times.Length; i++)
        {
            var frame = entry.Sample(times[i]);
            same &= (frame.Value.Position, frame.Speed, frame.LightRange, frame.Visible) == expected[i] && entry.Duration == 64;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(same && bytes < 100_000,
            $"dense world-object sampling, {times.Length} updates and 3601 unordered keys: unchanged={same}, allocated bytes={bytes}");

        (Vector3 Position, float Speed, float Range, bool Visible) ReferenceSample(float time)
        {
            SceneObjectFrame? before = null, after = null;
            foreach (var key in entry.Keys.OrderBy(key => key.Time))
            {
                if (key.Time >= time) { after = key; break; }
                before = key;
            }
            if (after == null) return Value(before ?? entry.Initial);
            if (before == null || after.Time == time) return Value(after);
            if (after.Interpolation == KeyframeInterpolationMode.Cut) return Value(before);
            float weight = Math.Clamp((time - before.Time) / (after.Time - before.Time), 0, 1);
            return (Vector3.Lerp(before.Value.Position, after.Value.Position, weight),
                before.Speed + (after.Speed - before.Speed) * weight, float.Lerp(before.LightRange, after.LightRange, weight), before.Visible);
        }
        static (Vector3, float, float, bool) Value(SceneObjectFrame frame) =>
            (frame.Value.Position, frame.Speed, frame.LightRange, frame.Visible);
    }

    private static void VerifyDecimatedCutBoundaries()
    {
        var cuts = new HashSet<int> { 1, 41, 42, 79, 129 };
        var roots = Enumerable.Range(0, 130).Select(i => new ActorRootKeyframe
        {
            Time = i / 60f,
            Interpolation = cuts.Contains(i) ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth
        }).ToList();
        var objects = roots.Select(key => new SceneObjectFrame
            { Time = key.Time, Interpolation = key.Interpolation }).ToList();
        Verify(roots, static key => key.Interpolation == KeyframeInterpolationMode.Cut, "root");
        Verify(objects, static key => key.Interpolation == KeyframeInterpolationMode.Cut, "world object");

        void Verify<T>(List<T> keys, Func<T, bool> cut, string label)
        {
            var type = typeof(DirectorPropertiesPanel).GetNestedType("PathSegments`1", BindingFlags.NonPublic)!
                .MakeGenericType(typeof(T));
            var cache = Activator.CreateInstance(type, nonPublic: true)!;
            var read = type.GetMethod("Read", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var nodesProperty = type.GetProperty("Nodes", BindingFlags.Instance | BindingFlags.NonPublic);
            const int stride = 8;
            var segments = (IReadOnlyList<(int Start, int End)>)read.Invoke(cache, [keys, stride, cut])!;
            var nodes = (IReadOnlyList<int>?)nodesProperty?.GetValue(cache) ?? [];
            int wrongEdges = Enumerable.Range(1, keys.Count - 1).Count(end =>
                segments.Count(segment => end > segment.Start && end <= segment.End) != (cuts.Contains(end) ? 0 : 1));
            bool boundaryNodes = cuts.All(end => nodes.Contains(end - 1) && nodes.Contains(end)) &&
                nodes.SequenceEqual(nodes.Distinct().Order());
            bool cacheStable = ReferenceEquals(segments, read.Invoke(cache, [keys, stride, cut]));
            Check(wrongEdges == 0 && boundaryNodes && cacheStable,
                $"decimated {label} route: wrong edges={wrongEdges}, cut boundary nodes={boundaryNodes}, cached={cacheStable}");
        }
    }

    private static void VerifyFurnitureGroup()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new SceneDriver();
        controller.AttachSceneObjectDriver(driver);
        var fixture = new HousingFurnitureCapture.Item[]
        {
            new("Chair", "chair.sgb", new Vector3(1, 2, 3), Quaternion.Identity),
            new("Desk", "desk.sgb", new Vector3(3, 4, 5), Quaternion.CreateFromAxisAngle(Vector3.UnitY, .5f))
        };
        var first = PasteFurnitureFixture(controller, driver, fixture, new Vector3(20, 21, 22));
        var group = first.FurnitureGroupId!;
        controller.UpdateIndoorFurnitureCopy(false);
        bool formed = controller.SceneObjects.Count == 2 && controller.SceneObjects.All(x => x.FurnitureGroupId == group &&
            driver.Contains(x.Id)) && controller.FurnitureGroupCenter(group) == new Vector3(20, 21, 22);
        var second = controller.SceneObjects[1];
        second.Keys.Add(new() { Time = 1, Value = second.Initial.Value });
        bool moved = controller.MoveFurnitureGroup(group, new Vector3(30, 31, 32), true) &&
            controller.MoveFurnitureGroup(group, new Vector3(40, 41, 42), false) &&
            second.Initial.Value.Position - first.Initial.Value.Position == new Vector3(2, 2, 2) &&
            second.Keys.Single().Value.Position == second.Initial.Value.Position &&
            Quaternion.Dot(fixture[1].Rotation, second.Initial.Value.Rotation) > .99999f;
        controller.UndoTimelineEdit();
        bool oneUndo = controller.FurnitureGroupCenter(group) == new Vector3(20, 21, 22);
        controller.RedoTimelineEdit();
        bool redo = controller.FurnitureGroupCenter(group) == new Vector3(40, 41, 42);
        string path = Path.Combine(Path.GetTempPath(), $"aaa-furniture-{Guid.NewGuid():N}.gaaa");
        bool stored;
        try
        {
            TimelineIo.SaveSceneProject(path, new SceneProjectFile { SceneObjects = controller.SceneObjectsArchive() });
            var loaded = TimelineIo.LoadSceneProject(path);
            stored = loaded.SceneObjects.All(x => x.FurnitureGroupId == group) &&
                loaded.SceneObjects[1].Keys.Single().Value.Position == new Vector3(41, 42, 43);
        }
        finally { File.Delete(path); }
        Check(formed && moved && oneUndo && redo && stored,
            $"room furniture layout: formed={formed}, groupTranslate={moved}, oneUndo={oneUndo}, redo={redo}, stored={stored}");
    }

    private static void VerifyFurnitureGroupViewportTransform()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new SceneDriver();
        controller.AttachSceneObjectDriver(driver);
        var neighbor = controller.AddSceneObject(SceneObjectKind.Model, "neighbor.mdl")!;
        var start = new Vector3(11, 12, 13);
        var room = new HousingFurnitureCapture.Item[]
        {
            new("Lamp", "lamp.sgb", start - Vector3.UnitX * 2, Quaternion.Identity),
            new("Desk", "desk.sgb", start + Vector3.UnitX * 2, Quaternion.CreateFromAxisAngle(Vector3.UnitX, .25f))
        };
        var first = PasteFurnitureFixture(controller, driver, room, start);
        string group = first.FurnitureGroupId!;
        var desk = controller.SceneObjects.Single(entry => entry.FurnitureGroupId == group && entry.Id != first.Id);
        var key = new SceneObjectFrame { Id = "desk-motion", Time = 1, Value = desk.Initial.Value, Interpolation = KeyframeInterpolationMode.Cut };
        key.Value = key.Value with { Position = key.Value.Position + Vector3.UnitZ * 3 };
        desk.Keys.Add(key);
        var original = key.Clone();
        controller.UpdateIndoorFurnitureCopy(false);
        controller.SelectSceneObject(desk.Id);
        controller.SetDirectorCurrentTime(.25f, evaluate: true);
        var draft = original.Clone();
        draft.Value = draft.Value with { Position = original.Value.Position + Vector3.UnitY * 3 };
        controller.UpdateSceneObjectFrame(desk, draft, beginEdit: false);
        var originalDraftPosition = draft.Value.Position;

        var middle = start + new Vector3(-8, 2, 4);
        var end = start + new Vector3(5, 6, 7);
        var turn1 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .8f);
        var turn2 = Quaternion.CreateFromYawPitchRoll(1.2f, .3f, -.25f);
        bool firstFrame = controller.TryEditViewportFurnitureGroup(group, middle, turn1, Gizmo(start, Quaternion.Identity), true);
        bool lastFrame = controller.TryEditViewportFurnitureGroup(group, end, turn2, Gizmo(middle, turn1), false);
        var desiredKey = end + Vector3.Transform(original.Value.Position - start, turn2);
        var desiredDraft = end + Vector3.Transform(originalDraftPosition - start, turn2);
        var transformed = Desk().Keys.Single();
        bool rigid = Near(transformed.Value.Position, desiredKey) && transformed.Id == original.Id && transformed.Time == original.Time &&
            transformed.Interpolation == KeyframeInterpolationMode.Cut && transformed.Value.Scale == original.Value.Scale &&
            MathF.Abs(Quaternion.Dot(transformed.Value.Rotation, turn2 * original.Value.Rotation)) > .99999f &&
            Near(Desk().Initial.Value.Position - Read(first.Id).Initial.Value.Position, Vector3.Transform(Vector3.UnitX * 4, turn2));
        bool draftMoved = Near(controller.SceneObjectEditorFrame(Desk()).Value.Position, desiredDraft) &&
            driver.TryRead(desk.Id, out var applied) && Near(applied.Value.Position, desiredDraft);
        bool invalid = !controller.TryEditViewportFurnitureGroup(group, new(float.NaN, 0, 0), turn2, Gizmo(end, turn2), true) &&
            Near(Desk().Keys.Single().Value.Position, desiredKey);
        neighbor.Name = "Unrelated change";
        controller.UndoTimelineEdit();
        bool undo = Near(Desk().Keys.Single().Value.Position, original.Value.Position) &&
            Near(controller.SceneObjectEditorFrame(Desk()).Value.Position, originalDraftPosition) &&
            Near(controller.FurnitureGroupCenter(group), start) && Read(neighbor.Id).Name == "Unrelated change";
        controller.RedoTimelineEdit();
        bool redo = Near(Desk().Keys.Single().Value.Position, desiredKey) && Near(controller.SceneObjectEditorFrame(Desk()).Value.Position, desiredDraft) &&
            Near(controller.FurnitureGroupCenter(group), end) && Read(neighbor.Id).Name == "Unrelated change";
        string path = Path.Combine(Path.GetTempPath(), $"aaa-furniture-transform-{Guid.NewGuid():N}.gaaa");
        bool roundTrip;
        try
        {
            TimelineIo.SaveSceneProject(path, new SceneProjectFile { SceneObjects = controller.SceneObjectsArchive() });
            var saved = TimelineIo.LoadSceneProject(path);
            var savedKey = saved.SceneObjects.Single(entry => entry.Id == desk.Id && entry.FurnitureGroupId == group).Keys.Single();
            roundTrip = savedKey.Id == original.Id && Near(savedKey.Value.Position, desiredKey) &&
                MathF.Abs(Quaternion.Dot(savedKey.Value.Rotation, turn2 * original.Value.Rotation)) > .99999f;
        }
        finally { File.Delete(path); }
        controller.SelectSceneObject(neighbor.Id);
        bool outOfScope = !controller.TryEditViewportFurnitureGroup(group, start, Quaternion.Identity, Gizmo(end, turn2), true);
        Check(firstFrame && lastFrame && rigid && draftMoved && invalid && undo && redo && roundTrip && outOfScope,
            $"room furniture viewport transform: rigid={rigid}, preview={draftMoved}, invalid rejected={invalid}, group undo={undo}, redo={redo}, round trip={roundTrip}, wrong selection rejected={outOfScope}");

        SceneObjectEntry Read(string id) => controller.SceneObjects.Single(entry => entry.Id == id);
        SceneObjectEntry Desk() => Read(desk.Id);
        static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < .0001f;
        static Matrix4x4 Gizmo(Vector3 center, Quaternion rotation) =>
            Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(center);
    }

    private static void VerifyOverlappingSceneSelection()
    {
        using var controller = ActorToolkitProbe.Create();
        var scene = new SceneDriver();
        controller.AttachSceneObjectDriver(scene);
        var entries = new[] { Add(SceneObjectKind.Model, "model"), Add(SceneObjectKind.PointLight, "light") };
        var visited = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            int current = controller.SelectedSceneTransformKeyId == "shared"
                ? Array.FindIndex(entries, entry => entry.Id == controller.SelectedSceneObjectId) : -1;
            int next = DirectorPropertiesPanel.TrajectoryNodeHitIndex(entries.Length, current, pivot: -1, extend: false);
            if (!controller.SelectViewportSceneKey(entries[next].Id, "shared"))
                throw new InvalidOperationException("Controller rejected a visible scene transform key.");
            visited.Add(controller.SelectedSceneObject!.Name);
        }
        var shift = new Vector3(2, 3, 4);
        bool moved = controller.TryEditViewportSceneObject(entries[0].Id, shift, Quaternion.Identity, true);
        bool isolated = entries[0].Keys.Single().Value.Position == shift && entries[1].Keys.Single().Value.Position == Vector3.One &&
            scene.TryRead(entries[0].Id, out var applied) && applied.Value.Position == shift;
        Check(visited.SequenceEqual(["model", "light", "model"]) && moved && isolated,
            $"overlapping world-object keys cycle owners: {string.Join(',', visited)}, transform isolated={moved && isolated}");

        SceneObjectEntry Add(SceneObjectKind kind, string name)
        {
            var entry = controller.AddSceneObject(kind, name + ".mdl", displayName: name) ??
                throw new InvalidOperationException("Scene fixture could not create " + name);
            entry.Keys.Add(new() { Id = "shared", Time = 1,
                Value = new() { Position = Vector3.One, Rotation = Quaternion.Identity, Scale = Vector3.One } });
            return entry;
        }
    }

    private static void VerifySceneTrajectoryDrag()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new SceneDriver();
        controller.AttachSceneObjectDriver(driver);
        var state = new DirectorConsoleState { Selection = DirectorSelectionKind.SceneObject };
        var panel = new DirectorPropertiesPanel(controller, new PluginWindow(controller, null!), state);
        var neighbor = controller.AddSceneObject(SceneObjectKind.Model, "neighbor.mdl")!;
        neighbor.Keys.Add(Key("other", new(7, 8, 9)));
        var passed = new List<string>();
        foreach (var kind in new[] { SceneObjectKind.Model, SceneObjectKind.PointLight, SceneObjectKind.StaticVfx })
        {
            string path = kind == SceneObjectKind.StaticVfx ? "effect.avfx" : "object.mdl";
            var entry = controller.AddSceneObject(kind, path)!;
            var key = Key("drag-" + kind, new(1, 2, 3));
            var original = key.Value.Position;
            entry.Keys.Add(key);
            Project(original, out var mouse);

            bool selected = panel.PressSceneTrajectoryNode(entry, key, armDrag: true, Matrix4x4.Identity, mouse, Project) &&
                panel.OwnsRootSceneDrag && controller.SelectedSceneObjectId == entry.Id &&
                state.SelectedTimelineKeys.Contains(TimelineController.SceneKeyToken(entry.Id, "scene-transform", key.Id));
            panel.UpdateViewportPositionDrag(mouse + Vector2.One);
            bool clickOnly = entry.Keys.Single().Value.Position == original;
            panel.UpdateViewportPositionDrag(mouse + new Vector2(10, 3));
            bool first = Current().Value.Position == original + Vector3.UnitX;
            panel.UpdateViewportPositionDrag(mouse + new Vector2(18, 19));
            panel.CancelRootSceneDrag();
            var expected = original + Vector3.UnitX + 2 * Vector3.UnitY;
            bool moved = Current().Value.Position == expected && Current().Id == key.Id && Current().Time == key.Time &&
                Current().Value.Rotation == key.Value.Rotation &&
                driver.TryRead(entry.Id, out var applied) && applied.Value.Position == expected &&
                neighbor.Keys.Single().Value.Position == new Vector3(7, 8, 9);
            controller.UndoTimelineEdit();
            bool undo = Current().Value.Position == original &&
                driver.TryRead(entry.Id, out var reverted) && reverted.Value.Position == original;
            controller.RedoTimelineEdit();
            bool redo = Current().Value.Position == expected;
            var active = controller.SceneObjects.Single(item => item.Id == entry.Id);
            var activeKey = Current();
            Project(expected, out var secondPress);
            bool rebased = panel.PressSceneTrajectoryNode(active, activeKey, armDrag: true, Matrix4x4.Identity, secondPress, Project);
            controller.SetDirectorCurrentTime(key.Time + .25f, evaluate: false);
            panel.UpdateViewportPositionDrag(secondPress + new Vector2(30, 9));
            bool stopped = rebased && !panel.OwnsRootSceneDrag && active.Keys.Count == 1 && Current().Value.Position == expected;
            Check(selected && clickOnly && first && moved && undo && redo && stopped,
                $"scene node drag {kind}: selected={selected}, click={clickOnly}, first={first}, moved={moved}, undo={undo}, redo={redo}, stopped on seek={stopped}");

            SceneObjectFrame Current() => controller.SceneObjects.Single(item => item.Id == entry.Id).Keys.Single();
        }

        static SceneObjectFrame Key(string id, Vector3 position) => new()
        {
            Id = id, Time = 1, Value = new() { Position = position, Rotation = Quaternion.Identity, Scale = Vector3.One }
        };

        static bool Project(Vector3 world, out Vector2 screen)
        {
            screen = new(world.X * 10 + world.Y * 4, world.X * 3 + world.Y * 8);
            return true;
        }
    }

    private static void VerifyNativeVfxStartPolicy()
    {
        var effect = new SceneVfxPlaybackState();
        bool noStartWhileHidden = !effect.RequestStart(true, false, false, false);
        bool initial = effect.RequestStart(true, false, false, true);
        bool earlySecondBlocked = !effect.RequestStart(true, false, false, true);
        bool waitStage = effect.Observe(false, false, true, false, 1000) == SceneVfxStage.WaitingResource;
        bool readyRetry = effect.RequestStart(true, false, true, true);
        bool waitingRun = effect.Observe(false, true, true, false, 1020) == SceneVfxStage.WaitingStart;
        bool once = !effect.RequestStart(true, false, true, true) && effect.StartRequests == 2;
        bool running = effect.Observe(true, true, true, false, 1050) == SceneVfxStage.Running;
        bool paused = effect.Observe(false, true, true, true, 1100) == SceneVfxStage.Paused;
        bool ended = effect.Observe(false, false, true, false, 1200) == SceneVfxStage.Ended;
        bool noRestart = !effect.RequestStart(true, false, true, true);
        var immediate = new SceneVfxPlaybackState();
        bool fastReady = immediate.RequestStart(true, false, true, true) &&
            !immediate.RequestStart(true, false, true, true);
        var actor = new SceneVfxPlaybackState();
        bool neverRestartActor = !actor.RequestStart(false, false, true, true) && actor.StartRequests == 0;
        bool waitingActor = actor.Observe(false, false, true, false, 2000) == SceneVfxStage.WaitingResource;
        bool actorTimeout = actor.Observe(false, false, true, false, 7000) == SceneVfxStage.NoPlayback;
        Check(noStartWhileHidden && initial && earlySecondBlocked && waitStage && readyRetry && waitingRun && once &&
            running && paused && ended && noRestart && fastReady && neverRestartActor && waitingActor && actorTimeout,
            "native VFX policy: asynchronous static ready retries once, already-loaded runs once, pause stays paused, ended never auto-starts, actor VFX only observes and times out");
    }

    private static void VerifyStaticVfxTint()
    {
        var tint = new Vector4(.2f, .4f, .6f, .35f);
        var edited = tint with { X = .8f };
        var hidden = Brio.Game.WorldObjects.Objects.StaticVfxObject.TintForVisibility(edited, visible: false);
        var shown = Brio.Game.WorldObjects.Objects.StaticVfxObject.TintForVisibility(edited, visible: true);
        Check(hidden == (edited with { W = 0f }) && shown == edited,
            "static VFX tint keeps hidden effects transparent and restores authored alpha on show");
    }

    private static void VerifySceneVfxLifecycle()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new SceneDriver();
        controller.AttachSceneObjectDriver(driver);
        var finite = controller.AddSceneObject(SceneObjectKind.StaticVfx, "once.avfx")!;
        var looping = controller.AddSceneObject(SceneObjectKind.StaticVfx, "loop.avfx")!;
        var bound = controller.AddSceneObject(SceneObjectKind.ActorVfx, "bound.avfx")!;
        controller.SetStaticVfxLoop(looping, true);
        driver.Remove(finite.Id);
        driver.Remove(bound.Id);
        driver.Remove(looping.Id);
        controller.Update(1f / 60f);
        bool oneShotStopped = !driver.Contains(finite.Id) && !driver.Contains(bound.Id);
        bool immediateLoopBlocked = !driver.Contains(looping.Id) && driver.Creates.GetValueOrDefault(looping.Id) == 1;
        controller.Update(1f);
        bool expiryRestarted = driver.Contains(looping.Id) && driver.Creates.GetValueOrDefault(looping.Id) == 2;
        driver.Refresh = looping.Id;
        controller.Update(1f / 60f);
        bool immediateRefreshBlocked = driver.Creates.GetValueOrDefault(looping.Id) == 2;
        controller.Update(1f);
        bool timedRefresh = driver.Contains(looping.Id) && driver.Creates.GetValueOrDefault(looping.Id) == 3;
        bool endedStatus = controller.SceneVfxStatus(finite)?.Contains("已结束", StringComparison.Ordinal) == true;
        driver.SetPaused(true);
        driver.Remove(looping.Id);
        controller.Update(1f);
        bool pausedStayedStopped = !driver.Contains(looping.Id);
        driver.SetPaused(false);
        controller.Update(1f / 60f);
        bool resumed = driver.Contains(looping.Id);
        controller.SetDirectorCurrentTime(0, evaluate: true);
        bool sought = driver.Contains(finite.Id) && driver.Contains(bound.Id) &&
            driver.Creates.GetValueOrDefault(finite.Id) == 2 && driver.Creates.GetValueOrDefault(bound.Id) == 2;
        controller.SetDirectorCurrentTime(0, evaluate: true);
        bool stableLive = driver.Creates.GetValueOrDefault(finite.Id) == 2 && driver.Creates.GetValueOrDefault(bound.Id) == 2;
        var broken = controller.AddSceneObject(SceneObjectKind.StaticVfx, "missing.avfx")!;
        controller.PreviewSceneObject(looping.Id, restart: true);
        driver.NativeStates[broken.Id] = new(SceneVfxStage.Ended, 1, 2, 7, 0, 0, 1f, 1f, null, 0, 0, 1);
        bool errorStaysOnObject = controller.SceneVfxStatus(broken)?.Contains("missing.avfx", StringComparison.Ordinal) == true &&
            controller.SceneVfxStatus(looping)?.Contains("等待原生播放", StringComparison.Ordinal) == true &&
            !driver.Contains(broken.Id) && controller.ReadSceneVfxState(broken.Id) == null;
        Check(oneShotStopped && immediateLoopBlocked && expiryRestarted && immediateRefreshBlocked &&
            timedRefresh && endedStatus && pausedStayedStopped && resumed && sought && stableLive &&
            errorStaysOnObject && looping.Clone().LoopStaticVfx,
            $"scene VFX lifecycle: finiteStayedStopped={oneShotStopped}, loopRateLimited={immediateLoopBlocked}, loopResumed={expiryRestarted}, refreshRateLimited={immediateRefreshBlocked}, timedRefresh={timedRefresh}, endedStatus={endedStatus}, paused={pausedStayedStopped}, resumed={resumed}, reseek={sought}, liveSingle={stableLive}, scopedFailure={errorStaysOnObject}");
    }

    private static SceneObjectEntry PasteFurnitureFixture(TimelineController controller, SceneDriver driver,
        HousingFurnitureCapture.Item[] items, Vector3 at)
    {
        controller.RequestIndoorFurnitureCopy();
        controller.UpdateIndoorFurnitureCopy(false, (out int omitted) => { omitted = 0; return items; });
        driver.Anchor = at;
        controller.RequestIndoorFurniturePaste();
        controller.UpdateIndoorFurnitureCopy(false);
        return controller.SelectedSceneObject ?? throw new InvalidOperationException("Furniture group was not created.");
    }

    private static unsafe void VerifyFurnitureBlueprint()
    {
        using var controller = ActorToolkitProbe.Create();
        var driver = new SceneDriver { Anchor = new Vector3(1, 2, 3) };
        controller.AttachSceneObjectDriver(driver);
        var state = new DirectorConsoleState();
        var tools = new DirectorSceneObjectTools(controller, new PluginWindow(controller, null!), state);
        var draw = typeof(DirectorSceneObjectTools).GetMethod("DrawFurnitureCopy", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(700, 480);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            Vector2 origin = default;
            float spacing = 0;
            Frame();
            Frame();
            Click(1);
            controller.UpdateIndoorFurnitureCopy(false);
            Check(controller.SceneObjects.Count == 0 && driver.Creates.Count == 0 &&
                controller.FurnitureCopyStatus.Length == 0, "furniture paste button is disabled without a copy");

            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .5f);
            var items = new HousingFurnitureCapture.Item[]
            {
                new("Chair", "chair.sgb", new Vector3(10, 2, 30), Quaternion.Identity),
                new("Desk", "desk.sgb", new Vector3(14, 4, 38), rotation),
            };
            int captures = 0;
            Click(0);
            controller.UpdateIndoorFurnitureCopy(false, (out int omitted) => { captures++; omitted = 3; return items; });
            Check(captures == 1 && controller.FurnitureBlueprintCount == 2 && controller.SceneObjects.Count == 0 &&
                driver.Creates.Count == 0 && !controller.CanUndoTimelineEdit &&
                controller.FurnitureCopyStatus.Contains("未识别 3"), "furniture copy preserves native instances and undo");
            controller.RequestIndoorFurnitureCopy();
            controller.UpdateIndoorFurnitureCopy(false, (out int omitted) => { omitted = 8; return []; });
            items[1] = items[1] with { Position = new Vector3(99), Path = "changed.sgb" };
            Check(controller.FurnitureBlueprintCount == 2 && controller.FurnitureCopyStatus.Contains("已有暂存保留"),
                "empty recapture keeps the copied furniture");

            var firstPosition = new Vector3(70, 9, -40);
            driver.Anchor = firstPosition;
            state.BoneWorkspace = true;
            Click(1);
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            Frame();
            var firstGroup = controller.SelectedSceneObject?.FurnitureGroupId ?? throw new InvalidOperationException("Paste failed.");
            Check(!state.BoneWorkspace && state.EditFurnitureGroup && state.Selection == DirectorSelectionKind.SceneObject &&
                controller.FurnitureGroupCenter(firstGroup) == firstPosition &&
                controller.SceneObjects[1].Initial.Value.Position - controller.SceneObjects[0].Initial.Value.Position == new Vector3(4, 2, 8) &&
                controller.SceneObjects[1].Path == "desk.sgb" &&
                Quaternion.Dot(rotation, controller.SceneObjects[1].Initial.Value.Rotation) > .99999f &&
                driver.InstanceCount == 2, "paste uses current player and activates group editing");

            controller.StopForSceneChange();
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(true, UnexpectedRead);
            driver.IsAvailable = false;
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            driver.IsAvailable = true;
            driver.Anchor = null;
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            controller.CameraTimeline.Keyframes.Add(new() { Time = 2 });
            controller.PlayDirector();
            bool playing = controller.IsDirectorPlaying;
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            controller.StopDirectorPlayback();
            Check(playing && controller.SceneObjects.Count == 2 && controller.FurnitureBlueprintCount == 2,
                "loading, missing driver, missing player and playback preserve the furniture blueprint");

            var secondPosition = new Vector3(25, 6, 42);
            driver.Anchor = secondPosition;
            Click(1);
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            Frame();
            var secondGroup = controller.SelectedSceneObject?.FurnitureGroupId ?? throw new InvalidOperationException("Second paste failed.");
            var translated = secondPosition + Vector3.One;
            Check(firstGroup != secondGroup && controller.SceneObjects.Count == 4 &&
                controller.FurnitureGroupCenter(secondGroup) == secondPosition &&
                controller.MoveFurnitureGroup(secondGroup, translated, true) &&
                controller.FurnitureGroupCenter(firstGroup) == firstPosition &&
                controller.FurnitureGroupCenter(secondGroup) == translated, "repeat paste creates independently movable groups after changing map");
            controller.UndoTimelineEdit(); // Move
            controller.UndoTimelineEdit(); // Second paste
            Check(controller.SceneObjects.Count == 2 && controller.SceneObjects.All(item => item.FurnitureGroupId == firstGroup),
                "one paste undo removes only that group");
            controller.RedoTimelineEdit();
            Check(controller.SceneObjects.Count == 4 && controller.FurnitureGroupCenter(secondGroup) == secondPosition,
                "paste redo restores the same group");

            var many = Enumerable.Range(0, 10).Select(i => new HousingFurnitureCapture.Item($"Item {i}", $"item{i}.sgb",
                new Vector3(i, i, i), Quaternion.Identity)).ToArray();
            controller.RequestIndoorFurnitureCopy();
            controller.UpdateIndoorFurnitureCopy(false, (out int omitted) => { omitted = 0; return many; });
            int before = driver.InstanceCount;
            driver.RejectPath = many[^1].Path;
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            Check(controller.IsPastingFurniture && controller.SceneObjects.Count == 4 && driver.InstanceCount == before + 8 &&
                driver.Creates.Keys.Except(controller.SceneObjects.Select(item => item.Id))
                    .All(id => !driver.TryRead(id, out var frame) || !frame.Visible), "paste stages at most eight hidden instances per update");
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            Check(!controller.IsPastingFurniture && controller.SceneObjects.Count == 4 &&
                driver.InstanceCount == before && controller.FurnitureBlueprintCount == 10, "late native rejection rolls back all staged furniture");
            driver.RejectPath = null;
            controller.RequestIndoorFurniturePaste();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            controller.UpdateIndoorFurnitureCopy(true, UnexpectedRead);
            Check(!controller.IsPastingFurniture && controller.SceneObjects.Count == 4 && driver.InstanceCount == before &&
                controller.FurnitureBlueprintCount == 10, "map loading cancels a pending paste and preserves the blueprint");
            controller.RequestClearFurnitureBlueprint();
            controller.UpdateIndoorFurnitureCopy(false, UnexpectedRead);
            Check(controller.FurnitureBlueprintCount == 0 && controller.SceneObjects.Count == 4,
                "clear blueprint keeps pasted groups");
            controller.UndoTimelineEdit();
            Check(controller.SceneObjects.Count == 2, "rejected, cancelled and cleared operations add no undo entries");

            void Click(int row)
            {
                var cursor = origin + new Vector2(8, row * spacing + 4);
                Frame(cursor);
                Frame(cursor, true);
                Frame(cursor, false);
            }

            void Frame(Vector2 cursor = default, bool? down = null)
            {
                io.AddMousePosEvent(cursor.X, cursor.Y);
                if (down.HasValue) io.AddMouseButtonEvent(0, down.Value);
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(40, 40), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(450, 250), ImGuiCond.Always);
                ImGui.Begin("Furniture fixture", ImGuiWindowFlags.NoTitleBar);
                origin = ImGui.GetCursorScreenPos();
                spacing = ImGui.GetTextLineHeightWithSpacing();
                draw.Invoke(tools, null);
                ImGui.End();
                ImGui.Render();
            }
        }
        finally { ImGui.DestroyContext(context); }

        static IReadOnlyList<HousingFurnitureCapture.Item> UnexpectedRead(out int omitted)
            => throw new InvalidOperationException("Paste attempted to reread the source furniture.");
    }

    private sealed class SceneDriver : ISceneObjectDriver
    {
        private readonly Dictionary<string, SceneObjectFrame> frames = new();
        internal Dictionary<string, int> Creates { get; } = new();
        internal Dictionary<string, SceneVfxNativeState> NativeStates { get; } = new();
        internal string? Refresh { get; set; }
        public string Status { get; private set; } = "";
        public bool IsAvailable { get; set; } = true;
        public bool IsPaused { get; private set; }
        public Vector3? Anchor { get; set; } = Vector3.Zero;
        internal string? RejectPath { get; set; }
        internal int InstanceCount => frames.Count;
        public bool Contains(string id) => frames.ContainsKey(id);
        public bool CanRefreshStaticVfx(string id) => Refresh == id;
        public SceneVfxNativeState? ReadVfxState(string id) =>
            NativeStates.TryGetValue(id, out var state) ? state : null;
        public SceneObjectCreateResult Create(SceneObjectEntry entry, ActorBinding? caster, ActorBinding? target)
        {
            if (Refresh == entry.Id) Refresh = null;
            if (entry.Path == "missing.avfx" || entry.Path == RejectPath)
            {
                Status = "资源不存在：" + entry.Path;
                return SceneObjectCreateResult.Rejected;
            }
            Status = "";
            Creates[entry.Id] = Creates.GetValueOrDefault(entry.Id) + 1;
            frames[entry.Id] = entry.Initial.Clone();
            return SceneObjectCreateResult.Started;
        }
        public bool TryApply(string id, SceneObjectFrame frame)
        {
            if (!frames.ContainsKey(id)) return false;
            frames[id] = frame.Clone();
            return true;
        }
        public bool TryRead(string id, out SceneObjectFrame frame)
        {
            frame = frames.GetValueOrDefault(id)?.Clone() ?? new();
            return frames.ContainsKey(id);
        }
        public void Remove(string id) => frames.Remove(id);
        public void Clear() => frames.Clear();
        public void SetPaused(bool paused) => IsPaused = paused;
        public void Update() { }
        public void Dispose() => Clear();
    }

    private static unsafe void VerifyCurveToolReadCost()
    {
        using var controller = ActorToolkitProbe.Create();
        var state = new DirectorConsoleState();
        var panel = new DirectorPropertiesPanel(controller, new PluginWindow(controller, null!), state);
        var draw = typeof(DirectorPropertiesPanel).GetMethod("DrawTrajectoryCurveTool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(CameraKeyframe));
        var keys = Enumerable.Range(0, 3600).Select(i => new CameraKeyframe { Id = i.ToString(), Time = i / 60f }).ToArray();
        int lookups = 0;
        Func<CameraKeyframe, string> token = key => { lookups++; return "camera:" + key.Id; };
        Func<IReadOnlySet<string>, bool, bool> apply = (_, _) => false;
        Func<IReadOnlySet<string>, int, IReadOnlyList<CameraKeyframe>> resample = (_, _) => [];
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(800, 600);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            int noSelection = Frame(editable: true);
            state.SelectedTimelineKeys.Add("camera:200");
            int disabled = Frame(editable: false);
            int editing = Frame(editable: true);
            Check(noSelection == 0 && disabled == 0 && editing == keys.Length,
                $"camera curve controls key lookups with 3600 frames: unselected={noSelection}, disabled={disabled}, editing={editing}");

            int Frame(bool editable)
            {
                lookups = 0;
                ImGui.NewFrame();
                ImGui.Begin("Curve control read cost");
                draw.Invoke(panel, [keys, token, editable, apply, resample]);
                ImGui.End();
                ImGui.EndFrame();
                return lookups;
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static unsafe void VerifyTrajectorySelection<T>(T[] keys) where T : class, ITimedKeyframe
    {
        using var controller = ActorToolkitProbe.Create();
        var state = new DirectorConsoleState();
        var panel = new DirectorPropertiesPanel(controller, new PluginWindow(controller, null!), state);
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var select = typeof(DirectorPropertiesPanel).GetMethod("SelectTrajectoryKey", Flags)!.MakeGenericMethod(typeof(T));
        var read = typeof(DirectorPropertiesPanel).GetMethod("ReadTrajectoryRange", Flags)!.MakeGenericMethod(typeof(T));
        Func<T, string> token = item => "track:" + item.Id;
        Func<T, T, bool> canJoin = (start, end) => start is CameraKeyframe camera && end is CameraKeyframe next
            ? TimelineController.CanJoinCameraTrajectoryKeys(camera, next)
            : TimelineController.CanJoinRootTrajectoryKeys((ActorRootKeyframe)(object)start, (ActorRootKeyframe)(object)end);
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(800, 600);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            Click(0);
            Click(2, shift: true);
            Click(0, alt: true);
            bool endRejected = !Armed(0);
            Click(1, alt: true);
            bool rangePreserved = read.Invoke(panel, [keys, token, token(keys[1]), canJoin]) is ValueTuple<List<T>, T?> range && range.Item1.SequenceEqual(keys.Take(3)) &&
                ReferenceEquals(range.Item2, keys[3]);
            bool handoff = Armed(1) &&
                !DirectorPropertiesPanel.PreferTrajectoryNodePress(false, true, true, true) &&
                DirectorPropertiesPanel.PreferTrajectoryNodePress(false, true, false, true) &&
                DirectorPropertiesPanel.PreferTrajectoryNodePress(true, true, true, true) &&
                DirectorPropertiesPanel.TrajectoryNodeHitIndex(3, current: 2, pivot: 1, extend: true) == 1;
            Check(endRejected && rangePreserved && handoff,
                $"{typeof(T).Name} Shift range and Alt pivot: boundary rejected={endRejected}, range={rangePreserved}, gizmo priority={handoff}");

            Click(4, ctrl: true);
            Click(1, alt: true);
            bool separated = read.Invoke(panel, [keys, token, token(keys[1]), canJoin]) is ValueTuple<List<T>, T?> island &&
                island.Item1.SequenceEqual(keys.Take(3)) && state.SelectedTimelineKeys.Contains(token(keys[4]));
            if (keys[3] is CameraKeyframe cameraKey) cameraKey.Interpolation = KeyframeInterpolationMode.Cut;
            if (keys[3] is ActorRootKeyframe rootKey) rootKey.Interpolation = KeyframeInterpolationMode.Cut;
            Click(0);
            Click(4, shift: true);
            Click(1, alt: true);
            bool cut = read.Invoke(panel, [keys, token, token(keys[1]), canJoin]) is ValueTuple<List<T>, T?> run &&
                run.Item1.SequenceEqual(keys.Take(3)) && state.SelectedTimelineKeys.Count == keys.Length;
            Click(2, alt: true);
            bool cutEdgeRejected = !Armed(2);
            Check(separated && cut && cutEdgeRejected,
                $"{typeof(T).Name} Alt pivot is confined to a continuous selected run: disjoint={separated}, cut={cut}, cutEdge={cutEdgeRejected}");

            bool Armed(int index) => (bool)typeof(DirectorPropertiesPanel).GetMethod("IsTrajectoryShapeArmed", Flags)!
                .Invoke(panel, [token(keys[index])])!;
            void Click(int index, bool shift = false, bool alt = false, bool ctrl = false)
            {
                io.AddKeyEvent(ImGuiKey.LeftCtrl, ctrl);
                io.AddKeyEvent(ImGuiKey.LeftShift, shift);
                io.AddKeyEvent(ImGuiKey.LeftAlt, alt);
                ImGui.NewFrame();
                select.Invoke(panel, [keys, index, token, canJoin]);
                ImGui.EndFrame();
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static void VerifyShapeBoundaries(bool camera)
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var actor = controller.AddActorWorkspaceEntry(new() { GameObjectId = 74, ObjectIndex = 7, Name = "reshape" });
        var cam = Enumerable.Range(0, 5).Select(i => new CameraKeyframe
        {
            Id = "c" + i, Time = i, Position = new(i, 1, 2), LookAt = new(i, 1, 3)
        }).ToArray();
        var root = Enumerable.Range(0, 5).Select(i => new ActorRootKeyframe
        {
            Id = "r" + i, Time = i, Position = new(i, 0, 0)
        }).ToArray();
        controller.CameraTimeline.Keyframes.AddRange(cam);
        controller.ActorTimeline.Keyframes.AddRange(root);

        bool gaps = !Apply([0, 1, 3], Drag, true);
        if (!gaps) controller.UndoTimelineEdit();
        if (camera) controller.CameraTimeline.Keyframes[3].Interpolation = KeyframeInterpolationMode.Cut;
        else controller.ActorTimeline.Keyframes[3].Interpolation = KeyframeInterpolationMode.Cut;
        bool cuts = !Apply([0, 1, 2, 3, 4], Drag, true);
        if (!cuts) controller.UndoTimelineEdit();
        bool follow = true;
        if (camera)
        {
            var next = controller.CameraTimeline.Keyframes[3];
            next.Interpolation = KeyframeInterpolationMode.Smooth;
            next.FollowActorRoot = true;
            next.FollowActorBinding = actor.Binding;
            follow = !Apply([0, 1, 2, 3, 4], Drag, true);
            if (!follow) controller.UndoTimelineEdit();
        }

        bool zero = !Apply([0, 1, 2], Vector3.Zero, true);
        if (!zero) controller.UndoTimelineEdit();
        bool moved = Apply([0, 1, 2], Drag, true);
        bool neutral = Apply([0, 1, 2], Vector3.Zero, false);
        bool original = camera
            ? controller.CameraTimeline.Keyframes.Take(3).Zip(cam).All(pair =>
                Near(pair.First.Position, pair.Second.Position) && pair.First.Interpolation == KeyframeInterpolationMode.Smooth)
            : controller.ActorTimeline.Keyframes.Take(3).Zip(root).All(pair =>
                Near(pair.First.Position, pair.Second.Position) && pair.First.Interpolation == KeyframeInterpolationMode.Smooth);
        Check(gaps && cuts && follow && zero && moved && neutral && original,
            $"trajectory shaping guards and zero-return camera={camera}: gaps={gaps}, cuts={cuts}, follow={follow}, zero={zero}, shaped={moved}, neutral={neutral}, restored={original}");

        bool Apply(int[] indices, Vector3 delta, bool begin) => camera
            ? controller.TryShapeViewportCamera(indices.Select(i => cam[i]).ToArray(), cam[1], delta, begin,
                cam.ElementAtOrDefault(indices[^1] + 1))
            : controller.TryShapeViewportRoot(indices.Select(i => root[i]).ToArray(), root[1].Id, delta, begin,
                root.ElementAtOrDefault(indices[^1] + 1));
    }

    private static void VerifyCurveToolScope(bool camera, bool enable)
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        var actor = controller.AddActorWorkspaceEntry(new() { GameObjectId = 74, ObjectIndex = 7, Name = "curve scope" });
        float[] positions = [0, 1, 5, 7];
        var original = enable ? KeyframeInterpolationMode.Smooth : KeyframeInterpolationMode.Curve;
        var result = enable ? KeyframeInterpolationMode.Curve : KeyframeInterpolationMode.Smooth;
        for (int i = 0; i < positions.Length; i++)
        {
            var mode = i == 2 ? original : KeyframeInterpolationMode.Curve;
            Vector3 position = new(positions[i], i, 0);
            controller.CameraTimeline.Keyframes.Add(new()
            {
                Id = $"key-{i}", Time = i, Position = position, LookAt = position + Vector3.UnitZ,
                Interpolation = mode, Distance = 2, Fov = .8f
            });
            controller.ActorTimeline.Keyframes.Add(new()
            {
                Id = $"key-{i}", Time = i, Position = position, Interpolation = mode
            });
        }
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var neighbors = Enumerable.Range(1, 59).SelectMany(i => new[] { i / 60f, 2 + i / 60f }).ToArray();
        var before = neighbors.Select(Sample).ToArray();
        var selectedBefore = Sample(1.25f);
        var ids = new HashSet<string> { "key-1", "key-2" };
        bool applied = camera ? controller.SetViewportCameraCurve(ids, enable) : controller.SetViewportRootCurve(ids, enable);
        var after = neighbors.Select(Sample).ToArray();
        float error = before.Zip(after).Max(pair => Math.Max(Vector3.Distance(pair.First.Position, pair.Second.Position),
            Vector3.Distance(pair.First.LookAt, pair.Second.LookAt)));
        var selectedAfter = Sample(1.25f);
        bool isolated = error < .00001f && Vector3.Distance(selectedBefore.Position, selectedAfter.Position) > .01f &&
            Mode() == result && (camera || actor.RootTimeline.Keyframes[2].Interpolation == result);
        controller.UndoTimelineEdit();
        bool undone = Mode() == original && neighbors.Select(Sample).SequenceEqual(before) && Sample(1.25f) == selectedBefore;
        controller.RedoTimelineEdit();
        bool redone = Mode() == result && neighbors.Select(Sample).SequenceEqual(after) && Sample(1.25f) == selectedAfter;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-curve-tool-{Guid.NewGuid():N}.gaaa");
        bool reopened;
        try
        {
            controller.SceneProjectPath = path;
            controller.SaveSceneProject();
            var loaded = TimelineIo.LoadSceneProject(path);
            reopened = neighbors.Select(time => Read(loaded.Camera, loaded.Actors.Single().RootTimeline, time)).SequenceEqual(after) &&
                Read(loaded.Camera, loaded.Actors.Single().RootTimeline, 1.25f) == selectedAfter;
        }
        finally { File.Delete(path); }
        Check(applied && isolated && undone && redone && reopened,
            $"curve toggle camera={camera}, enable={enable}: adjacent error={error:G6}, selected changed={isolated}, undo={undone}, redo={redone}, scene={reopened}");

        KeyframeInterpolationMode Mode() => camera ? controller.CameraTimeline.Keyframes[2].Interpolation :
            controller.ActorTimeline.Keyframes[2].Interpolation;

        (Vector3 Position, Vector3 LookAt) Sample(float time) => Read(controller.CameraTimeline, controller.ActorTimeline, time);

        (Vector3 Position, Vector3 LookAt) Read(CameraTimeline cameraTrack, ActorTimeline rootTrack, float time)
        {
            if (!camera) return (TimelineMath.Sample(rootTrack, time).Position, Vector3.Zero);
            var frame = TimelineMath.SampleCameraMotion(cameraTrack, time);
            return (frame.Position, frame.LookAt);
        }
    }

    private static void VerifyUntouchedSplineIntervals(bool camera, bool resample)
    {
        using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
        controller.AddActorWorkspaceEntry(new() { GameObjectId = 74, ObjectIndex = 7, Name = "boundary" });
        float[] positions = [0, 1, 5, 8, 15];
        var cameras = positions.Select((x, i) => new CameraKeyframe
        {
            Id = $"c{i}", Time = i, Position = new(x, i, 1), LookAt = new(x - 1, i + 2, 3),
            Interpolation = KeyframeInterpolationMode.Curve, Distance = 2, Fov = .8f
        }).ToArray();
        var roots = positions.Select((x, i) => new ActorRootKeyframe
        {
            Id = $"r{i}", Time = i, Position = new(x, i, 0), Interpolation = KeyframeInterpolationMode.Curve
        }).ToArray();
        controller.CameraTimeline.Keyframes.AddRange(cameras);
        controller.ActorTimeline.Keyframes.AddRange(roots);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        var sampleTimes = Enumerable.Range(1, 59).SelectMany(i => new[] { i / 60f, 3 + i / 60f }).ToArray();
        var expected = Samples();
        bool edited = camera
            ? resample ? controller.ResampleViewportCamera(new HashSet<string>(["c1", "c2", "c3"]), 30).Count > 0
                : controller.TryShapeViewportCamera(cameras[1..4], cameras[2], new(2, 2, 3), true, cameras[4])
            : resample ? controller.ResampleViewportRoot(new HashSet<string>(["r1", "r2", "r3"]), 30).Count > 0
                : controller.TryShapeViewportRoot(roots[1..4], "r2", new(2, 2, 3), true, roots[4]);
        float positionError = Error(Samples().Select(sample => sample.Position), expected.Select(sample => sample.Position));
        float lookAtError = Error(Samples().Select(sample => sample.LookAt), expected.Select(sample => sample.LookAt));
        controller.UndoTimelineEdit();
        bool undone = Samples().SequenceEqual(expected);
        controller.RedoTimelineEdit();
        bool redone = Samples().Zip(expected).All(pair =>
            Near(pair.First.Position, pair.Second.Position) && Near(pair.First.LookAt, pair.Second.LookAt));

        bool reopened, trackReopened;
        string path = Path.Combine(Path.GetTempPath(), $"aaa-shape-{Guid.NewGuid():N}.gaaa");
        string trackPath = Path.ChangeExtension(path, camera ? ".gcam" : ".gactor");
        try
        {
            controller.SceneProjectPath = path;
            controller.SaveSceneProject();
            var loaded = TimelineIo.LoadSceneProject(path);
            reopened = sampleTimes.Select(time => Sample(loaded.Camera, loaded.Actors.Single().RootTimeline, time))
                .Zip(expected).All(pair => Near(pair.First.Position, pair.Second.Position) && Near(pair.First.LookAt, pair.Second.LookAt));
            if (camera) TimelineIo.SaveCamera(trackPath, controller.CameraTimeline);
            else TimelineIo.SaveActor(trackPath, controller.ActorTimeline);
            var importedCamera = camera ? TimelineIo.LoadCamera(trackPath) : controller.CameraTimeline;
            var importedRoot = camera ? controller.ActorTimeline : TimelineIo.LoadActor(trackPath);
            trackReopened = sampleTimes.Select(time => Sample(importedCamera, importedRoot, time))
                .Zip(expected).All(pair => Near(pair.First.Position, pair.Second.Position) && Near(pair.First.LookAt, pair.Second.LookAt));
        }
        finally { File.Delete(path); File.Delete(trackPath); }
        bool neutral = true;
        if (!resample)
        {
            bool restored = camera
                ? controller.TryShapeViewportCamera(cameras[1..4], cameras[2], Vector3.Zero, false, cameras[4])
                : controller.TryShapeViewportRoot(roots[1..4], "r2", Vector3.Zero, false, roots[4]);
            bool clean = camera ? controller.CameraTimeline.Keyframes.All(key => key.IncomingTangents == null) :
                controller.ActorTimeline.Keyframes.All(key => key.IncomingTangents == null);
            neutral = restored && clean && Samples().SequenceEqual(expected);
        }
        Check(edited && positionError < .00001f && lookAtError < .00001f && undone && redone && reopened && trackReopened && neutral,
            $"neighbor spline projection camera={camera}, resample={resample}: positionError={positionError:G7}, aimError={lookAtError:G7}, undo={undone}, redo={redone}, scene={reopened}, track={trackReopened}, neutral={neutral}");

        (Vector3 Position, Vector3 LookAt) Sample(CameraTimeline cameraTrack, ActorTimeline rootTrack, float time)
        {
            if (!camera) return (TimelineMath.Sample(rootTrack, time).Position, Vector3.Zero);
            var pose = TimelineMath.SampleCameraMotion(cameraTrack, time);
            return (pose.Position, pose.LookAt);
        }

        (Vector3 Position, Vector3 LookAt)[] Samples() =>
            sampleTimes.Select(time => Sample(controller.CameraTimeline, controller.ActorTimeline, time)).ToArray();

        static float Error(IEnumerable<Vector3> actual, IEnumerable<Vector3> original) =>
            actual.Zip(original).Max(pair => Vector3.Distance(pair.First, pair.Second));
    }

    private static bool Near(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) < 1e-9f;
    private static void Check(bool ok, string evidence)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {evidence}");
        if (!ok) Environment.ExitCode = 1;
    }
}
