using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class MotionBoundaryProbe
{
    private static readonly Vector3 Stationary = new(15, -129.49f, 779.12345f);

    internal static void VerifySamples()
    {
        var failures = new List<string>();
        var bone = new ActorBoneId("j_te_l", 0, ActorBoneSlot.Character);
        var q = Quaternion.CreateFromYawPitchRoll(.72f, .49f, -.3f);
        AaaMappedFrame Mapped(Vector3 position, float yaw) => new(new() { Position = position, Rotation = yaw, ModelRotation = q },
            [], [], true, null, null, [], true, new Dictionary<ActorBoneId, ActorBoneAdjustment>
            { [bone] = new(position, q, Vector3.One) }, true, new Dictionary<ActorBoneId, Vector3> { [bone] = position });
        var rest = Mapped(Stationary, 3.12f);
        var moving = Mapped(Stationary with { Z = Stationary.Z + 1 }, -3.12f);
        int drift = 0, xDrift = 0, fixedAxes = 0, fkAxes = 0, ikAxes = 0;
        for (int i = 0; i <= 20000; ++i)
        {
            float weight = i / 20000f;
            var still = AaaMirrorFrameInterpolation.Sample(rest, rest, weight);
            var sliding = AaaMirrorFrameInterpolation.Sample(rest, moving, weight);
            if (still.Root.Position != Stationary) drift++;
            if (still.Root.Position.X != Stationary.X) xDrift++;
            if (sliding.Root.Position.X != Stationary.X || sliding.Root.Position.Y != Stationary.Y) fixedAxes++;
            var fk = sliding.Bones[bone].Position!.Value;
            if (fk.X != Stationary.X || fk.Y != Stationary.Y) fkAxes++;
            var ik = sliding.IkTargets[bone];
            if (ik.X != Stationary.X || ik.Y != Stationary.Y) ikAxes++;
        }
        Console.WriteLine($"SAMPLES weights=20001 stationary={drift} stationaryX={xDrift} fixedAxes={fixedAxes} fk={fkAxes} ik={ikAxes}");
        Check(drift == 0 && xDrift == 0, "stationary roots remain bit-exact at every render weight");
        Check(fixedAxes == 0 && fkAxes == 0 && ikAxes == 0, "moving one axis preserves the two stationary root, FK and IK components");
        var yawOnly = moving with { Root = new() { Position = moving.Root.Position, Rotation = moving.Root.Rotation } };
        var end = AaaMirrorFrameInterpolation.Sample(rest, yawOnly, 1);
        var predicted = AaaMirrorFrameInterpolation.Sample(rest, yawOnly, 1.5f);
        Check(end.Root.Position == moving.Root.Position && end.Root.Rotation == moving.Root.Rotation && end.Root.ModelRotation == null,
            "the sample boundary takes the transmitted yaw representation and releases the optional model rotation");
        Check(predicted.Root.Position.Z == Stationary.Z + 1.5f && predicted.Root.Rotation == yawOnly.Root.Rotation && predicted.Root.ModelRotation == null,
            "legacy prediction extends only position and keeps the final orientation and channel ownership");
        Check(MathF.Abs(MathF.Abs(AaaMirrorFrameInterpolation.Sample(rest, moving, .5f).Root.Rotation) - MathF.PI) < 1e-4f,
            "a normal turn still uses the short path across the yaw seam");

        foreach (bool relayClock in new[] { true, false })
        {
            string clock = relayClock ? "relay" : "legacy";
            float[] x = [0, 1, 17, 18, 2, 3, 10.75f, 18.75f, 19.75f, 19.75f];
            var buf = new MirrorMotionBuffer();
            var role = Guid.NewGuid();
            for (int i = 0; i < x.Length; i++) Add(buf, i + 1, i * 50, x[i], relayClock, role);
            int bridges = 0, splitPoses = 0, nearMoves = 0, gapSamples = 0;
            bool landedExactly = false, resumed = false;
            for (int i = 0; i < 940; i++)
            {
                if (buf.Read(10000 + i) is not { } sample) continue;
                int lower = Math.Min((int)(sample.At / 50), x.Length - 1);
                float result = sample.Before.Frame.Root.Position.X;
                if (sample.After is { } following)
                    result += (following.Frame.Root.Position.X - result) * sample.Amount;
                if (lower is 1 or 3 or 6)
                {
                    gapSamples++;
                    if (result != x[lower]) bridges++;
                    if (sample.Before.Sequence != lower + 1 || sample.After.HasValue && sample.Amount > 0) splitPoses++;
                }
                if (lower == 2 && result >= 17 && result < 18) landedExactly = true;
                if (lower == 5 && result > 3 && result < 10.75f) nearMoves++;
                if (lower == 7 && result > 18.75f && result < 19.75f) resumed = true;
            }
            Console.WriteLine($"CUT {clock} transitionSamples={gapSamples} nonexistentPositions={bridges} mixedFrames={splitPoses}");
            Check(gapSamples > 30 && bridges == 0 && splitPoses == 0 && landedExactly,
                clock + " playback holds complete outgoing states until the capture time of both forward and reverse teleports");
            Check(nearMoves > 8 && resumed, clock + " fast ordinary travel and the first step after landing remain continuous");

            buf.Clear();
            Add(buf, 1, 0, 0, relayClock, role);
            Add(buf, 2, 50, 1, relayClock, role);
            Add(buf, 3, 50, 20, relayClock, role);
            Add(buf, 2, 70, -100, relayClock, role);
            Add(buf, 4, 20, -100, relayClock, role);
            bool sawOld = false, sawNew = false, other = false;
            for (int i = 230; i <= 560; i++)
                if (buf.Read(10000 + i) is { } s)
                {
                    float drawn = s.Before.Frame.Root.Position.X;
                    if (s.After is { } next) drawn += (next.Frame.Root.Position.X - drawn) * s.Amount;
                    sawOld |= drawn == 0;
                    sawNew |= drawn == 20;
                    other |= drawn != 0 && drawn != 20;
                }
            var diag = buf.ReadDiagnostics(10560);
            Check(sawOld && sawNew && !other && diag.Corrections == 1 && diag.Duplicates == 1 && diag.Stale == 1,
                clock + " same-capture authority correction lands once without bridging, stale replay or prediction past it");
        }
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(" / ", failures));

        void Check(bool okay, string description)
        {
            Console.WriteLine((okay ? "PASS " : "FAIL ") + description);
            if (!okay) failures.Add(description);
        }
        static void Add(MirrorMotionBuffer b, long seq, long at, float x, bool clock, Guid id)
        {
            var frame = new MirrorActorFrame(id, new(new(x, 15, 17), 0, null), [], default, default) { SampleTimeMs = at };
            b.Add(seq, at, 10000 + at, frame, clock ? 20000 + at : null);
        }
    }

    internal static void VerifyRoom(Uri endpoint, string tracePath)
    {
        if (!endpoint.IsLoopback) throw new ArgumentException("Use the independent relay.");
        var left = new TestGame { ModelsReady = true, SourcePosition = Stationary, SourceMotion = new(43, .55f, true, 1) };
        var right = new TestGame { ModelsReady = true, SourcePosition = new(-221.75f, 7.88f, -439.65f), SourceMotion = new(43, .55f, true, 1) };
        using var editorA = left.CreateEditor();
        using var editorB = right.CreateEditor();
        static ActorBinding Player(string name) => new() { GameObjectId = 71, ObjectIndex = 1, Name = name };
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var a = TestGame.CreateNetworkRuntime(editorA, TestGame.CreateLog(), hasAnimation: _ => true, localPlayer: () => Player("Motion A"));
        using var proxy = new NetworkDropProxy(endpoint);
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", proxy.Endpoint.AbsoluteUri);
        var b = TestGame.CreateNetworkRuntime(editorB, TestGame.CreateLog(), () => "Member", _ => true, () => Player("Motion B"));
        try
        {
            a.Create();
            Wait(() => a.Snapshot.Invitation != null);
            b.Join(a.Snapshot.Invitation!);
            Wait(() => editorA.ActorWorkspaceEntries.Any(e => e.DisplayName == "Motion B" && left.Roots.ContainsKey(e.Binding.GameObjectId))
                && editorB.ActorWorkspaceEntries.Any(e => e.DisplayName == "Motion A" && right.Roots.ContainsKey(e.Binding.GameObjectId)));
            ulong bid = editorA.ActorWorkspaceEntries.Single(e => e.DisplayName == "Motion B").Binding.GameObjectId;
            ulong aid = editorB.ActorWorkspaceEntries.Single(e => e.DisplayName == "Motion A").Binding.GameObjectId;
            var member = b.Snapshot.MemberId;
            var oldA = left.SourcePosition;
            var oldB = right.SourcePosition;
            var newA = oldA + new Vector3(42, 9, -12);
            var newB = oldB + new Vector3(-39, -7, 4);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(tracePath))!);
            using var trace = new StreamWriter(tracePath);
            trace.WriteLine("phase,ms,source,expected_x,expected_y,expected_z,output_x,output_y,output_z,action");
            var timer = Stopwatch.StartNew();
            var outcomes = new List<(string Name, int Errors)>();
            foreach (string phase in new[] { "stationary", "teleport", "return", "reconnect" })
            {
                bool reconnect = phase == "reconnect";
                bool leavingOrigin = phase == "teleport" || reconnect;
                if (reconnect)
                {
                    proxy.Disconnect();
                    Wait(() => a.Snapshot.Roster.Members.Any(m => m.Id == member && !m.Online));
                }
                var fromA = phase == "return" ? newA : oldA;
                var fromB = phase == "return" ? newB : oldB;
                var toA = leavingOrigin ? newA : oldA;
                var toB = leavingOrigin ? newB : oldB;
                ushort oldClip = phase == "return" ? (ushort)44 : (ushort)43;
                ushort newClip = leavingOrigin ? (ushort)44 : (ushort)43;
                left.SourcePosition = toA;
                right.SourcePosition = toB;
                left.SourceMotion = right.SourceMotion = new AnimationPlaybackSample(newClip, .04f, true, 1);
                int errors = 0, regressions = 0, clipErrors = 0, samples = 0;
                bool doneA = false, doneB = false;
                var duration = Stopwatch.StartNew();
                long stopAt = reconnect ? 12000 : 1200;
                while (duration.ElapsedMilliseconds < stopAt)
                {
                    Tick();
                    Sample("A", right, aid, fromA, toA, ref doneA);
                    Sample("B", left, bid, fromB, toB, ref doneB);
                    if (reconnect && doneA && doneB && a.Snapshot.Roster.Members.Any(m => m.Id == member && m.Online))
                        stopAt = Math.Min(stopAt, duration.ElapsedMilliseconds + 400);
                }
                if (reconnect && (b.Snapshot.MemberId != member ||
                    !a.Snapshot.Roster.Members.Any(m => m.Id == member && m.Online) ||
                    editorA.ActorWorkspaceEntries.Single(e => e.DisplayName == "Motion B").Binding.GameObjectId != bid ||
                    editorB.ActorWorkspaceEntries.Single(e => e.DisplayName == "Motion A").Binding.GameObjectId != aid))
                    throw new InvalidOperationException("The interrupted actor or member was replaced.");
                Console.WriteLine($"ROOM {phase} samples={samples} inventedPositions={errors} rewinds={regressions} mismatchedActions={clipErrors}");
                outcomes.Add((phase, errors + regressions + clipErrors + (doneA && doneB ? 0 : 1)));

                void Sample(string name, TestGame target, ulong id, Vector3 start, Vector3 end, ref bool reached)
                {
                    var pos = target.Roots[id];
                    ushort clip = target.AppliedActions.GetValueOrDefault(id);
                    trace.WriteLine(FormattableString.Invariant($"{phase},{timer.Elapsed.TotalMilliseconds:F3},{name},{end.X:R},{end.Y:R},{end.Z:R},{pos.X:R},{pos.Y:R},{pos.Z:R},{clip}"));
                    samples++;
                    if (pos == end) { reached = true; if (clip != newClip) clipErrors++; }
                    else if (pos == start) { if (reached) regressions++; if (clip != oldClip) clipErrors++; }
                    else errors++;
                }
            }
            foreach (var outcome in outcomes)
                Console.WriteLine((outcome.Errors == 0 ? "PASS " : "FAIL ") + "both room members apply exact roots and matching actions during " + outcome.Name);
            if (outcomes.Any(o => o.Errors != 0)) throw new InvalidOperationException("Unexpected actor output, see the per-frame trace.");
        }
        finally
        {
            b.ShutdownOnFramework();
            a.ShutdownOnFramework();
            Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        }

        void Tick()
        {
            a.Advance("motion-boundary-fixture.lvb", _ => false);
            b.Advance("motion-boundary-fixture.lvb", _ => false);
            Thread.Sleep(8);
        }
        void Wait(Func<bool> ready)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 12000) { Tick(); if (ready()) return; }
            throw new TimeoutException(a.Snapshot.Status + " / " + b.Snapshot.Status);
        }
    }
}
