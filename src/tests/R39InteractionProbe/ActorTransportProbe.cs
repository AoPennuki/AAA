#nullable enable
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class ActorTransportProbe
{
    internal static void Verify()
    {
        VerifyStaticRootStops();
        VerifyIndependentStaticLoop();
        VerifyWorkspaceGlobalLoop();
        VerifyLoopEvents(director: false, selectedOnly: false);
        VerifyLoopEvents(director: false, selectedOnly: true);
        VerifyLoopEvents(director: true, selectedOnly: false);
    }

    private static void VerifyStaticRootStops()
    {
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = ActorToolkitProbe.Create(root);
        controller.AddActorWorkspaceEntry(Binding(7));
        var position = new Vector3(41, 2, 3);
        controller.ActorTimeline.Keyframes.Add(new() { Id = "static-root", Position = position });
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.PlayActorWorkspace();
        controller.Update(.1f);
        Check(!controller.IsActorWorkspacePlaying && controller.DirectorCurrentTime == 0 && root.LastApplied?.Position == position,
            $"single-frame root playback applies the pose and releases transport: playing={controller.IsActorWorkspacePlaying}, position={root.LastApplied?.Position}");
    }

    private static void VerifyIndependentStaticLoop()
    {
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = ActorToolkitProbe.Create(root);
        var staticActor = controller.AddActorWorkspaceEntry(Binding(7));
        staticActor.LoopPlayback = true;
        controller.ActorTimeline.Keyframes.Add(new() { Id = "static-root", Position = new(20, 0, 0) });
        controller.AddActorWorkspaceEntry(Binding(8));
        AddRootMotion(controller.ActorTimeline);
        controller.PlayActorWorkspace();
        controller.Update(.7f);
        controller.Update(.4f);
        Check(!controller.IsActorWorkspacePlaying && controller.DirectorCurrentTime == 1 && root.LastApplied?.Position.X == 10,
            $"static actor loop does not keep the whole workspace running: playing={controller.IsActorWorkspacePlaying}, time={controller.DirectorCurrentTime}");
    }

    private static void VerifyWorkspaceGlobalLoop()
    {
        var root = new CameraHandoffProbe.RecordingRoot();
        using var controller = ActorToolkitProbe.Create(root);
        var first = controller.AddActorWorkspaceEntry(Binding(7));
        AddRootMotion(controller.ActorTimeline);
        var second = controller.AddActorWorkspaceEntry(Binding(8));
        AddRootMotion(controller.ActorTimeline);
        controller.LoopDirectorPlayback = true;
        controller.PlayActorWorkspace();
        controller.Update(.7f);
        controller.Update(.4f);
        Check(controller.IsActorWorkspacePlaying && controller.DirectorCurrentTime == 0 &&
            root.LastApplied?.Position == Vector3.Zero && !first.LoopPlayback && !second.LoopPlayback,
            $"global workspace loop returns to the opening pose without setting per-actor switches: time={controller.DirectorCurrentTime}");
    }

    private static void VerifyLoopEvents(bool director, bool selectedOnly)
    {
        var animation = new AnimationDriver();
        using var controller = ActorToolkitProbe.Create(animation: animation);
        controller.ActorAnimationPlaybackSpeed = 1.25f;
        var looping = controller.AddActorWorkspaceEntry(Binding(7));
        looping.LoopPlayback = true;
        looping.LoopDuration = 1;
        controller.ActorAnimationTimeline.Keyframes.AddRange([
            new() { Id = "base-start", ActionTimelineId = 101 },
            new() { Id = "base-start-next", ActionTimelineId = 102, Time = .0625f },
            new() { Id = "base-tail", ActionTimelineId = 103, Time = 1.1875f },
            new() { Id = "blend-tail", ActionTimelineId = 104, Time = 1.25f, Slot = 7, Blend = true },
            new() { Id = "legacy-lip-tail", ActionTimelineId = 105, Time = 1.25f, Slot = 7 },
        ]);
        controller.ActorAnimationTimeline.LipKeyframes.Add(new() { Id = "lip-tail", Time = 1.25f, ActionTimelineId = 106 });
        AddRootMotion(controller.ActorTimeline, 2);
        controller.AddActorWorkspaceEntry(Binding(8));
        controller.ActorAnimationTimeline.Keyframes.Add(new() { Id = "peer", ActionTimelineId = 201, Time = 1.25f });
        AddRootMotion(controller.ActorTimeline, 2);
        controller.SelectActorWorkspaceEntry(looping.Id);
        if (director) controller.PlayDirector();
        else if (selectedOnly) controller.PlaySelectedActorWorkspace();
        else controller.PlayActorWorkspace();
        controller.Update(.9f);
        animation.Calls.Clear();
        controller.Update(.2f);

        var actual = animation.Calls.Where(call => call.Actor == 7).Select(call => call.Action).ToArray();
        bool peer = animation.Calls.Any(call => call.Actor == 8 && call.Action == 201);
        Check(actual.SequenceEqual(new ushort[] { 103, 104, 106, 101, 102 }) && peer == !selectedOnly,
            $"actor loop dispatches tail and opening events in order: director={director}, selectedOnly={selectedOnly}, looping={string.Join(',', actual)}, peer={peer}");
    }

    private static void AddRootMotion(ActorTimeline timeline, float end = 1)
    {
        timeline.Keyframes.AddRange([
            new() { Id = "start", Position = Vector3.Zero },
            new() { Id = "end", Time = end, Position = new(10, 0, 0) }
        ]);
    }

    private static ActorBinding Binding(ushort id) => new() { GameObjectId = id, ObjectIndex = id, Name = $"role-{id}" };

    private static void Check(bool pass, string evidence)
    {
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {evidence}");
        if (!pass) Environment.ExitCode = 1;
    }

    private sealed class AnimationDriver : IActorAnimationDriver
    {
        internal List<(ulong Actor, ushort Action)> Calls { get; } = new();
        public string Status => string.Empty;
        public bool TryRead(ActorBinding binding, out ActorAnimationKeyframe frame) { frame = new(); return false; }
        public bool TryReadAll(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames) { frames = []; return false; }
        public bool TryApply(ActorBinding binding, ActorAnimationKeyframe frame)
        {
            Calls.Add((binding.GameObjectId, frame.ActionTimelineId));
            return true;
        }
        public bool TryApplyOverallSpeed(ActorBinding binding, float speed) => true;
        public bool TryApplySpeed(ActorBinding binding, uint slot, float speed) => true;
        public bool TryReset(ActorBinding binding) => true;
        public void ResetAll() { }
    }
}
