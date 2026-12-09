#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private const int TraceCapacity = 3600;
    private readonly Queue<NetworkDiagnosticsFrame> networkTrace = new();
    private AaaMirrorRoomSession? diagnosticRoom;
    private NetworkDiagnosticsFrame? diagnosticsView;
    private long watchDiagnosticsUntil, lastPublishDiagnostics;
    private long nextCueLossLog, reportedCueLoss;
    private long? lastRateAt;
    private LinkTotals previousRates;
    private LinkRates? linkRates;
    private bool recordingDiagnostics;
    private NetworkTraceInfo diagnosticsTrace = new(false, 0);
    private string? diagnosticsExportStatus;
    private int exportingTrace;

    internal sealed record NetworkTraceInfo(bool Recording, int Frames);
    internal readonly record struct LinkRates(double SentPerSecond, double ReceivedPerSecond, double SentBytesPerSecond, double ReceivedBytesPerSecond);
    private readonly record struct LinkTotals(long Sent, long Received, long SentBytes, long ReceivedBytes);
    internal sealed record ActorDiagnostics(Guid Role, Guid? Controller, long? ControlEpoch, MirrorActorPlaybackStatus? Status,
        MirrorMotionBuffer.Diagnostics? Motion, int PendingCues, AaaMirrorActorReceiver.TargetMetrics? Game,
        AaaMirrorActorFeed.AcceptedSample? Published, MirrorActorPlayback.ReceivedFrame? Received, MirrorActorPlayback.AppliedFrame? Applied);
    internal sealed record NetworkDiagnosticsFrame(DateTimeOffset Utc, long LocalTickMs, double LocalMotionMs, LinkRates? Rates,
        WireTrafficSnapshot Publisher, WireTrafficSnapshot Subscriber, int ReceiveQueueBeforeDrain,
        int ReceiveQueueNow, int ReceiveQueuePeak, long BlockedEnqueues, int PendingSends, int InFlight,
        long Coalesced, long CueLoss, double ApplyMilliseconds, ActorDiagnostics[] Actors);

    internal NetworkDiagnosticsFrame? NetworkDiagnostics => Volatile.Read(ref diagnosticsView);
    internal NetworkTraceInfo TraceInfo => Volatile.Read(ref diagnosticsTrace);
    internal bool ExportingTrace => Volatile.Read(ref exportingTrace) != 0;
    internal string? ExportStatus => Volatile.Read(ref diagnosticsExportStatus);
    internal void WatchNetworkDiagnostics() => Volatile.Write(ref watchDiagnosticsUntil, Environment.TickCount64 + 500);

    internal void SetDiagnosticsRecording(bool enabled) => commands.Enqueue(() =>
    {
        if (enabled && room == null) return;
        if (recordingDiagnostics == enabled) return;
        if (enabled) networkTrace.Clear();
        recordingDiagnostics = enabled;
        Volatile.Write(ref diagnosticsTrace, new(enabled, networkTrace.Count));
    });

    internal void ExportNetworkTrace(string path) => commands.Enqueue(() =>
    {
        if (networkTrace.Count == 0 || Interlocked.Exchange(ref exportingTrace, 1) != 0) return;
        var copy = networkTrace.ToArray();
        Volatile.Write(ref diagnosticsExportStatus, "正在导出联机诊断…");
        _ = Task.Run(() =>
        {
            try
            {
                using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
                writer.WriteLine(JsonSerializer.Serialize(new { Format = "AAA Network Trace", Version = 2 }));
                foreach (var frame in copy) writer.WriteLine(JsonSerializer.Serialize(frame));
                Volatile.Write(ref diagnosticsExportStatus, $"已导出 {copy.Length} 帧");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.Warning(error, "AAA network diagnostics export failed.");
                Volatile.Write(ref diagnosticsExportStatus, "联机诊断导出失败");
            }
            finally { Volatile.Write(ref exportingTrace, 0); }
        });
    });

    private void CaptureNetworkDiagnostics(AaaMirrorRoomSession active, IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> playback, long now)
    {
        if (!ReferenceEquals(diagnosticRoom, active))
        {
            diagnosticRoom = active;
            lastPublishDiagnostics = 0;
            lastRateAt = null;
            linkRates = null;
            Volatile.Write(ref diagnosticsView, null);
        }

        bool watching = now <= Volatile.Read(ref watchDiagnosticsUntil);
        bool displayDue = now - lastPublishDiagnostics >= 250;
        if (!recordingDiagnostics && (!watching || !displayDue)) return;
        var receiver = active.Receiver.DiagnosticsSubscriber;
        var writer = active.ReadPublisherTraffic();
        var reader = receiver.ReadTraffic();
        var totals = new LinkTotals(writer.Sent + reader.Sent, writer.Received + reader.Received,
            writer.SentBytes + reader.SentBytes, writer.ReceivedBytes + reader.ReceivedBytes);
        UpdateLinkRates(now, totals);
        var queue = active.ReadPublisherQueues();
        var roles = roster.Roles.ToDictionary(role => role.Id);
        var outputs = receiver.ReadPlaybackMetrics().ToDictionary(row => row.Role);
        var actorStats = roles.Keys.Union(outputs.Keys).Union(writing).Select(id =>
        {
            var role = roles.GetValueOrDefault(id);
            MirrorActorPlaybackStatus? status = playback.TryGetValue(id, out var state) ? state : null;
            bool receiving = outputs.TryGetValue(id, out var row);
            return new ActorDiagnostics(id, role?.Controller, role?.ControlEpoch, status,
                receiving ? row.Motion : null, row.PendingCues,
                receiving ? active.Receiver.ReadTargetMetrics(id, measureRoot: status == MirrorActorPlaybackStatus.Current) : null,
                active.ReadAcceptedSample(id), row.Received, row.Applied);
        }).ToArray();
        var frame = new NetworkDiagnosticsFrame(DateTimeOffset.UtcNow, now, MirrorMotionBuffer.MonotonicMilliseconds(), linkRates, writer, reader,
            receiver.QueueBeforeDrain, receiver.QueueDepth, receiver.QueuePeak, receiver.BlockedEnqueues,
            queue.Pending, active.PublisherInFlight, queue.Coalesced, queue.CueLoss, receiver.ApplyMilliseconds, actorStats);
        if (recordingDiagnostics)
        {
            if (networkTrace.Count == TraceCapacity) networkTrace.Dequeue();
            networkTrace.Enqueue(frame);
        }
        if (displayDue)
        {
            lastPublishDiagnostics = now;
            Volatile.Write(ref diagnosticsView, frame);
            Volatile.Write(ref diagnosticsTrace, new(recordingDiagnostics, networkTrace.Count));
        }
    }

    private void UpdateLinkRates(long now, LinkTotals totals)
    {
        if (lastRateAt is { } last)
        {
            long elapsed = now - last;
            if (elapsed < 250) return;
            double scale = 1000d / elapsed;
            linkRates = elapsed > 2000 ? null : new(
                (totals.Sent - previousRates.Sent) * scale, (totals.Received - previousRates.Received) * scale,
                (totals.SentBytes - previousRates.SentBytes) * scale, (totals.ReceivedBytes - previousRates.ReceivedBytes) * scale);
        }

        lastRateAt = now;
        previousRates = totals;
    }

    private void StopNetworkDiagnostics()
    {
        recordingDiagnostics = false;
        diagnosticRoom = null;
        Volatile.Write(ref diagnosticsView, null);
        Volatile.Write(ref diagnosticsTrace, new(false, networkTrace.Count));
    }
}
