using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

internal static class NetworkDiagnosticsProbe
{
    private const string Layout = "diagnostics-probe.lvb";

    internal static void Run(Uri endpoint, string? traceDirectory = null)
    {
        CheckMotionMetrics();
        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", endpoint.AbsoluteUri);
        var sourceGame = new TestGame { ModelsReady = true, SourceX = 15, SourceMotion = new(42, .04f, true, 1) };
        sourceGame.FiniteNativeClips.Add(42);
        var observerGame = new TestGame { ModelsReady = true, SourceX = 25 };
        using var sourceEditor = sourceGame.CreateEditor();
        using var observerEditor = observerGame.CreateEditor();
        static ActorBinding Player(string name) => new() { GameObjectId = 71, ObjectIndex = 1, Name = name };
        var source = TestGame.CreateNetworkRuntime(sourceEditor, TestGame.CreateLog(), () => "DiagSource",
            _ => true, () => Player("DiagSource"));
        var observer = TestGame.CreateNetworkRuntime(observerEditor, TestGame.CreateLog(), () => "DiagObserver",
            _ => true, () => Player("DiagObserver"));
        if (traceDirectory != null) Directory.CreateDirectory(traceDirectory);
        string path = traceDirectory != null ? Path.Combine(traceDirectory, "observer.jsonl") :
            Path.Combine(Path.GetTempPath(), $"aaa-diagnostics-{Guid.NewGuid():N}.jsonl");
        string sourcePath = traceDirectory != null ? Path.Combine(traceDirectory, "source.jsonl") :
            Path.Combine(Path.GetTempPath(), $"aaa-diagnostics-source-{Guid.NewGuid():N}.jsonl");
        bool watch = false;
        try
        {
            source.Create();
            PumpUntil(() => source.Snapshot.Invitation != null, "source opens an isolated room");
            string code = source.Snapshot.Invitation!;
            observer.Join(code);
            PumpUntil(() => observer.Snapshot.HasRoom && source.Snapshot.PlayerRole.HasValue && observer.Snapshot.PlayerRole.HasValue,
                "observer joins and both sides publish unique identities");
            Require(observer.NetworkDiagnostics == null && observer.TraceInfo.Frames == 0,
                "diagnostics collection starts opt-in");
            Guid remote = source.Snapshot.PlayerRole!.Value;
            Guid local = observer.Snapshot.PlayerRole!.Value;
            watch = true;
            PumpUntil(() => observer.NetworkDiagnostics is { } diagnostics && diagnostics.Actors.Any(actor => actor.Role == remote &&
                actor.Status == MirrorActorPlaybackStatus.Current && actor.Game is { RootWrites: > 0, RootErrorUnits: 0, AnimationStarts: > 0 }) &&
                diagnostics.Actors.Any(actor => actor.Role == local && actor.Controller == observer.Snapshot.MemberId),
                "diagnostics observe role authority on both streams and receive-side game root readback");

            observer.SetDiagnosticsRecording(true);
            source.SetDiagnosticsRecording(true);
            sourceGame.SourceMotion = new(42, .32f, true, 1);
            PumpUntil(() => observerEditor.ActorWorkspaceEntries.SingleOrDefault(actor => actor.DisplayName == "DiagSource") is { } ghost &&
                observerEditor.ReadRoomActorFrame(ghost)?.AnimationPhases.Any(phase =>
                    phase.ActionTimelineId == 42 && Math.Abs(phase.SourceSeconds - .32f) < .00001f) == true &&
                observer.TraceInfo is { Recording: true, Frames: > 0 }, "diagnostics record the active animation and root stream");
            sourceGame.SourceMotion = new(42, .03f, true, 1);
            PumpUntil(() => observer.NetworkDiagnostics?.Actors.Any(actor => actor.Role == remote &&
                actor.Game is { AnimationStarts: >= 2, SameAnimationRestarts: >= 1 }) == true,
                "observed playback reports an applied same-action restart");

            var blocked = Stopwatch.StartNew();
            int step = 0;
            while (blocked.ElapsedMilliseconds < 420)
            {
                sourceGame.SourceX = 16 + ++step * .01f;
                source.Advance(Layout, _ => false);
                Thread.Sleep(10);
            }
            PumpUntil(() => observer.NetworkDiagnostics is
                {
                    Publisher: { SentBytes: > 0, AckMilliseconds: > 0 },
                    Subscriber: { ReceivedBytes: > 0, ParseMilliseconds: > 0 },
                    Rates: { ReceivedPerSecond: > 0, ReceivedBytesPerSecond: > 0 },
                    ReceiveQueuePeak: >= 3, ReceiveQueueNow: 0, ApplyMilliseconds: > 0
                } current && current.Actors.Any(actor => actor.Role == remote && actor.Motion is
                    { Frames: > 0, TargetMs: >= 250, DisplayAgeMs: >= 0, ReceiveAgeMs: >= 0 }),
                "actual WebSocket traffic, ACK timings and a stalled game-thread queue appear in diagnostics");
            var evidence = observer.NetworkDiagnostics!;
            Console.WriteLine($"METRICS gameThreadQueuePeak={evidence.ReceiveQueuePeak} receivedKiB={evidence.Subscriber.ReceivedBytes / 1024d:F2} applyMs={evidence.ApplyMilliseconds:F3}");

            observerGame.SourceX += 1;
            sourceGame.SourceX += 1;
            PumpUntil(() => source.NetworkDiagnostics?.Actors.Any(actor => actor.Role == local &&
                    actor.Received is { DeliverySequence: > 0, SourceSampleMs: > 0, ReceiveLocalMs: > 0 } &&
                    actor.Applied is { DeliverySequence: > 0, SourceCursorMs: > 0 }) == true &&
                observer.NetworkDiagnostics?.Actors.Any(actor => actor.Role == remote &&
                    actor.Received is { DeliverySequence: > 0, SourceSampleMs: > 0, RelayAcceptedAtMs: > 0 } &&
                    actor.Applied is { DeliverySequence: > 0, SourceCursorMs: > 0 }) == true,
                "both game-thread receivers report the received sequence and the interpolation actually applied");
            Require(source.NetworkDiagnostics?.Actors.Any(actor => actor.Role == remote &&
                    actor.Published is { DeliverySequence: > 0, CaptureToAckMs: >= 0 }) == true &&
                observer.NetworkDiagnostics?.Actors.Any(actor => actor.Role == local &&
                    actor.Published is { DeliverySequence: > 0, CaptureToAckMs: >= 0 }) == true,
                "source receipts retain the accepted relay sequence and local capture-to-ack interval");

            source.SetDiagnosticsRecording(false);
            source.ExportNetworkTrace(sourcePath);
            observer.Leave();
            PumpUntil(() => !observer.Snapshot.HasRoom && observer.TraceInfo is { Recording: false, Frames: > 0 } &&
                observer.NetworkDiagnostics == null, "leaving clears the live view and retains the stopped recording");
            observer.ExportNetworkTrace(path);
            PumpUntil(() => observer.ExportStatus?.StartsWith("已导出", StringComparison.Ordinal) == true && !observer.ExportingTrace,
                "a stopped trace can be exported after leaving the room");
            string[] records = File.ReadAllLines(path);
            using var header = JsonDocument.Parse(records[0]);
            Require(header.RootElement.GetProperty("Version").GetInt32() == 2 &&
                records.Length == observer.TraceInfo.Frames + 1, "JSONL has a versioned header and exactly one record per captured frame");
            bool sample = false;
            long previous = 0;
            foreach (string line in records.Skip(1))
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                long time = row.GetProperty("LocalTickMs").GetInt64();
                if (time < previous) throw new InvalidOperationException("Trace timestamps must be monotonic.");
                previous = time;
                sample |= row.GetProperty("ReceiveQueueBeforeDrain").GetInt32() >= 3;
            }
            Require(sample && records.All(line => !line.Contains(code, StringComparison.Ordinal) &&
                !line.Contains("DiagSource", StringComparison.Ordinal) && !line.Contains("DiagObserver", StringComparison.Ordinal) &&
                !line.Contains(endpoint.Host, StringComparison.Ordinal)),
                "export includes observed backlog without endpoint, invite or player names");
            PumpUntil(() => source.ExportStatus?.StartsWith("已导出", StringComparison.Ordinal) == true && !source.ExportingTrace,
                "the other client exports its independent trace for correlation");
        }
        finally
        {
            observer.ShutdownOnFramework();
            source.ShutdownOnFramework();
            if (traceDirectory == null)
            {
                File.Delete(path);
                File.Delete(sourcePath);
            }
        }

        void PumpUntil(Func<bool> condition, string label)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (watch) observer.WatchNetworkDiagnostics();
                source.Advance(Layout, _ => false);
                observer.Advance(Layout, _ => false);
                if (condition())
                {
                    Console.WriteLine("PASS " + label);
                    return;
                }
                Thread.Sleep(10);
            }
            throw new InvalidOperationException($"Timed out: {label}. {source.Snapshot.Status} / {observer.Snapshot.Status}");
        }
    }

    private static void CheckMotionMetrics()
    {
        var role = Guid.NewGuid();
        MirrorActorFrame Frame(float x) => new(role, new(new Vector3(x, 0, 0), 0, null), [], default, default);
        var buffer = new MirrorMotionBuffer();
        buffer.Add(1, 0, 1000, Frame(0), 50);
        buffer.Add(2, 50, 1090, Frame(1), 100);
        buffer.Add(1, 20, 1110, Frame(7), 120);
        buffer.Add(3, 25, 1120, Frame(7), 130);
        buffer.Add(4, 50, 1130, Frame(2), 140);
        var motion = buffer.ReadDiagnostics(1140);
        Require(motion is { Frames: 2, Stale: 1, Duplicates: 1, Corrections: 1, PositionCorrections: 1, LastCorrectionUnits: 1,
            JitterMs: > 0, ReceiveAgeMs: 10 },
            "motion diagnostics distinguish stale and duplicate samples, relay jitter and same-time root corrections");
        buffer.Read(2000);
        buffer.Read(2016);
        Require(buffer.ReadDiagnostics(2016) is { Exhausted: true, Exhaustions: 1, DisplayAgeMs: > 320 },
            "interpolation starvation is counted per episode and reports estimated playback age");
        buffer.Clear();
        Require(buffer.ReadDiagnostics(2100) is { Exhausted: false, Exhaustions: 1, Frames: 0, DisplayAgeMs: null },
            "a buffer reset clears the current episode while retaining its history");
    }

    private static void Require(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
