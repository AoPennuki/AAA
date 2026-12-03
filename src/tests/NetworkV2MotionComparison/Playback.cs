using System.Numerics;
using CGF;
using TimelineRecorder.Mirror.V3;
#if FIXED_RELAY_REFERENCE
using RelayMotionBuffer = TimelineRecorder.Mirror.V3.FixedRelayMotionBuffer;
#else
using RelayMotionBuffer = TimelineRecorder.Mirror.V3.MirrorMotionBuffer;
#endif

internal readonly record struct Sample(long Sequence, long Tick, double Arrival, long Relay, Motion Motion);
internal readonly record struct Motion(Vector3 Position, float Yaw);
internal readonly record struct Display(double CaptureMs, Motion Motion);

internal static class Playback
{
    internal const int RenderHz = 120;
    internal const double StepMs = 1000d / RenderHz;
    private static readonly Guid Role = new("e1c2be83-c589-40ba-b6f5-501cc1739ebb");

    internal static IEnumerable<(string Name, ISampler Buffer)> Models()
    {
        yield return ("aaa-r40", new OriginalAaa());
        yield return ("hms-arrival-150", new HmsArrival());
        yield return ("cgf-tick-95", new CgfTick());
        yield return ("aaa-v2-relay", new RelayAaa());
    }

    internal interface ISampler
    {
        void Add(Sample sample);
        Display? Read(double now);
    }

    private sealed class OriginalAaa : ISampler
    {
        private readonly R40MotionBuffer buffer = new();

        public void Add(Sample sample) =>
            buffer.Add(sample.Sequence, Capture(sample), sample.Arrival, Frame(sample.Motion));

        public Display? Read(double now) => buffer.Read(now) is { } item
            ? new(item.At, Blend(item.Before.Frame, item.After?.Frame, item.Amount)) : null;
    }

    private sealed class RelayAaa : ISampler
    {
        private readonly RelayMotionBuffer buffer = new();

        public void Add(Sample sample) =>
            buffer.Add(sample.Sequence, Capture(sample), sample.Arrival, Frame(sample.Motion), sample.Relay);

        public Display? Read(double now) => buffer.Read(now) is { } item
            ? new(item.At, Blend(item.Before.Frame, item.After?.Frame, item.Amount)) : null;
    }

    private sealed class CgfTick : ISampler
    {
        // Use 120 Hz tick units so each common source rate has exact integer ticks.
        private readonly SnapshotBuffer buffer = new(RenderHz, .095);

        public void Add(Sample sample)
        {
            var at = sample.Motion.Position;
            buffer.Add(new(sample.Tick, new(at.X, at.Y, at.Z), sample.Motion.Yaw, MotionCue.Idle), sample.Arrival / 1000);
        }

        public Display? Read(double now) => buffer.Read(now / 1000) is { } item
            ? new(item.Tick * StepMs, new(new(item.Position.X, item.Position.Y, item.Position.Z), item.Facing)) : null;
    }

    // Models the receive-clock history in HMapSync StateApplyService.
    // This fixture does not initialize the native actor or its animation graph.
    private sealed class HmsArrival : ISampler
    {
        private readonly List<Sample> history = new(16);
        private long latestSequence;

        public void Add(Sample sample)
        {
            if (sample.Sequence <= latestSequence) return;
            latestSequence = sample.Sequence;
            if (history.Count != 0 && Vector3.DistanceSquared(history[^1].Motion.Position, sample.Motion.Position) > 64)
                history.Clear();
            history.Add(sample);
            while (history.Count > 2 && sample.Arrival - history[0].Arrival > 1000)
                history.RemoveAt(0);
            if (history.Count > 16) history.RemoveAt(0);
        }

        public Display? Read(double now)
        {
            if (history.Count == 0) return null;
            double displayAt = Math.Clamp(now - 150, history[0].Arrival, history[^1].Arrival);
            int upper = history.FindIndex(sample => sample.Arrival > displayAt);
            if (upper < 0) return new(history[^1].Tick * StepMs, history[^1].Motion);
            var a = history[upper - 1];
            var b = history[upper];
            double interval = b.Arrival - a.Arrival;
            float amount = interval > .01 ? (float)((displayAt - a.Arrival) / interval) : 1f;
            return new((a.Tick + (b.Tick - a.Tick) * (double)amount) * StepMs,
                new(Vector3.Lerp(a.Motion.Position, b.Motion.Position, amount),
                    a.Motion.Yaw + MathF.IEEERemainder(b.Motion.Yaw - a.Motion.Yaw, MathF.Tau) * amount));
        }
    }

    private static long Capture(Sample sample) => (long)Math.Round(sample.Tick * StepMs);

    private static MirrorActorFrame Frame(Motion pose) =>
        new(Role, new(pose.Position, pose.Yaw, null), [], default, default);

    private static Motion Blend(MirrorActorFrame a, MirrorActorFrame? b, float amount)
    {
        if (b == null) return new(a.Root.Position, a.Root.Yaw);
        float clamped = Math.Min(amount, 1);
        float positionAmount = amount > 1 && Vector3.DistanceSquared(a.Root.Position, b.Root.Position) <= 1
            ? amount : clamped;
        return new(Vector3.Lerp(a.Root.Position, b.Root.Position, positionAmount),
            a.Root.Yaw + MathF.IEEERemainder(b.Root.Yaw - a.Root.Yaw, MathF.Tau) * clamped);
    }
}
