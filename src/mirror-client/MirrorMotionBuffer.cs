namespace TimelineRecorder.Mirror.V3;

// Render a bounded history on the publisher's monotonic clock. Network/OS clocks need not agree.
internal sealed class MirrorMotionBuffer
{
    internal readonly record struct Sample(long Sequence, long At, MirrorActorFrame Frame);
    internal readonly record struct Playback(Sample Before, Sample? After, float Amount, double At);
    private const int Capacity = 80;
    private const double InitialDelayMs = 250;
    private const double MaximumDelayMs = 500;
    private const double ExtrapolationMs = 75;
    private readonly List<Sample> frames = new(Capacity);
    private double receivedAt;
    private double firstArrival;
    private double previousRender;
    private double jitter;
    private double? cursor;

    internal void Add(long sequence, long at, double arrival, MirrorActorFrame frame)
    {
        if (frames.Count != 0)
        {
            var last = frames[^1];
            if (at < last.At) return;
            if (at == last.At)
            {
                frames[^1] = new(sequence, at, frame);
                return;
            }
            if (at - last.At > 1000)
            {
                Clear();
                frames.Add(last with { At = at - 200 });
                firstArrival = receivedAt = arrival;
            }
            double deviation = Math.Abs((arrival - receivedAt) - (double)(at - last.At));
            jitter += (Math.Min(deviation, 500) - jitter) / 12;
        }
        else firstArrival = arrival;
        receivedAt = arrival;
        if (frames.Count == Capacity) frames.RemoveAt(0);
        frames.Add(new(sequence, at, frame));
    }

    internal Playback? Read(double now)
    {
        if (frames.Count == 0) return null;
        var newest = frames[^1];
        double lag = Math.Clamp(InitialDelayMs + jitter * 3, InitialDelayMs, MaximumDelayMs);
        if (cursor == null)
        {
            if (now - firstArrival < lag) return null;
            cursor = frames[0].At;
            previousRender = now;
        }
        else
        {
            double tick = Math.Clamp(now - previousRender, 0, 100);
            double buffered = newest.At - cursor.Value;
            // Spread changes in the target delay across render frames, keeping playback monotonic.
            double speed = Math.Clamp(1 + (buffered - lag) / 450, .75, 1.30);
            double limit = newest.At + (frames.Count > 1 ? ExtrapolationMs : 0);
            cursor = Math.Max(cursor.Value, Math.Min(limit, cursor.Value + tick * speed));
            previousRender = now;
        }

        double playbackAt = Math.Max(frames[0].At, cursor.Value);
        int upper = frames.FindIndex(sample => sample.At > playbackAt);
        if (upper >= 1)
        {
            var a = frames[upper - 1];
            var b = frames[upper];
            if (upper > 2) frames.RemoveRange(0, upper - 2);
            return new(a, b, (float)((playbackAt - a.At) / (b.At - a.At)), playbackAt);
        }
        if (frames.Count < 2 || playbackAt <= newest.At)
            return new(newest, null, 0, playbackAt);
        var previous = frames[^2];
        // After a very large source gap or a discontinuity do not project that velocity further.
        double interval = newest.At - previous.At;
        float extrapolation = interval is > 0 and <= 200
            ? (float)Math.Min((playbackAt - newest.At) / interval, .75)
            : 0;
        return extrapolation > 0 ? new(previous, newest, 1 + extrapolation, playbackAt) :
            new(newest, null, 0, playbackAt);
    }

    internal void Clear()
    {
        frames.Clear(); cursor = null; jitter = 0;
        firstArrival = receivedAt = previousRender = 0;
    }
}
