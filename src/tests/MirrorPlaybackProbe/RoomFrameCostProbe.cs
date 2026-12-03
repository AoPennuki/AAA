using System.Diagnostics;
using System.Numerics;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

internal static class RoomFrameCostProbe
{
    private const int PerBuilder = 48;
    private const string Layout = "qa.lvb";
    private readonly record struct Frame(double At, double HostMs, long HostBytes, double GuestMs, long GuestBytes,
        float GuestOnHost, float HostOnGuest);

    internal static void Run(string fixture, string directory)
    {
        if (typeof(AaaMirrorRuntime).Assembly.GetManifestResourceInfo("AAA.MirrorRelayEndpoint") != null ||
            !Uri.TryCreate(Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST"), UriKind.Absolute, out var endpoint) ||
            !endpoint.IsLoopback) throw new InvalidOperationException("Use an isolated loopback service for the frame benchmark.");
        var models = TimelineIo.LoadSceneProject(fixture).SceneObjects;
        var gate = models.Single(row => row.Name == "格里达尼亚白狼门");
        var moon = models.Single(row => row.Name == "影之国巨月");
        var hostGame = new TestGame { ModelsReady = true, NetworkFixture = true, SourceX = 20 };
        var guestGame = new TestGame { ModelsReady = true, NetworkFixture = true, SourceX = -20 };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        hostGame.AttachScene(hostEditor);
        guestGame.AttachScene(guestEditor);
        Fill(hostEditor, "房主");
        var edit = Fill(guestEditor, "访客");
        var host = Client(hostEditor, "A");
        var guest = Client(guestEditor, "B");
        try
        {
            host.Create();
            Wait(() => host.Snapshot.Invitation != null, "room creation");
            guest.Join(host.Snapshot.Invitation!);
            Wait(() => Ready(host, hostEditor, "B") && Ready(guest, guestEditor, "A"), "actors and scenery on both clients");
            var guestActor = hostEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "B").Binding.GameObjectId;
            var hostActor = guestEditor.ActorWorkspaceEntries.Single(a => a.DisplayName == "A").Binding.GameObjectId;
            var frames = new List<Frame>(400);
            const double interval = 1000d / 60;
            const double warmup = 1400;
            var clock = Stopwatch.StartNew();
            for (double due = 0; due < 7400;)
            {
                while (clock.Elapsed.TotalMilliseconds < due)
                {
                    if (due - clock.Elapsed.TotalMilliseconds > 2) Thread.Sleep(1);
                    else Thread.Yield();
                }
                var at = clock.Elapsed.TotalMilliseconds;
                hostGame.SourceX = 20 + (float)(at / 500);
                guestGame.SourceX = -20 - (float)(at / 500);
                var (hostMs, hostBytes) = Step(host);
                var (guestMs, guestBytes) = Step(guest);
                if (at >= warmup) frames.Add(new(at - warmup, hostMs, hostBytes, guestMs, guestBytes,
                    hostGame.Roots[guestActor].X, guestGame.Roots[hostActor].X));
                // A blocked framework misses a display slot. Do not synthesize catch-up game frames.
                due = (Math.Floor(clock.Elapsed.TotalMilliseconds / interval) + 1) * interval;
            }
            Directory.CreateDirectory(directory);
            File.WriteAllLines(Path.Combine(directory, "frames.csv"),
                new[] { "elapsedMs,hostMs,hostAllocatedBytes,guestMs,guestAllocatedBytes,guestOnHostX,hostOnGuestX" }
                    .Concat(frames.Select(f => FormattableString.Invariant(
                        $"{f.At:F4},{f.HostMs:F4},{f.HostBytes},{f.GuestMs:F4},{f.GuestBytes},{f.GuestOnHost:R},{f.HostOnGuest:R}"))));
            var times = frames.SelectMany(f => new[] { f.HostMs, f.GuestMs }).Order().ToArray();
            int progress = 0, reverse = 0;
            foreach (var (p, n) in frames.Zip(frames.Skip(1)))
            {
                if (n.GuestOnHost < p.GuestOnHost - .0001f && n.HostOnGuest > p.HostOnGuest + .0001f) progress++;
                if (n.GuestOnHost > p.GuestOnHost + .0001f || n.HostOnGuest < p.HostOnGuest - .0001f) reverse++;
            }
            Console.WriteLine(FormattableString.Invariant(
                $"FRAME-COST placements={PerBuilder * 2} frames={frames.Count} pairedProgress={progress}/{frames.Count - 1} reverse={reverse} clientP95Ms={times[(int)(times.Length * .95)]:F3} clientP99Ms={times[(int)(times.Length * .99)]:F3} clientBytesPerFrame={frames.Average(f => (f.HostBytes + f.GuestBytes) / 2d):F0}"));
            if (progress < frames.Count / 2 || reverse != 0) throw new InvalidOperationException("Both actor outputs must move continuously in the requested direction.");
            string name = "改名后的原版门";
            guestEditor.RenameSceneObject(edit, name);
            var part = edit.ModelParts![0];
            edit.ModelParts[0] = part with { Position = part.Position + Vector3.UnitY };
            Wait(() => hostEditor.SceneObjects.Any(e => e.SharedPlacementId == edit.SharedPlacementId && e.Name == name &&
                e.ModelParts?.FirstOrDefault() == edit.ModelParts[0]), "renamed assembly and original part edit after static samples");
            Console.WriteLine("PASS moving actors, original model placements and a later assembly edit reached both room editors");
        }
        finally { guest.ShutdownOnFramework(); host.ShutdownOnFramework(); }

        SceneObjectEntry Fill(TimelineController editor, string builder)
        {
            SceneObjectEntry? first = null;
            for (int i = 0; i < PerBuilder; i++)
            {
                var model = i % 12 == 0 ? gate : moon;
                var row = editor.AddSceneObject(model.Kind, model.Path, displayName: $"{builder}-{model.Name}-{i}", modelParts: model.ModelParts)!;
                row.PartTracks = model.ClonePartTracks();
                first ??= row;
            }
            return first!;
        }

        static AaaMirrorRuntime Client(TimelineController editor, string name) => new(editor, TestGame.CreateLog(), () => name,
            id => id == 42, () => new ActorBinding { GameObjectId = 71, ObjectIndex = 1, Name = name }, hasSceneResource: _ => true);

        static bool Ready(AaaMirrorRuntime runtime, TimelineController editor, string other) =>
            runtime.Snapshot.SharedObjects?.Count(o => o.Local && o.Published) == PerBuilder &&
            editor.SceneObjects.Count == PerBuilder * 2 && editor.ActorWorkspaceEntries.Any(a => a.DisplayName == other);

        void Wait(Func<bool> done, string label)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(35))
            {
                host.Advance(Layout, _ => false);
                guest.Advance(Layout, _ => false);
                if (done()) return;
                Thread.Sleep(8);
            }
            throw new TimeoutException($"{label}: scene counts {hostEditor.SceneObjects.Count}/{guestEditor.SceneObjects.Count}");
        }
    }

    private static (double Ms, long Bytes) Step(AaaMirrorRuntime runtime)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        runtime.Advance(Layout, _ => false);
        return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
