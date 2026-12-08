using System.Diagnostics;
using System.Numerics;

namespace TimelineRecorder.Mirror.V3;

// Render a bounded history on the publisher's monotonic clock. Network/OS clocks need not agree.
internal sealed class MirrorMotionBuffer
{
    internal readonly record struct Sample(long Sequence, long At, MirrorActorFrame Frame);
    internal readonly record struct Playback(Sample Before, Sample? After, float Amount, double At);
    internal readonly record struct Diagnostics(int Frames, double AheadMs, double TargetMs, double JitterMs,
        double? ReceiveAgeMs, double? DisplayAgeMs, bool Exhausted, long Exhaustions, long Stale, long Duplicates, long Corrections, long PositionCorrections, float? LastCorrectionUnits);
    private const int Capacity = 80;
    private const int MaxSkippedHistoryMs = 300;
    private const float RootJumpDistance = 8f;
    private const double InitialDelayMs = 250;
    private const double MaximumDelayMs = 500;
    private const double ExtrapolationMs = 75;
    private const double RelayStartupDelayMs = 320;
    private const double RelayStableDelayMs = 260;
    private const double RelayStableWindowMs = 2400;
    private const double RelayMaximumSourceGapMs = 75;
    private const double RelayMaximumArrivalGapMs = 140;
    private const double RelayMaximumVariationMs = 30;
    private const double RelayDelaySlew = .10;
    private readonly List<Sample> frames = new(Capacity);
    private double receivedAt;
    private double firstArrival;
    private double previousRender;
    private double jitter;
    private double arrivalJitter;
    private double? latestArrival, jitterArrival;
    private long? latestRelayArrival;
    private bool exhausted;
    private long exhaustions, stale, duplicates, corrections, positionCorrections;
    private float? lastCorrectionUnits;
    private double? cursor;
    private double? sourceToRelayOffset;
    private double relayToClientOffset = double.PositiveInfinity;
    private double? relayStableSince;
    private double relayDelayMs = RelayStartupDelayMs;

    internal static bool IsPositionJump(Vector3 from, Vector3 to) =>
        Vector3.DistanceSquared(from, to) >= RootJumpDistance * RootJumpDistance;

    internal static double MonotonicMilliseconds() => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()).TotalMilliseconds;

    internal void Add(long sequence, long at, double arrival, MirrorActorFrame frame, long? relayAcceptedAt = null)
    {
        if (relayAcceptedAt is { } relayAt)
            AddRelaySample(sequence, at, arrival, frame, relayAt);
        else
        {
            if (sourceToRelayOffset.HasValue) Clear();
            AddLegacySample(sequence, at, arrival, frame);
        }
    }

    private void AddRelaySample(long sequence, long at, double arrival, MirrorActorFrame frame, long relayAt)
    {
        if (frames.Count != 0 && sourceToRelayOffset == null) Clear();
        if (frames.Count != 0)
        {
            var last = frames[^1];
            if (sequence <= last.Sequence) { duplicates++; return; }
            if (at < last.At) { stale++; return; }
            if (at == last.At)
            {
                ReplaceSample(last, sequence, at, arrival, frame);
                return;
            }
            if (at - last.At > 1000) Clear();
        }
        // Anchor the source timeline to the relay's monotonic clock. Preserve capture
        // spacing across publisher-to-relay bursts instead of treating arrivals as motion.
        if (jitterArrival is { } previousArrival && latestRelayArrival is { } previousRelay)
        {
            double arrivalGap = arrival - previousArrival;
            double sourceGap = at - frames[^1].At;
            double deviation = Math.Abs(arrivalGap - (relayAt - previousRelay));
            arrivalJitter += (Math.Min(deviation, 500) - arrivalJitter) / 12;
            if (sourceGap > RelayMaximumSourceGapMs || arrivalGap > RelayMaximumArrivalGapMs ||
                Math.Abs(arrivalGap - sourceGap) > RelayMaximumVariationMs)
                relayStableSince = arrival;
        }
        relayStableSince ??= arrival;
        latestArrival = jitterArrival = arrival;
        latestRelayArrival = relayAt;
        sourceToRelayOffset ??= (double)relayAt - at;
        relayToClientOffset = Math.Min(relayToClientOffset, arrival - relayAt);
        if (frames.Count == Capacity) frames.RemoveAt(0);
        frames.Add(new(sequence, at, frame));
    }

    private void AddLegacySample(long sequence, long at, double arrival, MirrorActorFrame frame)
    {
        if (frames.Count != 0)
        {
            var last = frames[^1];
            if (sequence <= last.Sequence) { duplicates++; return; }
            if (at < last.At) { stale++; return; }
            if (at == last.At)
            {
                ReplaceSample(last, sequence, at, arrival, frame);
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
        latestArrival = receivedAt = arrival;
        if (frames.Count == Capacity) frames.RemoveAt(0);
        frames.Add(new(sequence, at, frame));
    }

    internal Playback? Read(double now, double minimumDelayMs = 0)
    {
        if (frames.Count == 0) return null;
        var newest = frames[^1];
        double lag = Math.Max(minimumDelayMs, Math.Clamp(InitialDelayMs + jitter * 3, InitialDelayMs, MaximumDelayMs));
        if (sourceToRelayOffset is { } offset)
        {
            double tick = cursor.HasValue ? Math.Max(0, now - previousRender) : 0;
            bool stable = jitterArrival is { } lastReceipt && relayStableSince is { } since &&
                lastReceipt - since >= RelayStableWindowMs && now - lastReceipt <= RelayMaximumArrivalGapMs;
            double goal = stable ? RelayStableDelayMs : RelayStartupDelayMs;
            double slew = tick * RelayDelaySlew;
            relayDelayMs += Math.Clamp(goal - relayDelayMs, -slew, slew);
            double desired = now - relayToClientOffset - offset - Math.Max(minimumDelayMs, relayDelayMs);
            if (cursor == null && desired < frames[0].At) return null;
            SetExhausted(desired > newest.At + 1);
            double bounded = Math.Min(desired, newest.At);
            double advance = tick * (1 + RelayDelaySlew);
            cursor = cursor is { } lastCursor ? Math.Max(lastCursor, Math.Min(bounded, lastCursor + advance)) : bounded;
            previousRender = now;
        }
        else if (cursor == null)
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
            double limit = newest.At + (minimumDelayMs == 0 && frames.Count > 1 ? ExtrapolationMs : 0);
            SetExhausted(tick > 0 && cursor.Value + tick * speed > limit + 1);
            cursor = Math.Max(cursor.Value, Math.Min(limit, cursor.Value + tick * speed));
            previousRender = now;
        }

        return SelectAt(Math.Max(frames[0].At, cursor.Value), extrapolate: minimumDelayMs == 0 && !sourceToRelayOffset.HasValue);
    }

    internal bool HasStateAt(double sourceAt) => frames.Count != 0 && sourceAt >= frames[0].At;

    internal Playback? ReadAt(double sourceAt) =>
        HasStateAt(sourceAt) ? SelectAt(sourceAt, extrapolate: false) : null;

    private Playback SelectAt(double playbackAt, bool extrapolate)
    {
        var newest = frames[^1];
        int upper = frames.FindIndex(sample => sample.At > playbackAt);
        if (upper >= 1)
        {
            var a = frames[upper - 1];
            var b = frames[upper];
            // Keep the old complete state until the new capture is due on the playback clock.
            if (IsPositionJump(a.Frame.Root.Position, b.Frame.Root.Position))
                return new(a, null, 0, playbackAt);
            return new(a, b, (float)((playbackAt - a.At) / (b.At - a.At)), playbackAt);
        }
        if (!extrapolate || frames.Count < 2 || playbackAt <= newest.At)
            return new(newest, null, 0, playbackAt);
        var previous = frames[^2];
        // After a very large source gap or a discontinuity do not project that velocity further.
        double interval = newest.At - previous.At;
        float extrapolation = interval is > 0 and <= 200 && !IsPositionJump(previous.Frame.Root.Position, newest.Frame.Root.Position)
            ? (float)Math.Min((playbackAt - newest.At) / interval, .75)
            : 0;
        return extrapolation > 0 ? new(previous, newest, 1 + extrapolation, playbackAt) :
            new(newest, null, 0, playbackAt);
    }

    internal IReadOnlyList<MirrorActorFrame> MarkDisplayed(Sample? previous, Sample current)
    {
        if (previous?.Sequence == current.Sequence) return [];
        int currentIndex = frames.FindIndex(sample => sample.Sequence == current.Sequence);
        if (currentIndex < 1) return [];

        IReadOnlyList<MirrorActorFrame> skipped = [];
        if (previous is { } before && current.At - before.At is > 0 and <= MaxSkippedHistoryMs)
        {
            int previousIndex = frames.FindIndex(sample => sample.Sequence == before.Sequence && sample.At == before.At);
            if (previousIndex >= 0 && previousIndex + 1 < currentIndex)
                skipped = frames.GetRange(previousIndex + 1, currentIndex - previousIndex - 1)
                    .Select(sample => sample.Frame).ToArray();
        }
        // Keep one prior sample for legacy root extrapolation. Readers that only
        // inspect the scene clock must leave the animation history available.
        if (currentIndex > 1) frames.RemoveRange(0, currentIndex - 1);
        return skipped;
    }

    internal Diagnostics ReadDiagnostics(double now)
    {
        double ahead = frames.Count == 0 ? 0 : Math.Max(0, frames[^1].At - (cursor ?? frames[0].At));
        double? age = cursor is { } at && sourceToRelayOffset is { } offset
            ? Math.Max(0, now - relayToClientOffset - offset - at) : null;
        return new(frames.Count, ahead,
            sourceToRelayOffset.HasValue ? relayDelayMs : Math.Clamp(InitialDelayMs + jitter * 3, InitialDelayMs, MaximumDelayMs),
            sourceToRelayOffset.HasValue ? arrivalJitter : jitter,
            latestArrival is { } arrival ? Math.Max(0, now - arrival) : null, age,
            exhausted, exhaustions, stale, duplicates, corrections, positionCorrections, lastCorrectionUnits);
    }

    private void ReplaceSample(Sample prior, long sequence, long at, double arrival, MirrorActorFrame frame)
    {
        frames[^1] = new(sequence, at, frame);
        corrections++;
        float delta = Vector3.Distance(prior.Frame.Root.Position, frame.Root.Position);
        if (delta > 0)
        {
            positionCorrections++;
            lastCorrectionUnits = delta;
        }
        latestArrival = arrival;
    }

    private void SetExhausted(bool value)
    {
        if (value && !exhausted) exhaustions++;
        exhausted = value;
    }

    internal void Clear()
    {
        frames.Clear(); cursor = null; jitter = arrivalJitter = 0;
        latestArrival = jitterArrival = null;
        latestRelayArrival = null;
        exhausted = false;
        sourceToRelayOffset = null;
        relayToClientOffset = double.PositiveInfinity;
        relayStableSince = null;
        relayDelayMs = RelayStartupDelayMs;
        firstArrival = receivedAt = previousRender = 0;
    }
}
