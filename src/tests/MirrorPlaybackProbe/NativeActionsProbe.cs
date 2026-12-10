using System.Diagnostics;
using System.Text.Json;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class NativeActionsProbe
{
    private const string Layout = "native-action-fixture.lvb";

    private sealed class CaptureClock : TimeProvider
    {
        private long now = 1;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref now);
        internal void Advance(long milliseconds) => Interlocked.Add(ref now, milliseconds);
    }

    internal static void Run(Uri relay)
    {
        VerifyObservations();
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", relay.AbsoluteUri);
        var sourceGame = new TestGame { ModelsReady = true, SourceX = 15, SourceMotion = Sample(42, .04f) };
        sourceGame.FiniteNativeClips.UnionWith([42, 44]);
        var observerGame = new TestGame { ModelsReady = true, SourceX = 25 };
        using var editor = sourceGame.CreateEditor();
        using var viewer = observerGame.CreateEditor();
        static ActorBinding Player(string name) => new() { GameObjectId = 71, ObjectIndex = 1, Name = name };
        var captureClock = new CaptureClock();
        var source = TestGame.CreateNetworkRuntime(editor, TestGame.CreateLog(), hasAnimation: _ => true,
            localPlayer: () => Player("Native Source"), captureClock: captureClock);
        var observer = TestGame.CreateNetworkRuntime(viewer, TestGame.CreateLog(), () => "Observer", _ => true, () => Player("Observer"));
        bool precise = false;
        try
        {
            source.Create();
            Until(() => source.Snapshot.Invitation != null, "open the room");
            observer.Join(source.Snapshot.Invitation!);
            Until(() => Starts(42) == 1 && HasPhase(42, .04f), "first observed finite action reaches the actual AAA output");
            ulong ghost = Ghost()!.Binding.GameObjectId;
            Require(observerGame.MotionSeeks.Any(seek => seek.Actor == ghost && seek.Action == 42 && seek.Seconds == .04f),
                "the receiver aligns the initial action to the sampled scheduler phase");
            sourceGame.SourceMotion = Sample(42, .32f);
            Until(() => HasPhase(42, .32f), "normal scheduler progress reaches the observer");
            Hold(200);
            Require(Starts(42) == 1, "ordinary progress and repeated framework updates never restart the finite action");

            sourceGame.SourceMotion = Sample(42, .03f);
            Until(() => Starts(42) == 2 && HasPhase(42, .03f), "the same native timeline rewinds and plays a new occurrence once");
            Hold(250);
            Require(Starts(42) == 2 && observerGame.MotionSeeks.Any(seek => seek.Actor == ghost && seek.Action == 42 && seek.Seconds == .03f),
                "the second occurrence stays unique while its phase is aligned");

            sourceGame.SourceAnimationReady = false;
            Hold(540);
            sourceGame.SourceMotion = Sample(42, .18f);
            sourceGame.SourceAnimationReady = true;
            Until(() => HasPhase(42, .18f), "the native scheduler recovers after a missing read");
            Require(Starts(42) == 2, "read recovery carries the current occurrence without a false restart");

            sourceGame.SourceMotion = Sample(43, .55f);
            Until(() => HasPhase(43, .55f), "the ordinary observed animation still follows its clip");
            sourceGame.SourceMotion = Sample(43, .04f);
            Until(() => HasPhase(43, .04f), "the ordinary clip reports loop phase wrap");
            int wrapStarts = Starts(43);
            var appliedClip = observerGame.AppliedActions.GetValueOrDefault(ghost);
            float wrapRootX = observerGame.Roots[ghost].X;
            Require(wrapStarts == 0 && appliedClip == 43 && wrapRootX == 15,
                $"loop phase wrap keeps the action and root (starts={wrapStarts}, clip={appliedClip}, rootX={wrapRootX:R})");

            // Force an ordinary snapshot, then observe two complete 12 ms native
            // actions before the next 50 ms network capture.
            captureClock.Advance(50);
            source.Advance(Layout, _ => false);
            for (int i = 0; i < 2; i++)
            {
                captureClock.Advance(6);
                sourceGame.SourceMotion = Sample(44, .01f);
                source.Advance(Layout, _ => false);
                captureClock.Advance(12);
                sourceGame.SourceMotion = Sample(43, .04f);
                source.Advance(Layout, _ => false);
            }
            Until(() => Starts(44) == 2, "two short occurrences of the same ID reach the receiver without being in a snapshot");
            Require(!HasPhase(44, .01f), "the short actions used events while the ordinary snapshot kept the authoritative clip");
            Until(() => observerGame.AppliedActions.GetValueOrDefault(ghost) == 43,
                "the ordinary clip resumes after both short presentations");
            Hold(220);
            Require(Starts(44) == 2, "repeated rendering does not restart ended short actions");

            precise = true;
            sourceGame.SourceMotion = Sample(42, .04f);
            Until(() => HasPhase(42, .04f) && View()?.PoseMode == true, "the same actor enters precise photography mode");
            Require(Starts(42) == 2 && View()?.AnimationPhases.Single().NativeStartedAtMs == null,
                "precise photography applies the animation without native auto-restart inference");
            captureClock.Advance(50);
            source.Advance(Layout, _ => true);
            captureClock.Advance(6);
            sourceGame.SourceMotion = Sample(44, .01f);
            source.Advance(Layout, _ => true);
            captureClock.Advance(12);
            sourceGame.SourceMotion = Sample(42, .10f);
            source.Advance(Layout, _ => true);
            Until(() => Starts(44) == 3 && View()?.PoseMode == true,
                "a short native clip is carried as an event while pose snapshots remain active");
        }
        finally
        {
            observer.ShutdownOnFramework();
            source.ShutdownOnFramework();
        }

        void Tick()
        {
            captureClock.Advance(10);
            source.Advance(Layout, _ => precise);
            observer.Advance(Layout, _ => false);
            Thread.Sleep(10);
        }

        void Hold(int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            do { Tick(); } while (elapsed.ElapsedMilliseconds < milliseconds);
        }

        void Until(Func<bool> condition, string label)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
            {
                Tick();
                if (!condition()) continue;
                Console.WriteLine("PASS " + label);
                return;
            }
            throw new InvalidOperationException($"Timeout: {label}. Source {source.Snapshot.Status}, observer {observer.Snapshot.Status}");
        }

        TimelineActorEntity? Ghost() => viewer.ActorWorkspaceEntries.SingleOrDefault(actor => actor.DisplayName == "Native Source");
        int Starts(ushort id) => Ghost() is { } actor
            ? observerGame.ActionCues.Count(item => item.Actor == actor.Binding.GameObjectId && item.Action == id) : 0;
        AaaMappedFrame? View() => Ghost() is { } actor ? viewer.ReadRoomActorFrame(actor) : null;
        bool HasPhase(ushort id, float seconds) => View()?.AnimationPhases.Any(phase => phase.ActionTimelineId == id &&
            Math.Abs(phase.SourceSeconds - seconds) < .00001f) == true;
    }

    internal static void VerifyCoalescing(Uri relay)
    {
        const string endpointVariable = "AAA_MIRROR_LOOPBACK_TEST";
        string? oldEndpoint = Environment.GetEnvironmentVariable(endpointVariable);
        using var proxy = new NetworkDropProxy(relay);
        var a = new TestGame { ModelsReady = true, SourceMotion = Sample(43, .1f) };
        a.FiniteNativeClips.Add(44);
        var b = new TestGame { ModelsReady = true };
        using var sourceEditor = a.CreateEditor();
        using var destinationEditor = b.CreateEditor();
        var clock = new CaptureClock();
        var player = new ActorBinding { ObjectIndex = 1, GameObjectId = 71, Name = "Source" };
        sourceEditor.AddActorWorkspaceEntry(player);
        AaaMirrorRuntime source, destination;
        try
        {
            Environment.SetEnvironmentVariable(endpointVariable, proxy.Endpoint.AbsoluteUri);
            source = new(sourceEditor, TestGame.CreateLog(), () => "Source", _ => true, () => player, captureClock: clock);
            Environment.SetEnvironmentVariable(endpointVariable, relay.AbsoluteUri);
            destination = new(destinationEditor, TestGame.CreateLog(), () => "Destination", _ => true);
        }
        finally { Environment.SetEnvironmentVariable(endpointVariable, oldEndpoint); }
        try
        {
            source.Create();
            Until(() => source.Snapshot.Invitation != null, "producer opens a room through the delayed loopback connection");
            destination.Join(source.Snapshot.Invitation!);
            Until(() => RootActor() is { } actor && b.AppliedActions.GetValueOrDefault(actor) == 43 &&
                source.ReadPlayerLiveCounts().Accepted > 0, "observer receives the ordinary animation before congestion");

            int previousHeld = proxy.HeldClientWrites;
            proxy.HoldClientWrites(true);
            sourceEditor.SetManualActorAnimationSlot(5);
            sourceEditor.ManualActorAnimationFrame.ActionTimelineId = 46;
            Require(sourceEditor.ApplyManualActorAnimation(), "a separate authored animation holds the publisher write.");
            Until(() => proxy.HeldClientWrites > previousHeld, "the loopback proxy blocks a pending write before the native transition");

            a.SourceMotion = Sample(44, .02f);
            Capture(50);
            a.SourceMotion = Sample(43, .25f);
            Capture(80);
            Capture(50);
            Require(Action44Count() == 0, "the receiver cannot see the captured finite action while the write is held");
            proxy.HoldClientWrites(false);
            Until(() => Action44Count() > 0, "the queued finite start reaches the receiver despite a later ordinary frame");
            Until(() => RootActor() is { } actor && b.AppliedActions.GetValueOrDefault(actor) == 43,
                "the return animation also reaches the receiver in order");
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 330) Tick();
            Require(Action44Count() == 1, "the recovered finite action starts exactly once");
        }
        finally
        {
            proxy.HoldClientWrites(false);
            destination.ShutdownOnFramework();
            source.ShutdownOnFramework();
            Task.WhenAll(destination.ShutdownCompletion, source.ShutdownCompletion).Wait(TimeSpan.FromSeconds(8));
        }

        ulong? RootActor() => destinationEditor.ActorWorkspaceEntries.SingleOrDefault(x => x.DisplayName == "Source")?.Binding.GameObjectId;
        int Action44Count() => RootActor() is { } actor
            ? b.ActionCues.Count(cue => cue.Actor == actor && cue.Action == 44) : 0;

        void Capture(long elapsed)
        {
            clock.Advance(elapsed);
            source.Advance(Layout, _ => false);
        }

        void Tick()
        {
            clock.Advance(10);
            source.Advance(Layout, _ => false);
            destination.Advance(Layout, _ => false);
            Thread.Sleep(10);
        }

        void Until(Func<bool> condition, string label)
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(7))
            {
                Tick();
                if (!condition()) continue;
                Console.WriteLine("PASS " + label);
                return;
            }
            throw new TimeoutException(label + $" (source: {source.Snapshot.Status}, destination: {destination.Snapshot.Status})");
        }
    }

    internal static void VerifyRenderGaps()
    {
        var observer = new NativeAnimationObservations();
        var loop = new ActorAnimationKeyframe { ActionTimelineId = 43, Speed = 1 };
        var finite = new ActorAnimationKeyframe { ActionTimelineId = 44, Speed = 1 };
        var authored = new Dictionary<(uint, bool), string>();
        observer.Detect([loop], [], 20, id => id != 43, authored);
        Require(observer.TakeDetections() is [{ At: 20, Once: false }] &&
            observer.Detect([finite], [], 45, id => id != 43, authored).Single().NativeStartedAtMs == 45 &&
            observer.TakeDetections() is [{ At: 45, Once: true }],
            "native ID transitions have their own events even without scheduler timing");
        observer.Detect([finite], [], 75, _ => true, authored);
        Require(observer.TakeDetections().Count == 0, "repeated reads of the same action do not emit another start");

        CheckGap("detected animation follows the delayed source timeline and ignores a late burst", harness =>
        {
            harness.Push(0, 43, detected: true);
            harness.Draw();
            harness.Push(520, 43, detected: true, detections: [new(finite, 60, true)]);
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.Clip == 44,
                "a detected ID starts from its own event between snapshots");
            harness.Draw();
            Require(harness.Actions.Count == 1, "the active single-shot is not restarted by an old snapshot");
            var wait = Stopwatch.StartNew();
            do { Thread.Sleep(10); harness.Draw(); } while (harness.Clip != 43 && wait.ElapsedMilliseconds < 1000);
            Require(harness.Clip == 43, "the source clock reached the later idle frame before the delayed detections");
            harness.Push(580, 45, 580, detected: true, detections:
                [new(loop, 480, false), new(finite, 510, true), new(new() { ActionTimelineId = 45 }, 580, true)]);
            harness.Push(640, 45, 580, detected: true);
            wait.Restart();
            do { Thread.Sleep(10); harness.Draw(); } while (harness.Clip != 45 && wait.ElapsedMilliseconds < 1000);
            Require(harness.Actions.SequenceEqual(new ushort[] { 44, 45 }),
                "superseded detections do not produce a burst or double-fire alongside the matching snapshot");
            harness.Push(760, 43, detected: true, detections: [new(loop, 760, false)]);
            wait.Restart();
            do { Thread.Sleep(10); harness.Draw(); } while (harness.Clip != 43 && wait.ElapsedMilliseconds < 1000);
            harness.Draw();
            Require(harness.Clip == 43 && harness.Actions.Count == 2, "loop transitions continue without one-shot restarts");
        });

        CheckGap("the receiver plays a skipped finite animation once and holds the current root", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.Push(80, 43);
            harness.Push(120, 43);
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.RootX == 3,
                "a finite action between displayed snapshots is recovered once at the current root");
            harness.Draw();
            harness.Clock.Advance(80);
            harness.Draw();
            harness.Draw();
            Require(harness.Actions.Count == 1 && harness.Clip == 43 && harness.RootX == 3,
                "the recovered action returns to the current idle without a root rewind");
        });

        CheckGap("same-ID actions skipped together retain their order and distinct occurrences", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.Push(70, 44, 70);
            harness.Push(100, 43);
            harness.Push(140, 43);
            harness.DrawAfterGap();
            harness.Clock.Advance(60);
            harness.Draw();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44, 44 }) && harness.RootX == 3.5f,
                "two different occurrences of the same action both render once");
        });

        CheckGap("a currently active finite animation takes precedence over missed history", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.Push(80, 45, 80);
            harness.Push(120, 45, 80);
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 45 }) && harness.Clip == 45,
                "the receiver does not interrupt the currently active animation with an older one");
        });

        CheckGap("already displayed finite animation is not restarted", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.DrawAfterGap();
            harness.Push(70, 44, 40);
            harness.Push(100, 43);
            harness.Push(140, 43);
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.Clip == 43,
                "catching up after the start has already been drawn does not duplicate it");
        });

        CheckGap("a full snapshot after reconnect discards pre-baseline action history", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.Push(120, 43, snapshot: true);
            harness.DrawAfterGap();
            Require(harness.Actions.Count == 0 && harness.Clip == 43,
                "snapshot recovery does not replay an ended action");
        });

        CheckGap("a long local rendering pause resumes the live state without an old short action", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40);
            harness.Push(120, 43);
            Thread.Sleep(540);
            harness.Draw();
            Require(harness.Actions.Count == 0 && harness.Clip == 43,
                "actions that expired while the viewer was stalled are not replayed");
        });

        CheckGap("the first visible update uses current state instead of historical action", harness =>
        {
            harness.Push(0, 43);
            harness.Push(40, 44, 40);
            harness.Push(120, 43);
            harness.DrawAfterGap();
            Require(harness.Actions.Count == 0 && harness.Clip == 43,
                "late join does not replay short actions from before the first visible frame");
        });

        CheckGap("a coalesced start is recovered only after its buffered end", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            var backup = CompletedSnapshotAction(44, 40, 80);
            harness.Push(60, 43, backup: backup);
            harness.Draw();
            Require(harness.Actions.Count == 0, "the backup waits for the end on the source clock");
            harness.Push(120, 43);
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.RootX == 3,
                "the event restores the action missing from all received states");
            harness.Clock.Advance(100);
            harness.Push(150, 43, backup: backup);
            harness.Draw();
            harness.Draw();
            Require(harness.Actions.Count == 1 && harness.Clip == 43,
                "retrying an already recovered occurrence does not restart it");
        });

        CheckGap("the reliable event is harmless when its start snapshot renders", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(40, 44, 40, backup: CompletedSnapshotAction(44, 40, 80));
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.Clip == 44,
                "the start snapshot plays before the reliable completion becomes eligible");
            harness.Push(120, 43);
            harness.DrawAfterGap();
            Require(harness.Actions.Count == 1 && harness.Clip == 43,
                "the completion does not replay the already displayed action");
        });

        CheckGap("a more recent active same-slot action wins over a backup", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(120, 45, 100, backup: CompletedSnapshotAction(44, 40, 80));
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 45 }), "the stale backup leaves the newer action playing");
        });

        CheckGap("a long graphics stall drops stale short-action backups", harness =>
        {
            harness.Push(0, 43);
            harness.Draw();
            harness.Push(120, 43, backup: CompletedSnapshotAction(44, 40, 80));
            Thread.Sleep(540);
            harness.Draw();
            Require(harness.Actions.Count == 0, "a stale backup cannot revive an action after a long rendering stall");
        });

        CheckGap("cold and resumed receivers do not play completed snapshot backups", harness =>
        {
            harness.Push(120, 43, backup: CompletedSnapshotAction(44, 40, 80));
            harness.DrawAfterGap();
            Require(harness.Actions.Count == 0, "a new viewer starts at current state without an ended action");
            harness.Push(150, 43, backup: CompletedSnapshotAction(44, 130, 140));
            harness.Push(240, 43, resumed: true, backup: CompletedSnapshotAction(44, 180, 200));
            harness.DrawAfterGap();
            Require(harness.Actions.Count == 0, "a resumed viewer rejects queued and replayed pre-baseline backups");
            harness.Push(320, 43, backup: CompletedSnapshotAction(44, 250, 280));
            harness.DrawAfterGap();
            Require(harness.Actions.SequenceEqual(new ushort[] { 44 }), "a resumed viewer can play a fresh action");
        });

        static void CheckGap(string label, Action<RenderHarness> test)
        {
            using var fixture = new RenderHarness();
            test(fixture);
            Console.WriteLine("PASS " + label);
        }
    }

    internal static void VerifyRenderGapLoopback(Uri relay)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var proxy = new NetworkDropProxy(relay);
        using var harness = new RenderHarness();
        var publisher = MirrorActorPublisherSession.OpenRoomAsync(relay, deadline.Token).GetAwaiter().GetResult();
        try
        {
            var invite = publisher.RoomAccess!.Member.OpenNetworkRoomAsync(deadline.Token).GetAwaiter().GetResult();
            Publish(0, 43);
            var guest = new MirrorRoomMember(proxy.Endpoint, invite.RoomCode, "Render gap fixture");
            if (!guest.EnterNetworkRoomAsync(invite, deadline.Token).GetAwaiter().GetResult())
                throw new InvalidOperationException("Could not join the render-gap fixture room.");
            guest.ReadRosterAsync(deadline.Token).GetAwaiter().GetResult();
            var receiver = MirrorActorSubscriberSession.OpenRoomAsync(guest, _ => harness.Target, [harness.Profile.RoleId],
                deadline.Token).GetAwaiter().GetResult();
            try
            {
                while (receiver.Advance(DateTimeOffset.UtcNow, Layout).GetValueOrDefault(harness.Profile.RoleId) !=
                    MirrorActorPlaybackStatus.Current)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(5);
                }
                long before = Stopwatch.GetTimestamp();
                Publish(40, 44, 40);
                WaitForQueuedState(1);
                Publish(80, 43);
                WaitForQueuedState(2);
                Publish(120, 43);
                WaitForQueuedState(3);
                while (Stopwatch.GetElapsedTime(before).TotalMilliseconds < 180)
                    Thread.Sleep(5);

                void WaitForQueuedState(int minimum)
                {
                    while (receiver.QueueDepth < minimum)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        Thread.Sleep(5);
                    }
                }
                receiver.Advance(DateTimeOffset.UtcNow, Layout);
                Require(harness.Actions.SequenceEqual(new ushort[] { 44 }) && harness.RootX == 3,
                    "the production WebSocket subscriber recovers a skipped action without applying its old root");
                harness.Clock.Advance(100);

                // Deliver only the final state, as a relay does when it coalesces the start.
                var backup = CompletedSnapshotAction(44, 160, 200);
                var receipt = PublishBackup(backup);
                Require(receipt.Accepted, "the unchanged relay accepts the reliable short-action completion");
                WaitForQueuedState(1);
                receiver.Advance(DateTimeOffset.UtcNow, Layout);
                Require(harness.Actions.Count == 1, "the WebSocket completion cannot play ahead of the buffered source");
                Publish(240, 43);
                while (harness.Actions.Count == 1 || harness.RootX != 6)
                {
                    receiver.Advance(DateTimeOffset.UtcNow, Layout);
                    deadline.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(5);
                }
                for (int i = 0; i < 20; i++) receiver.Advance(DateTimeOffset.UtcNow, Layout);
                Require(harness.Actions.SequenceEqual(new ushort[] { 44, 44 }),
                    "the WebSocket subscriber recovers a second occurrence absent from the state stream exactly once");

                harness.Clock.Advance(100);
                proxy.Disconnect();
                Thread.Sleep(1600);
                Publish(330, 43);
                var offline = PublishBackup(CompletedSnapshotAction(44, 260, 300));
                Require(offline.Accepted, "the relay holds a short-action backup while the receiver is offline");
                while (receiver.View.Revision < offline.Revision || harness.RootX != 8.25f)
                {
                    receiver.Advance(DateTimeOffset.UtcNow, Layout);
                    deadline.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(5);
                }
                Require(harness.Actions.Count == 2, "a WebSocket reconnect restores the current state without replaying an ended backup");

                Publish(450, 43);
                Require(PublishBackup(CompletedSnapshotAction(44, 365, 420)).Accepted,
                    "the relay receives a fresh backup after reconnect");
                while (harness.Actions.Count == 2)
                {
                    receiver.Advance(DateTimeOffset.UtcNow, Layout);
                    deadline.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(5);
                }
                Require(harness.Actions.SequenceEqual(new ushort[] { 44, 44, 44 }),
                    "the resumed WebSocket subscriber recovers fresh short actions");
            }
            finally
            {
                receiver.DisposeAsync().AsTask().GetAwaiter().GetResult();
                guest.LeaveAsync().GetAwaiter().GetResult();
            }
        }
        finally { publisher.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

        MirrorWriteResult PublishBackup(NativeAnimationObservations.Pulse pulse) =>
            publisher.PublishCueAsync(harness.Profile.RoleId,
                revision => AaaMirrorPayloads.NativeAnimationPulse(harness.Profile.RoleId, revision, pulse)
                    with { SampleTimeMs = pulse.EventAt }, 2000, deadline.Token).GetAwaiter().GetResult();

        void Publish(long at, ushort action, long? start = null)
        {
            var write = publisher.PublishAsync(harness.Profile, harness.Frame(at, action, start), deadline.Token)
                .GetAwaiter().GetResult();
            if (!write.Accepted) throw new InvalidOperationException($"The render-gap relay rejected a sample: {write.Reason}");
        }
    }

    private static NativeAnimationObservations.Pulse CompletedSnapshotAction(ushort id, long start, long end)
    {
        var observer = new NativeAnimationObservations();
        var clip = new ActorAnimationKeyframe { ActionTimelineId = id, Speed = 1 };
        var phases = observer.Observe([clip], [new(0, id, .02f, false)], start, _ => true);
        observer.CopyToSnapshot(phases, out _);
        observer.Observe([], [], end, _ => true);
        return observer.CopyToSnapshot([], out _).Single();
    }

    private sealed class RenderHarness : IDisposable
    {
        private readonly TestGame game = new() { ModelsReady = true, NetworkFixture = true };
        private readonly TimelineRecorder.Recording.TimelineController editor;
        private readonly TimelineActorEntity actor;
        internal MirrorActorProfile Profile { get; }
        internal AaaMirrorActorTarget Target { get; }
        private readonly MirrorProfile profilePayload;
        private readonly MirrorActorPlayback playback;
        private readonly double receiveBase = MirrorMotionBuffer.MonotonicMilliseconds() - 400;
        private long sequence;
        internal CaptureClock Clock { get; } = new();
        internal float RootX => game.Roots[actor.Binding.GameObjectId].X;
        internal ushort Clip => game.AppliedActions.GetValueOrDefault(actor.Binding.GameObjectId);
        internal IReadOnlyList<ushort> Actions => game.ActionCues.Where(cue => cue.Actor == actor.Binding.GameObjectId)
            .Select(cue => cue.Action).ToArray();

        internal RenderHarness()
        {
            editor = game.CreateEditor();
            actor = editor.SpawnVirtualActor()!;
            Profile = AaaMirrorPayloads.Profile(Guid.NewGuid(), Layout, "fixture", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
            profilePayload = new(1, MirrorActorPackets.Profile(Profile));
            Target = new AaaMirrorActorTarget(editor, actor, () => Profile.RigId, _ => null, _ => true, Clock);
            playback = new(Target, Profile.RoleId);
        }

        internal MirrorActorFrame Frame(long at, ushort animation, long? start, bool detected = false) =>
            AaaMirrorPayloads.Frame(Profile, new() { Position = new(at / 40f, 0, 0) },
                [new() { ActionTimelineId = animation, Speed = 1 }],
                new AaaLiveEffects(true, [], null, null, []) { NativeAnimationDetection = detected },
                animationPhases: [new(0, animation, .04f, false) { NativeStartedAtMs = start }]) with { SampleTimeMs = at };

        private long revision;
        internal void Push(long at, ushort animation, long? start = null, bool snapshot = false, bool resumed = false,
            NativeAnimationObservations.Pulse? backup = null, bool detected = false,
            IReadOnlyList<NativeAnimationObservations.Detection>? detections = null)
        {
            var sample = new MirrorState(++sequence, 1, MirrorActorPackets.Frame(Frame(at, animation, start, detected), Profile))
                { ReceivedAtMs = receiveBase + at, RelayAcceptedAtMs = 10_000 + at };
            var actorStreams = new Dictionary<Guid, MirrorActorStream> { [Profile.RoleId] = new(profilePayload, sample) };
            var view = new MirrorReplicaView(sequence, null, new Dictionary<string, JsonElement>(), null) { Actors = actorStreams };
            MirrorEvent[] events = backup == null ? [] : [new(++revision, MirrorActorPlayback.CueKey,
                DateTimeOffset.UtcNow.AddSeconds(4),
                MirrorActorPackets.Cue(AaaMirrorPayloads.NativeAnimationPulse(Profile.RoleId, 1, backup)
                    with { SampleTimeMs = backup.EventAt })) { RequiresApplicationAck = true }];
            if (detections != null)
                events = events.Concat(detections.Select(detection => new MirrorEvent(++revision, MirrorActorPlayback.CueKey,
                    DateTimeOffset.UtcNow.AddSeconds(4), MirrorActorPackets.Cue(
                        AaaMirrorPayloads.NativeAnimationDetection(Profile.RoleId, 1, detection) with { SampleTimeMs = detection.At }))
                    { RequiresApplicationAck = true })).ToArray();
            var update = new MirrorUpdate(view, events) { ResumedConnection = resumed };
            playback.Accept(snapshot ? AsSnapshot(update) : update, DateTimeOffset.UtcNow);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static MirrorUpdate AsSnapshot(MirrorUpdate update) => update with { ReplacesSnapshot = true };

        internal void Draw()
        {
            if (playback.Advance(DateTimeOffset.UtcNow, Layout) != MirrorActorPlaybackStatus.Current)
                throw new InvalidOperationException("The animation render fixture did not become current.");
        }

        internal void DrawAfterGap()
        {
            Thread.Sleep(180);
            Draw();
        }

        public void Dispose()
        {
            playback.Reset();
            editor.Dispose();
        }
    }

    private static AnimationPlaybackSample Sample(ushort id, float phase) => new(id, phase, true, 1);

    private static void VerifyObservations()
    {
        var observation = new NativeAnimationObservations();
        ActorAnimationPhase Track(ushort id, float at, long now) =>
            observation.Observe([new() { ActionTimelineId = id }], [new(0, id, at, false)], now, value => value == 42).Single();
        Require(Track(42, .16f, 100).NativeStartedAtMs == 100 && Track(42, .26f, 150).NativeStartedAtMs == 100 &&
            Track(42, .03f, 200).NativeStartedAtMs == 200, "the tracker distinguishes a finite restart from progression");
        observation.Observe([new() { ActionTimelineId = 42 }], [], 230, _ => true);
        Require(Track(42, .1f, 260).NativeStartedAtMs == 200, "a missing scheduler phase keeps the active native occurrence");
        Require(Track(42, .34f, 400).NativeStartedAtMs == 200 && Track(42, .04f, 1000).NativeStartedAtMs == 200,
            "a large observation gap does not infer a same-ID restart");
        Require(Track(43, .4f, 1050).NativeStartedAtMs == null && Track(43, .04f, 1100).NativeStartedAtMs == null &&
            Track(42, .02f, 1150).NativeStartedAtMs == 1150, "a loop does not emit occurrences and a returning finite ID starts fresh");

        observation.Clear();
        Track(42, .03f, 1200);
        var ordinary = Track(43, .50f, 1216);
        var pulse = observation.CopyToSnapshot([ordinary], out bool retainsUnseen).Single();
        Require(!retainsUnseen, "a completed unsampled action uses only its event");
        Require(!pulse.SnapshotFallback && pulse.StartedAt == 1200 && pulse.DurationMs == 16 && pulse.EventAt == 1200 &&
            pulse.Clip.ActionTimelineId == 42, "an unsampled finite action uses its original start time");
        var copied = Track(42, .03f, 1232);
        Require(observation.CopyToSnapshot([copied], out bool preservesStart).Count == 0 && preservesStart &&
            observation.CopyToSnapshot([copied], out bool repeatsStart).Count == 0 && !repeatsStart,
            "only the first snapshot of a finite action is protected from coalescing");
        var fallback = observation.CopyToSnapshot([Track(43, .50f, 1248)], out bool preservesEnd).Single();
        Require(preservesEnd && fallback.SnapshotFallback && fallback.StartedAt == 1232 && fallback.EventAt == 1248,
            "an already sampled action protects the return animation and records one backup completion");
        var compatibilityCue = AaaMirrorPayloads.NativeAnimationPulse(Guid.NewGuid(), 1, fallback) with { SampleTimeMs = fallback.EventAt };
        Require(AaaMirrorPayloads.ReadNativeSnapshotFallbackMs(compatibilityCue) == 16 &&
            AaaMirrorPayloads.ReadNativePresentationMs(compatibilityCue) == null &&
            compatibilityCue.Kind == MirrorActorCueKind.AnimationStop,
            "older clients can read the event as a stop for an unknown instance");
        Require(observation.CopyToSnapshot([Track(43, .60f, 1298)], out bool repeatsEnd).Count == 0 && !repeatsEnd,
            "ordinary post-action progression can coalesce normally");

        var role = Guid.NewGuid();
        var profile = new MirrorActorProfile(role, Layout, "test-rig", [], JsonSerializer.SerializeToElement(new { }));
        var old = AaaMirrorPayloads.Frame(profile, new(), [new() { ActionTimelineId = 42, Speed = 1 }], new(true, [], null, null, []),
            animationPhases: [new(0, 42, .5f, false) { NativeStartedAtMs = 100 }]);
        var anchor = AaaMirrorPayloads.ReadFrame(profile, old, profile.RigId);
        Require(anchor.AnimationPhases.Single() is { NativeStartedAtMs: null, SourceSeconds: .5f },
            "an unclocked authority baseline keeps animation phase after clearing the old occurrence");
    }

    private static void Require(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
