using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class CueClockProbe
{
    internal static void Verify()
    {
        var origin = DateTimeOffset.UnixEpoch;
        var role = Guid.NewGuid();
        var empty = JsonSerializer.SerializeToElement(new { });
        var profile = new MirrorActorProfile(role, "probe", "probe", [], empty);
        var live = new MirrorProfile(1, MirrorActorPackets.Profile(profile));
        var cue = new MirrorActorCue(role, 1, "animation-start", MirrorActorCueKind.AnimationStart, empty)
            { SampleTimeMs = 100 };
        var target = new Target();
        List<(long Revision, bool Applied)> receipts = [];
        var playback = new MirrorActorPlayback(target, role)
        {
            RetireEvent = (item, applied) => receipts.Add((item.Revision, applied))
        };
        double clientBase = MirrorMotionBuffer.MonotonicMilliseconds() - 700;
        Accept(1, 0, []);
        Accept(2, 800, [new(2, MirrorActorPlayback.CueKey, origin.AddHours(1), MirrorActorPackets.Cue(cue))]);
        if (playback.Advance(origin) != MirrorActorPlaybackStatus.Current || target.Cues != 1)
            throw new InvalidOperationException("The original event must play before the next bundled sample.");
        Accept(2, 800, [new(2, MirrorActorPlayback.CueKey, origin.AddHours(1), MirrorActorPackets.Cue(cue))]);
        if (playback.Advance(origin) != MirrorActorPlaybackStatus.Current || target.Cues != 1)
            throw new InvalidOperationException("Replayed receipt must not start the same native event twice.");
        Console.Error.WriteLine("PASS timestamped event plays at capture time and duplicate delivery is ignored");

        var retry = new MirrorEvent(3, MirrorActorPlayback.CueKey, origin.AddHours(1),
            MirrorActorPackets.Cue(cue with { Instance = "waiting-for-target" })) { RequiresApplicationAck = true };
        target.ReadyForCue = false;
        Accept(2, 800, [retry]);
        if (playback.Advance(origin) != MirrorActorPlaybackStatus.WaitingForCue || receipts.Count != 0)
            throw new InvalidOperationException("A temporarily unavailable target must not acknowledge an event.");
        Accept(2, 800, [retry]);
        target.ReadyForCue = true;
        if (playback.Advance(origin) != MirrorActorPlaybackStatus.Current || target.Cues != 2 ||
            !receipts.SequenceEqual(new[] { (3L, true) }))
            throw new InvalidOperationException("The queued event must be applied and acknowledged once.");
        playback.ReplaceOutput(enabled: false);
        Accept(2, 800, [retry with { Revision = 4 }]);
        if (!receipts.SequenceEqual(new[] { (3L, true), (4L, false) }))
            throw new InvalidOperationException("Hidden output must retire the event without reporting application.");
        Console.Error.WriteLine("PASS application receipt waits for the target; queued replay and hidden output are handled");

        void Accept(long sequence, long capture, IReadOnlyList<MirrorEvent> events)
        {
            var raw = new MirrorActorFrame(role, new(default, 0, null), [], empty, empty) { SampleTimeMs = capture };
            var state = new MirrorState(sequence, 1, MirrorActorPackets.Frame(raw, profile))
                { ReceivedAtMs = clientBase + capture, RelayAcceptedAtMs = 100_000 + capture };
            var view = new MirrorReplicaView(2, null, new Dictionary<string, JsonElement>(), null)
                { Actors = new Dictionary<Guid, MirrorActorStream> { [role] = new(live, state) } };
            playback.Accept(new(view, events), origin);
        }
    }

    private sealed class Target : IMirrorActorTarget
    {
        internal int Cues { get; private set; }
        internal bool ReadyForCue { get; set; } = true;
        public bool TryBeginProfile(MirrorActorProfile profile, long revision) => true;
        public bool IsModelReady(long revision) => true;
        public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => true;
        public bool TryApplyCue(MirrorActorCue cue, long revision)
        {
            if (!ReadyForCue) return false;
            Cues++;
            return true;
        }
        public void Release() { }
    }
}
