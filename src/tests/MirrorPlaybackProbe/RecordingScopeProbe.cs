using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using TimelineRecorder.Recording;
using TimelineRecorder.Ui;

internal static class RecordingScopeProbe
{
    internal static void Run()
    {
        var gaze = new GazeFixture();
        var game = new TestGame();
        using var editor = game.CreateEditor(gaze: gaze);
        var actor = editor.AddActorWorkspaceEntry(new ActorBinding { GameObjectId = 71, EntityId = 71, Name = "Source" });
        editor.SelectActorWorkspaceEntry(actor.Id);
        int scans = 0;
        editor.ReadNativeSceneVfx = _ => { scans++; return null; };

        editor.StartActorWorkspaceRecord();
        Require(editor.IsActorWorkspaceRecording && !editor.IsSceneVfxRecording, "ordinary recording starts the actor take alone");
        gaze.Sample = new ActorGazePose
        {
            Channels = 2, ResolvedObjectChannels = 2, HeadEnabled = true, HeadTarget = Vector3.UnitX,
            HeadNativeMode = 1, HeadNativeTargetId = 546
        };
        editor.Update(.10f);
        Require(editor.MiniGazeKeyframes(actor).Any(key => key.Channel == ActorGazeChannel.Head && key.Enabled),
            "head key is visible in the mini recorder after a missing first sample");
        gaze.Sample = null;
        editor.Update(.1f);
        gaze.Sample = new ActorGazePose
        {
            Channels = 7, HeadEnabled = true, HeadTarget = Vector3.UnitY, HeadNativeMode = 3,
            EyesEnabled = true, EyesTarget = Vector3.UnitZ, TorsoEnabled = true, TorsoTarget = new(1, 2, 3)
        };
        editor.Update(.10f);
        gaze.Sample = null;
        editor.StopActorWorkspaceRecord();

        var keys = actor.AnimationTimeline.GazeKeyframes;
        Require(keys.Any(key => key.Channel == ActorGazeChannel.Head && key.Target == Vector3.UnitX && key.NativeMode == 3 && key.NativeTargetId == 0) &&
            keys.Any(key => key.Channel == ActorGazeChannel.Head && key.Target == Vector3.UnitY) &&
            keys.Any(key => key.Channel == ActorGazeChannel.Eyes && key.Target == Vector3.UnitZ) &&
            keys.Any(key => key.Channel == ActorGazeChannel.Torso && key.Target == new Vector3(1, 2, 3)),
            "first, middle and final read gaps preserve all successful gaze samples");
        Require(scans == 0 && editor.SceneObjects.Count == 0, "actor recording never requests the world-scan callback");

        editor.StartSceneVfxRecording();
        editor.Update(.10f);
        Require(editor.IsSceneVfxRecording && scans == 1, "explicit scene capture requests the world-scan callback");
        editor.StartActorWorkspaceRecord();
        editor.Update(.10f);
        editor.StopActorWorkspaceRecord();
        editor.Update(.10f);
        Require(editor.IsSceneVfxRecording && scans == 3, "stopping actor recording leaves explicit scene capture running");
        editor.StopSceneVfxRecording();
        editor.Update(.10f);
        Require(scans == 3, "stopping scene capture releases the world-scan callback");
        Console.WriteLine("PASS ordinary take, independent scene detection and retained three-channel gaze keys");
        VerifyAssemblySelection(new DirectorSceneObjectTools(editor, null!, new()));
        VerifyEyePlayback();
        VerifyLegacyGazeAndSceneOffset(editor, gaze);
    }

    private static void VerifyEyePlayback()
    {
        int writes = 0;
        var state = new Dictionary<UiConfigOption, uint>
        {
            [UiConfigOption.GroupPoseEyelidTracking] = 25,
            [UiConfigOption.GroupPoseEnableEyelidManulOpening] = 0,
            [UiConfigOption.GroupPoseEyelidOpeningL] = 100,
            [UiConfigOption.GroupPoseEyelidOpeningR] = 100
        };
        var client = DispatchProxy.Create<IClientState, TestGame.GameProxy>();
        ((TestGame.GameProxy)(object)client).Call = (method, _) => method.Name == "get_IsGPosing";
        var config = DispatchProxy.Create<IGameConfig, TestGame.GameProxy>();
        ((TestGame.GameProxy)(object)config).Call = (method, args) =>
        {
            if (method.Name == "TryGet") { args[1] = state[(UiConfigOption)args[0]!]; return true; }
            if (method.Name == "Set") { state[(UiConfigOption)args[0]!] = (uint)args[1]!; writes++; }
            return null;
        };
        using var driver = new NativeEyeDriver(client, config);
        var natural = new NativeEyeKeyframe { Tracking = true, TrackingIntensity = 25, LeftOpening = 17, RightOpening = 22 };
        for (int frame = 0; frame < 50; frame++) Require(driver.TryApplyTimeline(natural), "passive eye playback");
        Require(writes == 0, "ambient eye parameters are never written by playback");
        var explicitOpening = new NativeEyeKeyframe { ManualOpening = true, LeftOpening = 50, RightOpening = 65 };
        for (int frame = 0; frame < 50; frame++) Require(driver.TryApplyTimeline(explicitOpening), "authored eye playback");
        Require(writes == 4 && state[UiConfigOption.GroupPoseEyelidOpeningL] == 50, "an unchanged manual frame writes just once");
        Require(driver.TryApplyTimeline(natural) && driver.TryApplyTimeline(natural) &&
            writes == 8 && state[UiConfigOption.GroupPoseEnableEyelidManulOpening] == 0, "ambient key releases explicit control once");

        var timeline = new ActorAnimationTimeline
        {
            NativeEyeKeyframes =
            [
                new() { Time = 0, Tracking = true, TrackingIntensity = 40, LiveTrackingOverride = true },
                new() { Time = 1, Tracking = true, TrackingIntensity = 5, LeftOpening = 0, RightOpening = 0 }
            ]
        };
        Require(TimelineMath.SampleNativeEye(timeline, .5f, out var eye) && eye.LiveTrackingOverride &&
            eye.TrackingIntensity == 40, "explicit tracking survives sampling without blending with ambient blink");
        Console.WriteLine("PASS ambient eyelids are untouched, explicit eye key writes once, release and track mode survive replay");
    }

    private static void VerifyLegacyGazeAndSceneOffset(TimelineController editor, GazeFixture gaze)
    {
        var actor = editor.SelectedActorWorkspaceEntry!;
        actor.AnimationTimeline.GazeKeyframes.Add(new()
        {
            Id = "saved-look-point", Channel = ActorGazeChannel.Head, Time = 1, Enabled = true,
            NativeMode = 1, NativeTargetId = 928, Target = new(5, 6, 7)
        });
        editor.LoadSelectedWorkspaceEntryToEditors();
        editor.SetActorGazeCurrentTime(1, preview: true);
        Require(gaze.Applied is { HeadEnabled: true, HeadNativeMode: 3 } pose &&
            pose.HeadTarget == new Vector3(5, 6, 7), "a saved look point still applies when a legacy native target ID is gone");

        SceneObjectFrame At(float time, float x) => new()
        {
            Time = time, Value = new() { Position = new(x, 0, 0), Rotation = Quaternion.Identity, Scale = Vector3.One, Color = Vector4.One },
        };
        editor.ImportSceneObjects([
            new() { Name = "A", Kind = SceneObjectKind.Model, Path = "bg/a.mdl", Initial = At(0, 1),
                Keys = [At(1, 1), At(2, 2)], Cues = [new() { Time = 1 }, new() { Time = 3, Start = false }] },
            new() { Name = "B", Kind = SceneObjectKind.Model, Path = "bg/b.mdl", Initial = At(0, 7),
                Keys = [At(1, 7), At(2, 8)] },
            new() { Name = "C", Kind = SceneObjectKind.Model, Path = "bg/c.mdl", Initial = At(0, 80),
                Keys = [At(1, 80)] }
        ]);
        var a = editor.SceneObjects.Single(entry => entry.Name == "A");
        var b = editor.SceneObjects.Single(entry => entry.Name == "B");
        var c = editor.SceneObjects.Single(entry => entry.Name == "C");
        var boxed = new HashSet<string>
        {
            TimelineController.SceneKeyToken(a.Id, "scene-transform", a.Keys[0].Id),
            TimelineController.SceneKeyToken(b.Id, "scene-transform", b.Keys[1].Id)
        };
        Require(editor.OffsetSceneObjectTracks(a.Id, boxed, new(3, 2, -1)), "whole scene offset accepts boxed tracks");
        Require(a.Initial.Value.Position == new Vector3(4, 2, -1) && a.Keys[1].Value.Position == new Vector3(5, 2, -1) &&
            b.Initial.Value.Position == new Vector3(10, 2, -1) && b.Keys[0].Value.Position == new Vector3(10, 2, -1) &&
            c.Keys[0].Value.Position == new Vector3(80, 0, 0) && a.Cues[1].Time == 3 && !a.Cues[1].Start,
            "all selected tracks keep shape, unselected tracks and event timing stay in place");
        editor.UndoTimelineEdit();
        Require(a.Initial.Value.Position == Vector3.UnitX && a.Keys[1].Value.Position == new Vector3(2, 0, 0) &&
            b.Initial.Value.Position == new Vector3(7, 0, 0), "one undo restores all selected tracks, including initial positions");
        Console.WriteLine("PASS recorded gaze playback with stale target and whole-track scene translation with undo");
    }

    private static unsafe void VerifyAssemblySelection(DirectorSceneObjectTools panel)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var draw = typeof(DirectorSceneObjectTools).GetMethod("DrawAssemblyMemberSelection", members)!;
        var selection = (HashSet<string>)typeof(DirectorSceneObjectTools).GetField("assemblySelection", members)!.GetValue(panel)!;
        SceneObjectEntry[] entries = Enumerable.Range(0, 4).Select(i => new SceneObjectEntry { Name = $"Object {i}" }).ToArray();
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(640, 480);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            Vector2 origin = default;
            float row = 0;
            Frame(Vector2.Zero, false, false);
            Frame(Vector2.Zero, false, false);
            var first = origin + new Vector2(18, row * .5f);
            var third = origin + new Vector2(140, row * 2.5f);
            Frame(first, false, true);
            Frame(first, true, true);
            Frame(third, true, true);
            Frame(third, false, true);
            Require(selection.SetEquals(entries.Take(3).Select(entry => entry.Id)), "Shift-drag selects only intersected rows");

            selection.Clear();
            Frame(first, false, false);
            Frame(first, true, false);
            Frame(first, false, false);
            var last = origin + new Vector2(18, row * 3.5f);
            Frame(last, false, true);
            Frame(last, true, true);
            Frame(last, false, true);
            Require(selection.SetEquals(entries.Select(entry => entry.Id)), "Shift-click adds the contiguous range from the anchor");
            Console.WriteLine("PASS ImGui object-group Shift drag and Shift click");

            void Frame(Vector2 mouse, bool down, bool shift)
            {
                io.AddKeyEvent(ImGuiKey.LeftShift, shift);
                io.AddMousePosEvent(mouse.X, mouse.Y);
                io.AddMouseButtonEvent(0, down);
                io.DeltaTime = 1f / 60;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(40, 40), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(390, 200), ImGuiCond.Always);
                ImGui.Begin("Assembly selection fixture", ImGuiWindowFlags.NoTitleBar);
                if (ImGui.BeginChild("fixture members", new(320, 110), false))
                {
                    origin = ImGui.GetCursorScreenPos();
                    row = ImGui.GetTextLineHeightWithSpacing();
                    draw.Invoke(panel, [entries]);
                }
                ImGui.EndChild();
                ImGui.End();
                ImGui.Render();
            }
        }
        finally { ImGui.DestroyContext(context); }
    }

    private static void Require(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException(scenario);
    }

    private sealed class GazeFixture : IActorGazeDriver
    {
        internal ActorGazePose? Sample { get; set; }
        public string Status => "";
        public bool IsGPosing => false;
        public bool IsAvailable => true;
        public bool TryRead(ActorBinding binding, out ActorGazePose pose)
        {
            pose = Sample ?? new();
            return Sample != null;
        }
        internal ActorGazePose? Applied { get; private set; }
        public bool TryApply(ActorBinding binding, ActorGazePose pose) { Applied = pose; return true; }
        public void Update() { }
        public void Reset(ActorBinding binding) { }
        public void ResetAll() { }
        public void Dispose() { }
    }
}
