#nullable enable
using System.Numerics;
using System.Reflection;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

public static class RootSourceProbe
{
    internal static void Verify()
    {
        VerifyWorkspaceRecording(selectedOnly: false, secondReadable: true);
        VerifyWorkspaceRecording(selectedOnly: false, secondReadable: false);
        VerifyWorkspaceRecording(selectedOnly: true, secondReadable: true);
        VerifyWorkspaceRecording(selectedOnly: false, secondReadable: true, switchEditor: true);
        VerifyWorkspaceRecording(selectedOnly: true, secondReadable: true, switchEditor: true);
        foreach (bool workspace in new[] { false, true })
        {
            var before = Record(workspace, recordReference: false);
            var after = Record(workspace, recordReference: true);
            Console.WriteLine($"root switches workspace={workspace} legacyTravel={before.Travel:F3} continuedTravel={after.Travel:F3} yaw={after.Yaw:F3} tiltError={after.TiltError:F6} playbackError={after.PlaybackError:F6} keys={after.KeyCount}");
            if (before.Travel > .1f || MathF.Abs(after.Travel - 6) > .005f ||
                MathF.Abs(after.Yaw - .6f) > .005f || after.TiltError > .001f || after.KeyCount < 15 ||
                after.PlaybackError > .005f)
                Environment.ExitCode = 1;
        }
    }

    private static void VerifyWorkspaceRecording(bool selectedOnly, bool secondReadable, bool switchEditor = false)
    {
        var first = new ActorBinding { Name = "First Actor", ObjectIndex = 42, GameObjectId = 4200 };
        var second = new ActorBinding { Name = "Second Actor", ObjectIndex = 43, GameObjectId = 4300 };
        var driver = new WorkspaceRootReader(first, second) { SecondReadable = secondReadable };
        using var controller = new TimelineController(Stub<ICameraDriver>(), driver, Stub<IActorAnimationDriver>(),
            Stub<IActorGazeDriver>(), Stub<ICameraDofDriver>(), Stub<IActorVfxDriver>(), Path.GetTempPath(),
            Stub<IPluginLog>(), new NativeEyeDriver(Stub<IClientState>(), Stub<IGameConfig>()));
        var firstRole = controller.AddActorWorkspaceEntry(first);
        var secondRole = controller.AddActorWorkspaceEntry(second);
        controller.SelectActorWorkspaceEntry(firstRole.Id);
        secondRole.RootTimeline.Keyframes.Add(new() { Id = "old-root", Position = new Vector3(-42, 0, 0) });
        controller.SyncActorAnimationWithActorRecording = false;
        controller.SyncActorGazeWithActorRecording = false;
        controller.SyncCameraWithActorRecording = false;
        controller.RootRecordingDiagnosticsEnabled = false;
        if (selectedOnly) controller.StartSelectedActorWorkspaceRecord();
        else controller.StartActorWorkspaceRecord();

        bool startBinding = controller.CurrentActorBinding?.GameObjectId == first.GameObjectId;
        int wrongBindingFrames = 0;
        for (int frame = 1; frame <= 60; frame++)
        {
            driver.Step = frame;
            if (switchEditor && frame == 31) controller.SelectActorWorkspaceEntry(secondRole.Id);
            controller.Update(1f / 60f);
            var editing = switchEditor && frame >= 31 ? second : first;
            if (controller.CurrentActorBinding?.GameObjectId != editing.GameObjectId) wrongBindingFrames++;
        }
        controller.StopActorWorkspaceRecord();

        bool viewport = controller.TryReadViewportRoot(out var current) &&
            MathF.Abs(current.Position.X - (switchEditor ? 32 : 16)) < .0001f;
        bool firstRecorded = MathF.Abs(TimelineMath.Sample(firstRole.RootTimeline, 1).Position.X - 16) < .0001f;
        bool secondRecorded = MathF.Abs(TimelineMath.Sample(secondRole.RootTimeline, 1).Position.X - 32) < .0001f;
        bool oldSecond = secondRole.RootTimeline.Keyframes is [{ Id: "old-root", Position.X: -42 }];
        bool expectSecond = !selectedOnly && secondReadable;
        string expectedStatus = selectedOnly ? "根位移成功采集 1/1" :
            secondReadable ? "根位移成功采集 2/2" : "根位移成功采集 1/2";
        bool status = controller.ActorRecordingStatus.Contains(expectedStatus, StringComparison.Ordinal) &&
            (selectedOnly || secondReadable || controller.ActorRecordingStatus.Contains(second.Name, StringComparison.Ordinal));
        bool passed = startBinding && wrongBindingFrames == 0 && viewport && firstRecorded &&
            secondRecorded == expectSecond && oldSecond != expectSecond && status;
        string details = $"workspace roots selectedOnly={selectedOnly} secondReadable={secondReadable} switchEditor={switchEditor} startBinding={startBinding} wrongBindingFrames={wrongBindingFrames} viewport={viewport} firstRecorded={firstRecorded} secondRecorded={secondRecorded} oldSecond={oldSecond} status={status}";
        Console.WriteLine(switchEditor ? $"{(passed ? "PASS" : "FAIL")} {details}" : details);
        if (!passed) Environment.ExitCode = 1;
    }

    private static (float Travel, float Yaw, float TiltError, float PlaybackError, int KeyCount) Record(bool workspace, bool recordReference)
    {
        var binding = new ActorBinding { Name = "Native Source Probe", ObjectIndex = 42, GameObjectId = 4200 };
        var driver = new RootReader(binding, recordReference);
        using var controller = new TimelineController(Stub<ICameraDriver>(), driver, Stub<IActorAnimationDriver>(),
            Stub<IActorGazeDriver>(), Stub<ICameraDofDriver>(), Stub<IActorVfxDriver>(), Path.GetTempPath(),
            Stub<IPluginLog>(), new NativeEyeDriver(Stub<IClientState>(), Stub<IGameConfig>()));
        var actor = controller.AddActorWorkspaceEntry(binding);
        controller.SyncActorAnimationWithActorRecording = false;
        controller.SyncActorGazeWithActorRecording = false;
        controller.SyncCameraWithActorRecording = false;
        controller.RootRecordingDiagnosticsEnabled = true;
        if (workspace) controller.StartActorWorkspaceRecord();
        else controller.StartActorRecord();
        if (workspace ? !controller.IsActorWorkspaceRecording : !controller.IsActorRecording)
            throw new InvalidOperationException($"Root probe could not start: {controller.ActorRecordingStatus}");
        for (int i = 1; i <= 60; i++)
        {
            driver.Step = i;
            controller.Update(1f / 60);
        }
        if (workspace) controller.StopActorWorkspaceRecord();
        else controller.StopActorRecord();
        var keys = actor.RootTimeline.Keyframes;
        var final = keys[^1];
        var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .6f) * RootReader.Tilt;
        float tilt = MathF.Max(0, 1f - MathF.Abs(Quaternion.Dot(expected, final.ModelRotation ?? Quaternion.Identity)));
        float playbackError = 0f;
        for (int i = 0; i <= 120; i++)
        {
            float time = i / 120f;
            var played = TimelineMath.Sample(actor.RootTimeline, time);
            playbackError = MathF.Max(playbackError, MathF.Abs(played.Position.X - (10 + time * 6)));
        }
        return (final.Position.X - keys[0].Position.X, final.Rotation, tilt, playbackError, keys.Count);
    }

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, NullProxy>();

    public class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method == null) return null;
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
                if (parameters[i].IsOut && parameters[i].ParameterType.GetElementType() is { IsValueType: true } type)
                    args![i] = Activator.CreateInstance(type);
            return method.ReturnType != typeof(void) && method.ReturnType.IsValueType
                ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    private sealed class WorkspaceRootReader(ActorBinding first, ActorBinding second) : IActorRootDriver
    {
        internal int Step { get; set; }
        internal bool SecondReadable { get; init; }
        public string Status => "";
        public ActorBinding CurrentBinding { get; private set; } = first;
        public IReadOnlyList<ActorBinding> EnumerateActors() => [first, second];
        public bool TryBindCurrentTarget() => TryBindActor(first);
        public bool TryBindActor(ActorBinding target)
        {
            CurrentBinding = target;
            return true;
        }
        public bool TryRead(out ActorRootKeyframe frame)
        {
            bool isFirst = CurrentBinding.GameObjectId == first.GameObjectId;
            frame = new()
            {
                Position = new Vector3(isFirst ? 10 + Step * .1f : 20 + Step * .2f, 0, 0),
            };
            return isFirst || SecondReadable;
        }
        public bool TryApply(ActorBinding target, ActorRootKeyframe frame) => true;
        public bool TryReset(ActorBinding target) => true;
        public void ResetAll() { }
        public void ForgetSceneState() { }
    }

    private sealed class RootReader(ActorBinding binding, bool withReference) : IActorRootDriver
    {
        internal static readonly Quaternion Tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f);
        internal int Step { get; set; }
        public string Status => "";
        public ActorBinding CurrentBinding => binding;
        public ActorRootReadSource CurrentReadSource { get; private set; }
        public IReadOnlyList<ActorBinding> EnumerateActors() => [binding];
        public bool TryBindCurrentTarget() => true;
        public bool TryBindActor(ActorBinding target) => binding.GameObjectId == target.GameObjectId;
        public bool TryRead(out ActorRootKeyframe frame) => TryReadForRecording(out frame, out _);
        public bool TryReadForRecording(out ActorRootKeyframe frame, out ActorRootRecordingReference? reference)
        {
            bool drawn = Step % 2 == 0;
            CurrentReadSource = drawn ? ActorRootReadSource.NativeDrawObject : ActorRootReadSource.NativeGameObject;
            var logical = new Vector3(Step * .1f, 0, 0);
            float yaw = Step * .01f;
            reference = withReference ? new(logical, yaw) : null;
            frame = new()
            {
                Position = logical + new Vector3(drawn ? 10 : 0, 0, 0),
                Rotation = yaw,
                ModelRotation = drawn ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Tilt : null,
            };
            return true;
        }
        public bool TryApply(ActorBinding target, ActorRootKeyframe frame) => true;
        public bool TryReset(ActorBinding target) => true;
        public void ResetAll() { }
        public void ForgetSceneState() { }
    }
}
