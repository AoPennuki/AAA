using System.Numerics;
using AaaP2p;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

internal static class OwnRootSmoothingProbe
{
    internal static void Verify()
    {
        float standard = Run(1f);
        float smoother = Run(2f);
        Require(standard > smoother && smoother > 0, "higher smoothing changes blend duration");
        Console.WriteLine($"PASS own mirror 20Hz -> 60fps. Normal first subframe {standard:F4}, smoother {smoother:F4}.");
    }

    private static float Run(float smoothing)
    {
        const string layout = "verified-layout";
        const string rig = "fixture-rig";
        var game = new TestGame { ModelsReady = true, SourcePosition = Vector3.Zero };
        using var sourceEditor = game.CreateEditor();
        using var mirrorEditor = game.CreateEditor();
        var actor = sourceEditor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Own actor" });
        using var source = new AaaMirrorActorSource(sourceEditor, actor, _ => null);
        Guid role = Guid.NewGuid();
        Require(source.TryCaptureProfile(role, layout, rig, [], out var profile), "capture source profile");
        var clock = new TickClock();
        using var playback = new AaaRoomPlayback(mirrorEditor, _ => rig, id => id == 42, clock);
        var room = new StarRoom(null);
        room.HostView.ShowOwnPhantom = true;
        var settings = new MirrorRootDisplay(smoothing, Vector3.Zero);
        ActorPacketState? previous = null;
        ActorChange? stale = null;
        long sequence = 0;
        ulong target = 0;
        float lastX = 0, firstSubframe = 0;
        int interpolatedFrames = 0;

        for (int tick = 0; tick <= 75; tick++)
        {
            if (tick <= 60 && tick % 3 == 0)
            {
                game.SourcePosition = new(tick / 3f, 0f, 0f);
                Publish();
            }
            // Once seen version 4, retransmit the previous payload at its old sequence.
            if (tick == 11 && stale != null)
                room.CommitHost(new("change") { Actor = role, Sequence = 2, Change = stale });

            Tick(tick);
            target = mirrorEditor.ActorWorkspaceEntries.Single().Binding.GameObjectId;
            float x = game.Roots[target].X;
            Require(x >= lastX - 1e-5f, $"writer moved backwards at tick {tick}, {lastX} -> {x}");
            Require(x - lastX < .65f, $"output jumped a full sample at tick {tick}");
            if (tick <= 60 && tick % 3 != 0 && x > lastX) interpolatedFrames++;
            if (tick == 4) firstSubframe = x;
            lastX = x;
        }

        Require(game.Roots[target] == new Vector3(20, 0, 0), "stopping converges exactly at zero offset");
        Require(interpolatedFrames >= 36, $"inter-sample output too sparse: {interpolatedFrames}");
        int idleWrites = game.RootWrites;
        Tick(76);
        Require(game.RootWrites == idleWrites, "settled idle does not keep writing");

        game.SourcePosition = new(20, .6f, 1f);
        game.SourceYaw = .85f;
        Publish();
        for (int tick = 77; tick <= 95; tick++) Tick(tick);
        Require(game.Roots[target] == game.SourcePosition && game.Rotations[target] == game.SourceYaw,
            "turn and Y/Z movement converge to the source");

        var offset = new Vector3(-1, .25f, 2);
        settings = settings with { Offset = offset };
        Tick(96);
        Require(game.Roots[target] == game.SourcePosition + offset &&
            room.HostView.Visible.Single().Frame().Root.Position == game.SourcePosition, "manual offset only affects local display");
        settings = settings with { Offset = Vector3.Zero };
        Tick(97);
        Require(game.Roots[target] == game.SourcePosition, "reset local offset without waiting for a new packet");

        room.HostView.ShowOwnPhantom = false;
        clock.SetTick(98);
        playback.Advance(room.HostView, layout, clock.GetUtcNow(), settings);
        Require(mirrorEditor.ActorWorkspaceEntries.Count == 0 && game.Deletions.SequenceEqual([target]),
            "hiding own phantom releases its writer and target");
        return firstSubframe;

        void Publish()
        {
            Require(source.TryCaptureFrame(profile!, false, out var frame), "read source state");
            var next = ActorPacketPort.Encode(profile!, frame!);
            var change = new ActorChange(Packets: ActorPacketPort.Difference(previous, next));
            Require(room.CommitHost(new("change") { Actor = role, Sequence = ++sequence, Change = change }).Type == "ack",
                "authoritative root update");
            if (sequence == 2) stale = change;
            previous = next;
        }

        void Tick(int tick)
        {
            clock.SetTick(tick);
            int before = game.RootWrites;
            Require(playback.Advance(room.HostView, layout, clock.GetUtcNow(), settings) == MirrorActorPlaybackStatus.Current,
                $"mirror playback not current at tick {tick}");
            Require(game.RootWrites - before <= 1, $"multiple writes to one target in tick {tick}");
        }
    }

    private static void Require(bool assertion, string label)
    {
        if (!assertion) throw new InvalidOperationException(label);
    }

    private sealed class TickClock : TimeProvider
    {
        private long timestamp;
        internal void SetTick(int tick) => timestamp = tick * 1000L;
        public override long TimestampFrequency => 60_000L;
        public override long GetTimestamp() => timestamp++;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(timestamp / 60_000d);
    }
}

