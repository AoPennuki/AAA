using System.Globalization;
using System.Numerics;
using TimelineRecorder.Mirror.V3;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var role = Guid.Parse("e1c2be83-c589-40ba-b6f5-501cc1739ebb");
MirrorActorFrame Frame(float x) => new(role, new(new(x, 0, 0), 0, null), [], default, default);
var buffer = new MirrorMotionBuffer();
buffer.Add(1, 0, 10060, Frame(0), 20000);
buffer.Add(2, 50, 10120, Frame(1), 20078);
buffer.Add(1, 75, 10155, Frame(100), 20094); // lower sequence with a forged-later capture
buffer.Add(3, 50, 10160, Frame(2), 20102); // same-capture authorized correction
buffer.Add(4, 20, 10175, Frame(-3), 20116); // higher sequence with stale capture
buffer.Add(5, 100, 10190, Frame(3), 20125);
if (buffer.Read(10320) != null || buffer.Read(10440) is not { Before.Sequence: 3, After.Sequence: 5 })
    throw new InvalidOperationException("Relay clock must buffer, reject stale positions and retain a same-sample edit.");
buffer.Clear();
buffer.Add(1, 0, 20000, Frame(0), 90000);
if (buffer.Read(20319) != null || buffer.Read(20321) is not { Before.Sequence: 1 })
    throw new InvalidOperationException("Reconnect must start with a fresh clock mapping.");
Console.Error.WriteLine("PASS stale and duplicate frames, same-sample corrections, clock reset");
VerifyStableRelayDelay();
CueClockProbe.Verify();

Console.WriteLine("profile,hz,clock,display_age_p95_ms,constant_speed_p95_error_m_s,constant_freeze_pct,backwards");
foreach (var profile in new[] { "lan", "jitter", "ordered-hol" })
foreach (int hz in new[] { 10, 20, 30, 60 })
foreach (bool anchored in new[] { false, true })
{
    List<double> age = new(), speedError = new();
    int stationary = 0, backwards = 0;
    for (int seed = 1; seed <= 20; seed++)
    {
        var rng = new Random(seed);
        buffer.Clear();
        var packets = new Queue<(long Capture, long Relay, double Receive, long Sequence)>();
        long lastRelay = 0;
        double lastDelivery = 0;
        for (long index = 0; index <= hz * 8; index++)
        {
            long capture = (long)Math.Round(index * (1000d / hz));
            if (index != 0 && profile == "jitter" && rng.NextDouble() < .02) continue;
            double offset = profile switch { "lan" => 6, "jitter" => 25, _ => 32 };
            double spread = profile switch { "lan" => 2, "jitter" => 19, _ => 24 };
            long relay = Math.Max(lastRelay, capture + (long)(offset + (rng.NextDouble() * 2 - 1) * spread));
            double arrival = relay + offset + (rng.NextDouble() * 2 - 1) * spread;
            if (profile == "ordered-hol" && index % (hz * 2) == hz) arrival += 200;
            arrival = Math.Max(lastDelivery + .01, arrival);
            packets.Enqueue((capture, lastRelay = relay, lastDelivery = arrival, index + 1));
        }
        double? previousX = null;
        for (int render = 0; render < 8 * 120; render++)
        {
            double now = render * (1000d / 120);
            while (packets.TryPeek(out var packet) && packet.Receive <= now)
            {
                packets.Dequeue();
                buffer.Add(packet.Sequence, packet.Capture, packet.Receive, Frame(Travel(packet.Capture)),
                    anchored ? packet.Relay : null);
            }
            if (buffer.Read(now) is not { } read) continue;
            double x = read.After is { } next ? read.Before.Frame.Root.Position.X +
                (next.Frame.Root.Position.X - read.Before.Frame.Root.Position.X) * read.Amount : read.Before.Frame.Root.Position.X;
            age.Add(now - read.At);
            if (previousX is { } previous && read.At is > 700 and < 3400)
            {
                double speed = (x - previous) * 120;
                speedError.Add(Math.Abs(4 - speed));
                if (Math.Abs(speed) < .01) stationary++;
                if (speed < -.01) backwards++;
            }
            previousX = x;
        }
    }
    Console.WriteLine($"{profile},{hz},{(anchored ? "relay-320" : "r40")},{P95(age):F2},{P95(speedError):F3},{100d * stationary / speedError.Count:F2},{backwards}");
}

static float Travel(long at) => Math.Min(at, 3600) * .004f + Math.Max(0, at - 4250) * .004f;

void VerifyStableRelayDelay()
{
    foreach (int outage in new[] { 200, 600 })
    {
        var playback = new MirrorMotionBuffer();
        double? last = null;
        double runningAge = 0;
        long sequence = 0, capture = 0;
        int freeze = 0, longestFreeze = 0;
        const long start = 6000;
        long end = start + outage;
        for (long now = 0; now <= 7600; now += 10)
        {
            // The relay keeps accepting captures while downstream delivery is held.
            bool pause = now >= start && now < end;
            while (!pause && capture + 20 <= now)
            {
                var arrival = capture + 20 < end && capture + 20 >= start ? now : capture + 20;
                playback.Add(++sequence, capture, arrival, Frame(capture / 250f), capture + 10);
                capture += 50;
            }
            if (playback.Read(now) is not { } current) continue;
            if (last is { } prior)
            {
                if (current.At < prior - .001 || current.At - prior > 11.001 || current.At > capture - 50)
                    throw new InvalidOperationException("Adaptive playback jumped, reversed, or crossed the last known capture.");
                freeze = current.At - prior <= .001 ? freeze + 1 : 0;
                longestFreeze = Math.Max(longestFreeze, freeze);
            }
            last = current.At;
            if (now == 5600) runningAge = now - current.At;
        }
        Console.Error.WriteLine($"METRICS late_stall_ms={outage} settled_age_ms={runningAge:0} max_hold_ms={longestFreeze * 10}");
        if (Math.Abs(runningAge - 280) > .01 || (outage == 200 ? longestFreeze != 0 : longestFreeze == 0) ||
            playback.ReadDiagnostics(7600).TargetMs != 320)
            throw new InvalidOperationException("Stable delay, late stalls, or cautious recovery is incorrect.");
        playback.Clear();
        playback.Add(1, 0, 80_000, Frame(0), 40_000);
        if (playback.Read(80_319) != null || playback.Read(80_321) == null ||
            playback.ReadDiagnostics(80_321).TargetMs != 320)
            throw new InvalidOperationException("A new stream inherited the previous stream's lower target.");
    }
    Console.Error.WriteLine("PASS stable relay delay absorbs a late 200 ms stall, holds during 600 ms, and resets on rejoin");
}
static double P95(List<double> values)
{
    values.Sort();
    return values[(int)Math.Ceiling(values.Count * .95) - 1];
}
