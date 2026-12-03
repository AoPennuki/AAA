using System.Diagnostics;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class NativeActionsProbe
{
    private const string Layout = "native-action-fixture.lvb";

    internal static void Run(Uri relay)
    {
        VerifyObservations();
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", relay.AbsoluteUri);
        var sourceGame = new TestGame { ModelsReady = true, SourceX = 15, SourceMotion = Sample(42, .04f) };
        sourceGame.FiniteNativeClips.Add(42);
        var observerGame = new TestGame { ModelsReady = true, SourceX = 25 };
        using var editor = sourceGame.CreateEditor();
        using var viewer = observerGame.CreateEditor();
        static ActorBinding Player(string name) => new() { GameObjectId = 71, ObjectIndex = 1, Name = name };
        var source = new AaaMirrorRuntime(editor, TestGame.CreateLog(), hasAnimation: _ => true, localPlayer: () => Player("Native Source"));
        var observer = new AaaMirrorRuntime(viewer, TestGame.CreateLog(), () => "Observer", _ => true, () => Player("Observer"));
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

            precise = true;
            sourceGame.SourceMotion = Sample(42, .04f);
            Until(() => HasPhase(42, .04f) && View()?.PoseMode == true, "the same actor enters precise photography mode");
            Require(Starts(42) == 2 && View()?.AnimationPhases.Single().NativeStartedAtMs == null,
                "precise photography applies the animation without native auto-restart inference");
        }
        finally
        {
            observer.ShutdownOnFramework();
            source.ShutdownOnFramework();
        }

        void Tick()
        {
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

        var role = Guid.NewGuid();
        var profile = new MirrorActorProfile(role, Layout, "test-rig", [], JsonSerializer.SerializeToElement(new { }));
        var old = AaaMirrorPayloads.Frame(profile, new(), [new() { ActionTimelineId = 42, Speed = 1 }], new(true, [], null, null, []),
            animationPhases: [new(0, 42, .5f, false) { NativeStartedAtMs = 100 }]);
        var anchor = AaaMirrorPayloads.ReadFrame(profile, old, profile.RigId, _ => null);
        Require(anchor.AnimationPhases.Single() is { NativeStartedAtMs: null, SourceSeconds: .5f },
            "an unclocked authority baseline keeps animation phase after clearing the old occurrence");
    }

    private static void Require(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
