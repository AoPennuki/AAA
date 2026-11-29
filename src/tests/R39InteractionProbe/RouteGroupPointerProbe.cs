#nullable enable
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using TimelineRecorder.Ui;

internal static class RouteGroupPointerProbe
{
    internal static unsafe void Verify()
    {
        VerifySceneScrub();
        VerifyCutKeyClicks(camera: true);
        VerifyCutKeyClicks(camera: false);
        foreach (bool camera in new[] { false, true })
        {
            using var controller = ActorToolkitProbe.Create(new CameraHandoffProbe.RecordingRoot());
            var actor = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 7, GameObjectId = 74, Name = "route" });
            string[] ids = ["first", "last"];
            string[] members = camera
                ? ids.Select(id => "camera:" + id).ToArray()
                : ids.Select(id => TimelineKeyReference.Actor(actor.Id, "root", id)).ToArray();
            for (int i = 0; i < ids.Length; i++)
            {
                float time = 1 + i * 3;
                if (camera)
                    controller.CameraTimeline.Keyframes.Add(new() { Id = ids[i], Time = time, Position = new(i, 2, 3),
                        LookAt = new(i, 2, 4), Fov = .7f, Distance = 1 });
                else
                    controller.ActorTimeline.Keyframes.Add(new() { Id = ids[i], Time = time, Position = new(i, 0, 0) });
            }
            if (!camera) controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
            if (!controller.CreateTimelineKeyGroup(members))
                throw new InvalidOperationException("Could not create the route group fixture.");
            var group = controller.TimelineKeyGroups.Single();
            var state = new DirectorConsoleState
            {
                Selection = camera ? DirectorSelectionKind.Camera : DirectorSelectionKind.Actor,
                SelectedActorId = camera ? null : actor.Id,
                Grid = TimelineGrid.Off
            };
            var timeline = new DirectorTimelinePanel(controller, state,
                new DirectorTransportPanel(controller, new PluginWindow(controller, null!), state));
            var context = ImGui.CreateContext();
            try
            {
                var io = ImGui.GetIO();
                io.IniFilename = null;
                io.DisplaySize = new(1500, 850);
                io.Fonts.AddFontDefault();
                io.Fonts.Build();
                Frame(Vector2.Zero);
                Frame(Vector2.Zero);
                var (min, max) = Bounds(group.Color);
                // One quarter of the way across the group is clear of both end keys and its title.
                var start = new Vector2(min.X + (max.X - min.X) * .25f, (min.Y + max.Y) * .5f);
                float before = controller.DirectorCurrentTime;
                Drag(start);
                float first = Time(members[0]), last = Time(members[1]);
                bool moved = first > 1.2f && Math.Abs((last - first) - 3) < .001f;
                bool stablePlayhead = Math.Abs(controller.DirectorCurrentTime - before) < .001f;
                bool undo = false, redo = false, single = false;
                if (moved)
                {
                    controller.UndoTimelineEdit();
                    undo = At(members[0], 1) && At(members[1], 4);
                    controller.RedoTimelineEdit();
                    redo = At(members[0], first) && At(members[1], last);
                    controller.UndoTimelineEdit();
                    Frame(Vector2.Zero);
                    (min, max) = Bounds(group.Color);
                    // The border sits 4 px outside the drawn 16 px-wide key.
                    Drag(new Vector2(min.X + 12, (min.Y + max.Y) * .5f));
                    single = Time(members[0]) > 1.2f && At(members[1], 4);
                }
                bool passed = moved && stablePlayhead && undo && redo && single;
                Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {(camera ? "camera" : "root")} group body: {first:F3}/{last:F3}, playhead={stablePlayhead}, undo={undo}, redo={redo}, single={single}");
                if (!passed) Environment.ExitCode = 1;

                if (single)
                {
                    controller.UndoTimelineEdit();
                    string[] adjacent = ["adjacent-start", "adjacent-end"];
                    for (int i = 0; i < adjacent.Length; i++)
                    {
                        float time = 5 + i * 2;
                        if (camera)
                            controller.CameraTimeline.Keyframes.Add(new() { Id = adjacent[i], Time = time,
                                Position = new(i, 2, 3), LookAt = new(i, 2, 4), Fov = .7f, Distance = 1 });
                        else
                            controller.ActorTimeline.Keyframes.Add(new() { Id = adjacent[i], Time = time, Position = new(i, 0, 0) });
                    }
                    if (!camera) controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
                    var neighborKeys = adjacent.Select(id => camera ? "camera:" + id : TimelineKeyReference.Actor(actor.Id, "root", id)).ToArray();
                    if (!controller.CreateTimelineKeyGroup(neighborKeys))
                        throw new InvalidOperationException("Could not create the adjacent route group fixture.");
                    Frame(Vector2.Zero);
                    (min, max) = Bounds(group.Color);
                    start = new Vector2(min.X + (max.X - min.X) * .25f, (min.Y + max.Y) * .5f);
                    Drag(start, 220);
                    bool blockedBody = At(members[0], 1) && At(members[1], 4);
                    if (!blockedBody) controller.UndoTimelineEdit();
                    Frame(Vector2.Zero);
                    (min, max) = Bounds(group.Color);
                    var edge = new Vector2(max.X, (min.Y + max.Y) * .5f);
                    Drag(edge, 240);
                    bool blockedEdge = At(members[0], 1) && At(members[1], 4);
                    if (!blockedEdge) controller.UndoTimelineEdit();
                    Frame(Vector2.Zero);
                    (min, max) = Bounds(group.Color);
                    edge = new Vector2(max.X, (min.Y + max.Y) * .5f);
                    Drag(edge);
                    bool legalStretch = At(members[0], 1) && Time(members[1]) is > 4.2f and < 5f;
                    controller.UndoTimelineEdit();
                    bool restored = At(members[0], 1) && At(members[1], 4) && At(neighborKeys[0], 5) && At(neighborKeys[1], 7);
                    bool conflictPass = blockedBody && blockedEdge && legalStretch && restored;
                    Console.WriteLine($"{(conflictPass ? "PASS" : "FAIL")} {(camera ? "camera" : "root")} group pointer rejects adjacent group overlap: body={blockedBody}, edge={blockedEdge}, legalStretch={legalStretch}, restored={restored}");
                    if (!conflictPass) Environment.ExitCode = 1;

                    float pixelsPerSecond = 94 / (first - 1);
                    foreach (var fps in new[] { 60, 30 })
                    {
                        typeof(DirectorTimelinePanel).GetField("appendAt30Fps", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(timeline, fps == 30);
                        float gap = 1f / fps;
                        Frame(Vector2.Zero);
                        (min, max) = Bounds(group.Color);
                        edge = new Vector2(max.X, (min.Y + max.Y) * .5f);
                        Drag(edge, pixelsPerSecond - 2);
                        float snappedEnd = Time(members[1]);
                        bool snappedBefore = At(members[0], 1) && At(members[1], 5 - gap);
                        if (!At(members[1], 4)) controller.UndoTimelineEdit();
                        Frame(Vector2.Zero);
                        (min, max) = Bounds(controller.TimelineKeyGroups.Single(g => g.Id != group.Id).Color);
                        edge = new Vector2(min.X, (min.Y + max.Y) * .5f);
                        Drag(edge, -pixelsPerSecond + 2);
                        float snappedStart = Time(neighborKeys[0]);
                        bool snappedAfter = At(neighborKeys[0], 4 + gap) && At(neighborKeys[1], 7);
                        if (!At(neighborKeys[0], 5)) controller.UndoTimelineEdit();
                        Frame(Vector2.Zero);
                        (min, max) = Bounds(group.Color);
                        start = new Vector2(min.X + (max.X - min.X) * .25f, (min.Y + max.Y) * .5f);
                        Drag(start, pixelsPerSecond - 2);
                        bool snappedBody = At(members[0], 2 - gap) && At(members[1], 5 - gap);
                        if (!At(members[0], 1)) controller.UndoTimelineEdit();
                        bool snapUndo = At(members[0], 1) && At(members[1], 4) && At(neighborKeys[0], 5);
                        bool snapPass = snappedBefore && snappedAfter && snappedBody && snapUndo;
                        Console.WriteLine($"{(snapPass ? "PASS" : "FAIL")} {(camera ? "camera" : "root")} group edges snap with one edit frame at {fps} fps: end={snappedEnd:F5}, start={snappedStart:F5}, body={snappedBody}, undo={snapUndo}");
                        if (!snapPass) Environment.ExitCode = 1;
                    }
                }

                void Frame(Vector2 mouse, bool? pressed = null)
                {
                    io.AddMousePosEvent(mouse.X, mouse.Y);
                    if (pressed.HasValue) io.AddMouseButtonEvent(0, pressed.Value);
                    io.DeltaTime = 1f / 60;
                    ImGui.NewFrame();
                    ImGui.SetNextWindowPos(new(32, 32), ImGuiCond.Always);
                    ImGui.SetNextWindowSize(new(1370, 700), ImGuiCond.Always);
                    ImGui.Begin("Route group pointer", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove);
                    timeline.Draw(fullscreen: true);
                    ImGui.End();
                    ImGui.Render();
                }

                void Drag(Vector2 point, float pixels = 94)
                {
                    Frame(point);
                    Frame(point, true);
                    Frame(point + new Vector2(pixels * .85f, 0), true);
                    Frame(point + new Vector2(pixels, 0), true);
                    Frame(point + new Vector2(pixels, 0), false);
                }

                float Time(string token) => controller.TryGetTimelineKeyTime(token, out float time)
                    ? time : throw new InvalidOperationException($"Lost route member {token}.");
                bool At(string token, float time) => Math.Abs(Time(token) - time) < .001f;
            }
            finally { ImGui.DestroyContext(context); }
        }
    }

    private static unsafe void VerifyCutKeyClicks(bool camera)
    {
        using var controller = ActorToolkitProbe.Create();
        controller.CameraPlaybackSpeed = 1.3f;
        controller.ActorRootPlaybackSpeed = 1.3f;
        const float cut = 3.75f;
        float guard = MathF.BitDecrement(cut);
        string? actorId = null;
        if (camera)
        {
            var track = controller.CameraTimeline;
            foreach (float time in new[] { guard, cut })
            {
                string suffix = time == guard ? "guard" : "cut";
                track.Keyframes.Add(new() { Id = $"camera-{suffix}", Time = time, LookAt = Vector3.UnitZ });
                track.FovKeyframes.Add(new() { Id = $"fov-{suffix}", Time = time, Fov = .8f });
                track.DistanceKeyframes.Add(new() { Id = $"distance-{suffix}", Time = time, Distance = 2 });
                track.DofKeyframes.Add(new() { Id = $"dof-{suffix}", Time = time, FocusDistance = 5 });
            }
        }
        else
        {
            actorId = controller.AddActorWorkspaceEntry(new() { ObjectIndex = 11, GameObjectId = 801, Name = "Root cut" }).Id;
            controller.ActorTimeline.Keyframes.AddRange([
                new() { Id = "root-guard", Time = guard },
                new() { Id = "root-cut", Time = cut, Interpolation = KeyframeInterpolationMode.Cut }
            ]);
            controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        }
        var state = new DirectorConsoleState
        {
            Selection = camera ? DirectorSelectionKind.Camera : DirectorSelectionKind.Actor,
            SelectedActorId = actorId,
            Grid = TimelineGrid.Off
        };
        var panel = new DirectorTimelinePanel(controller, state,
            new DirectorTransportPanel(controller, new PluginWindow(controller, null!), state));
        var hits = typeof(DirectorTimelinePanel).GetField("keyHits", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1500, 850);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            Frame(Vector2.Zero);
            Frame(Vector2.Zero);
            var results = new List<string>();
            string[] lanes = camera ? ["camera", "fov", "distance", "dof"] : ["root"];
            foreach (string lane in lanes)
            {
                string token = Token(lane, "guard");
                var list = (System.Collections.IEnumerable)hits.GetValue(panel)!;
                var entry = list.Cast<object>().Single(item => (string)item.GetType().GetProperty("Id")!.GetValue(item)! == token);
                var min = (Vector2)entry.GetType().GetProperty("Min")!.GetValue(entry)!;
                var max = (Vector2)entry.GetType().GetProperty("Max")!.GetValue(entry)!;
                var center = (min + max) * .5f;
                Click(center - Vector2.UnitX * 4);
                bool before = state.SelectedTimelineKeys.Contains(token) && SelectedTime() == guard;
                Click(center + Vector2.UnitX * 4);
                bool after = state.SelectedTimelineKeys.Contains(Token(lane, "cut")) && SelectedTime() == cut;
                if (!before || !after) results.Add($"{lane}={before}/{after}");
            }
            string result = results.Count == 0 ? string.Join(", ", lanes) : string.Join(", ", results);
            Console.WriteLine($"{(results.Count == 0 ? "PASS" : "FAIL")} timeline mouse selects both sides of the same ruler coordinate: {result}");
            if (results.Count != 0) Environment.ExitCode = 1;

            string Token(string lane, string suffix) => camera ? $"{lane}:{lane}-{suffix}" :
                TimelineKeyReference.Actor(actorId!, lane, $"{lane}-{suffix}");
            float SelectedTime() => camera ? controller.CameraState.CurrentTime : controller.ActorState.CurrentTime;

            void Click(Vector2 point)
            {
                Frame(point);
                Frame(point, true);
                Frame(point, false);
            }

            void Frame(Vector2 mouse, bool? pressed = null)
            {
                io.AddMousePosEvent(mouse.X, mouse.Y);
                if (pressed.HasValue) io.AddMouseButtonEvent(0, pressed.Value);
                io.DeltaTime = 1f / 60;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(32, 32), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(1370, 700), ImGuiCond.Always);
                ImGui.Begin("Cut key clicks", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove);
                panel.Draw(fullscreen: true);
                ImGui.End();
                ImGui.Render();
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static unsafe void VerifySceneScrub()
    {
        using var controller = ActorToolkitProbe.Create();
        var state = new DirectorConsoleState
        {
            Selection = DirectorSelectionKind.SceneObject,
            ActiveTimelineTrack = "scene-transform",
            Grid = TimelineGrid.Off
        };
        var timeline = new DirectorTimelinePanel(controller, state,
            new DirectorTransportPanel(controller, new PluginWindow(controller, null!), state));
        var canvas = typeof(DirectorTimelinePanel).GetMethod("HandleCanvasInteraction", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1500, 850);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            int activated = 0;
            var atX = new Vector2(460, 150);
            Frame(atX, null);
            Frame(atX, null);
            Frame(atX, true);
            Frame(atX + new Vector2(80, 0), null);
            Frame(atX + new Vector2(80, 0), false);
            bool sampled = controller.DirectorCurrentTime > 1;
            bool pass = sampled && activated == 0 && state.Selection == DirectorSelectionKind.SceneObject &&
                state.ActiveTimelineTrack == "scene-transform";
            Console.WriteLine($"{(pass ? "PASS" : "FAIL")} world object timeline scrub: moved={sampled}, inspector={state.Selection}, switches={activated}");
            if (!pass) Environment.ExitCode = 1;

            void Frame(Vector2 mouse, bool? pressed)
            {
                io.AddMousePosEvent(mouse.X, mouse.Y);
                if (pressed.HasValue) io.AddMouseButtonEvent(0, pressed.Value);
                io.DeltaTime = 1f / 60;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(32, 32), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(1370, 700), ImGuiCond.Always);
                ImGui.Begin("Scene scrub", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove);
                canvas.Invoke(timeline, ["scene_scrub_probe", new Vector2(50, 90), 900f, 10f, 72f, 260f,
                    (Func<float, string?>)(_ => "world"),
                    (Action<float>)(_ => { activated++; state.Selection = DirectorSelectionKind.World; }), state.IsSceneSelection]);
                ImGui.End();
                ImGui.Render();
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static unsafe (Vector2 Min, Vector2 Max) Bounds(uint ink)
    {
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        var draw = ImGui.GetDrawData();
        for (int list = 0; list < draw.CmdListsCount; list++)
        {
            var vertices = new ImDrawListPtr(draw.CmdLists[list]).VtxBuffer;
            for (int i = 0; i < vertices.Size; i++)
            {
                if (vertices.Data[i].Col != ink) continue;
                min = Vector2.Min(min, vertices.Data[i].Pos);
                max = Vector2.Max(max, vertices.Data[i].Pos);
            }
        }
        if (!float.IsFinite(min.X)) throw new InvalidOperationException("The route group border did not draw.");
        return (min, max);
    }
}
