namespace TimelineRecorder.Mirror.V3;

// Short RTT samples reduce the effect of asymmetric delay. Every estimate is
// relative to a local monotonic clock and expires when the roster can't be read.
internal sealed class RoomDirectorClock
{
    private const int FreshMilliseconds = 5000;
    private const int Capacity = 8;
    private readonly Queue<ClockSample> recent = new(Capacity);
    private readonly object gate = new();
    private long? lastEstimateAt;
    private double lastEstimate;
    private readonly record struct ClockSample(long ReceivedAt, long Rtt, double Offset);

    internal void Observe(long sentAt, long receivedAt, long relayAt)
    {
        long rtt = receivedAt - sentAt;
        if (relayAt <= 0 || rtt is < 0 or >= FreshMilliseconds) return;
        lock (gate)
        {
            if (recent.Count == Capacity) recent.Dequeue();
            recent.Enqueue(new(receivedAt, rtt, relayAt - (sentAt + rtt / 2.0)));
        }
    }

    internal bool TryEstimate(long now, out double relayMs)
    {
        relayMs = 0;
        lock (gate)
        {
            ClockSample? best = null;
            foreach (var sample in recent)
                if (now - sample.ReceivedAt is >= 0 and < FreshMilliseconds &&
                    (best == null || sample.Rtt <= best.Value.Rtt))
                    best = sample;
            if (best is not { } selected)
            {
                lastEstimateAt = null;
                return false;
            }

            double desired = now + selected.Offset;
            if (lastEstimateAt is { } prior && now - prior < FreshMilliseconds)
            {
                double elapsed = Math.Max(0, now - prior);
                // Moving to a better clock sample is a correction, not a seek.
                desired = Math.Clamp(desired, lastEstimate + elapsed * .90, lastEstimate + elapsed * 1.10);
            }
            lastEstimateAt = now;
            relayMs = lastEstimate = desired;
            return true;
        }
    }
}
