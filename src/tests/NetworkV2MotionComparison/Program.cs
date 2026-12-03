using System.Globalization;
using System.Numerics;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int seeds = 20;
const int seconds = 8;
const int endTick = seconds * Playback.RenderHz;
using var trace = new StreamWriter(args.Single());
trace.WriteLine("link,hz,model,render_ms,source_ms,x,y,z,yaw");
Console.WriteLine("link,hz,model,seeds,age_p95_ms,speed_error_p95_m_s,freeze_pct,longest_freeze_ms,backward_frames,path_error_p95_m,yaw_error_p95_rad,stop_overshoot_p95_m,jump_apex_error_p95_m,dash_edge_p95_ms,steady_age_p95_ms");

Link[] links =
[
    new("lan", 12, 2, 0, false),
    new("jitter-loss", 50, 28, .02, false),
    new("high-latency", 155, 35, .02, true),
    new("ordered-hol", 65, 30, .02, true),
    new("ordered-gap", 65, 20, 0, true)
];
foreach (var link in links)
foreach (int hz in new[] { 10, 20, 30, 60 })
{
    Dictionary<string, Results> byModel = [];
    for (int seed = 0; seed < seeds; seed++)
    {
        var packets = Generate(link, hz, seed);
        foreach (var (name, model) in Playback.Models())
        {
            if (!byModel.TryGetValue(name, out var aggregate)) byModel[name] = aggregate = new();
            Run(link, hz, seed, name, model, packets, aggregate);
        }
    }
    foreach (var (model, result) in byModel)
    {
        if (model == "aaa-v2-relay" &&
            (result.Backward != 0 || hz >= 20 && link.Name == "ordered-hol" && result.Frozen != 0))
            throw new InvalidOperationException($"Relay playback regressed under {link.Name} at {hz} Hz.");
        Console.WriteLine($"{link.Name},{hz},{model},{seeds},{P95(result.Age):F2},{P95(result.SpeedError):F3}," +
            $"{100d * result.Frozen / result.SpeedError.Count:F2},{result.LongestFreeze * Playback.StepMs:F1},{result.Backward}," +
            $"{P95(result.PathError):F4},{P95(result.YawError):F4},{P95(result.Overshoot):F4},{P95(result.ApexError):F4}," +
            $"{P95(result.DashDelay):F1},{P95(result.SteadyAge):F2}");
    }
}
Console.Error.WriteLine("PASS 1,600 four-model runs share a deterministic source and packet schedule");
Console.Error.WriteLine("PASS relay playback stays forward and holds no constant-motion frames at 20/30/60 Hz under the 200 ms ordered stall");

List<Sample> Generate(Link link, int hz, int seed)
{
    var rng = new Random(8523 + seed);
    List<Sample> packets = [];
    double lastReceive = 0;
    long sequence = 0;
    for (long tick = 0; tick <= endTick; tick += Playback.RenderHz / hz)
    {
        sequence++;
        double capture = tick * Playback.StepMs;
        double leg = link.OneWay / 2;
        double publisherToRelay = leg + (2 * rng.NextDouble() - 1) * link.Jitter / 2;
        double relayToReceiver = leg + (2 * rng.NextDouble() - 1) * link.Jitter / 2;
        double arrival = capture + publisherToRelay + relayToReceiver;
        bool loss = tick != 0 && rng.NextDouble() < link.Loss;
        if (!link.Ordered && loss) continue;
        if (link.Ordered)
        {
            if (loss || link.Name == "ordered-hol" &&
                (capture is >= 1000 and < 1060 or >= 3150 and < 3210 or >= 4960 and < 5020))
                arrival += 200;
            if (link.Name == "ordered-gap" && arrival is >= 1200 and < 1800)
                arrival = 1800;
            arrival = Math.Max(lastReceive + .2, arrival);
            lastReceive = arrival;
        }
        packets.Add(new(sequence, tick, arrival, (long)Math.Round(capture + publisherToRelay), Truth(capture)));
    }
    return packets.OrderBy(packet => packet.Arrival).ToList();
}

void Run(Link link, int hz, int seed, string name, Playback.ISampler model, List<Sample> packets, Results result)
{
    Display? last = null;
    int next = 0, freeze = 0;
    double overshoot = 0, dash = double.NaN;
    float apex = 0;
    for (int tick = 0; tick <= endTick; tick++)
    {
        double now = tick * Playback.StepMs;
        while (next < packets.Count && packets[next].Arrival <= now)
            model.Add(packets[next++]);
        if (model.Read(now) is not { } display) continue;
        var position = display.Motion.Position;
        if (!double.IsFinite(display.CaptureMs) || !float.IsFinite(position.LengthSquared()) || !float.IsFinite(display.Motion.Yaw))
            throw new InvalidOperationException($"Non-finite motion for {name}/{link.Name}/{hz}/{seed}.");

        if (now is >= 800 and <= 7000)
        {
            result.Age.Add(now - display.CaptureMs);
            var expected = Truth(display.CaptureMs);
            result.PathError.Add(Vector3.Distance(expected.Position, position));
            if (display.CaptureMs is >= 2750 and <= 3230)
                result.YawError.Add(Math.Abs(MathF.IEEERemainder(expected.Yaw - display.Motion.Yaw, MathF.Tau)));
        }
        if (now is >= 4500 and <= 7000) result.SteadyAge.Add(now - display.CaptureMs);
        if (last is { } prior && display.CaptureMs is >= 720 and <= 1820 && now < 2600)
        {
            double speed = (position.X - prior.Motion.Position.X) * Playback.RenderHz;
            result.SpeedError.Add(Math.Abs(speed - 4));
            freeze = Math.Abs(speed) <= .01 ? freeze + 1 : 0;
            if (freeze != 0) result.Frozen++;
            result.LongestFreeze = Math.Max(result.LongestFreeze, freeze);
            if (speed < -.01) result.Backward++;
        }
        else freeze = 0;

        if (display.CaptureMs is >= 2000 and <= 2750) overshoot = Math.Max(overshoot, position.X - 6);
        apex = Math.Max(apex, position.Y);
        if (position.X > 6.25f && double.IsNaN(dash)) dash = now - 5020;
        if (seed == 0 && hz == 20)
            trace.WriteLine($"{link.Name},{hz},{name},{now:F3},{display.CaptureMs:F3},{position.X:F5},{position.Y:F5},{position.Z:F5},{display.Motion.Yaw:F5}");
        last = display;
    }
    if (double.IsNaN(dash)) throw new InvalidOperationException($"Dash movement missing in {name}/{link.Name}/{hz}/{seed}.");
    result.DashDelay.Add(dash);
    result.Overshoot.Add(overshoot);
    result.ApexError.Add(Math.Abs(apex - 1.2));
}

static Motion Truth(double ms)
{
    double t = ms / 1000;
    float x = (float)(Math.Clamp(4 * (t - .5), 0, 6) + Math.Clamp(12.5 * (t - 5), 0, 3));
    float z = (float)Math.Clamp(3 * (t - 2.8), 0, 3.3);
    float y = (float)Math.Max(0, 1.2 * (1 - Math.Pow((t - 3.5) / .4, 2)));
    float yaw = MathF.IEEERemainder(3.04f + (float)Math.Clamp((ms - 2710) / 550, 0, 1) * .25f, MathF.Tau);
    return new(new(x, y, z), yaw);
}

static double P95(List<double> values)
{
    if (values.Count == 0) throw new InvalidOperationException("A comparison window did not contain samples.");
    values.Sort();
    return values[(int)Math.Ceiling(values.Count * .95) - 1];
}

internal sealed record Link(string Name, double OneWay, double Jitter, double Loss, bool Ordered);

internal sealed class Results
{
    internal readonly List<double> Age = [], SteadyAge = [], SpeedError = [], PathError = [], YawError = [], Overshoot = [], ApexError = [], DashDelay = [];
    internal int Frozen, LongestFreeze, Backward;
}
