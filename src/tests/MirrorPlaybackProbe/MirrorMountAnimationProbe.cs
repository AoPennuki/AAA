using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

internal static class MirrorMountAnimationProbe
{
    internal static void Verify()
    {
        const ulong targetId = 84;
        var game = new TestGame { ModelsReady = true };
        game.OwnForNetworkTest(targetId);
        using var editor = game.CreateEditor();
        var sourceActor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Source" });
        var targetActor = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 84, GameObjectId = targetId, Name = "Mirror" });
        using var source = new AaaMirrorActorSource(editor, sourceActor, _ => null);
        Require(source.TryCaptureProfile(Guid.NewGuid(), "map", "rig", [], out var profile), "capture appearance");
        var time = new ManualClock();
        var target = editor.CreateMirrorActorOutput(targetActor, hasAnimation: _ => true, clock: time);
        Require(target.TryBeginProfile(AaaMirrorPayloads.ReadAppearance(profile!)), "attach mirror");
        try
        {
            Require(Apply(40, new(0, 0, 1)) && game.AppliedActions.GetValueOrDefault(targetId) == 40,
                "play initial unmounted animation");
            game.MountReady = false;
            Require(!Apply(41, new(4, 55, 1)), "allow mount to become ready briefly");
            time.Tick = 749;
            Require(!Apply(41, new(4, 56, .5f)) && game.AppliedActions[targetId] == 40,
                "mount clip and speed changes do not end the summon grace early");
            time.Tick = 750;
            Require(Apply(41, new(4, 56, .5f)) && game.AppliedActions[targetId] == 41,
                "a mount still unavailable at the deadline cannot freeze the rider's animation");
            game.MountReady = true;
            time.Tick = 800;
            Require(Apply(41, new(4, 56, .5f)) && game.MountFrames[targetId] == new ActorMountFrame(4, 56, .5f),
                "a late mount still receives its animation");
            Require(Apply(42, new(0, 0, 1)) && game.AppliedActions[targetId] == 42 && game.Mounts[targetId] == 0,
                "dismount resumes ordinary rider playback");
        }
        finally
        {
            target.Release();
        }
        Console.WriteLine("PASS delayed mount cannot hold rider animation beyond its grace period.");

        bool Apply(ushort id, ActorMountFrame mount) => target.TryApplyState(new(), [new() { ActionTimelineId = id }],
            true, [], null, null, [], null, 0, allowPartial: false, mount: mount);
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal long Tick { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Tick;
    }
}
