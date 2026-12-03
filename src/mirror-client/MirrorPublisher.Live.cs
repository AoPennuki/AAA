using System.Net.WebSockets;
using System.Diagnostics;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed partial class MirrorPublisher
{
    private const int MaxLiveInFlight = 32;
    private Task liveReceipts = Task.CompletedTask;
    private Exception? liveError;
    private int liveInFlight;
    internal int LiveInFlight => Volatile.Read(ref liveInFlight);
    private bool actorStateDeltas;
    private bool actorBoneDeltas;
    private long liveAnchorGeneration;
    private sealed record LiveAnchor(WriteMessage Frame, long SentAt, long Generation);
    private readonly Dictionary<string, LiveAnchor> liveAnchors = new(StringComparer.Ordinal);

    // Single WebSocket writer. Live messages are never retried after a disconnect.
    internal async Task<bool> SendLiveStateAsync(Guid role, JsonElement data, long profileRevision, Action<MirrorWriteResult> completed, long capturedEpoch)
    {
        await writes.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfLiveWriteFailed();
            if (Volatile.Read(ref liveInFlight) >= MaxLiveInFlight) return false;
            var current = GetSocket();
            var message = new WriteMessage("actor_state", checked(++nextSequence), role.ToString("N"), data, profileRevision,
                ActorControlEpoch: WireControlEpoch(capturedEpoch));
            long generation = Volatile.Read(ref liveAnchorGeneration);
            long now = Environment.TickCount64;
            if (actorStateDeltas && liveAnchors.TryGetValue(message.Key!, out var anchor) &&
                anchor.Frame.ProfileRevision == message.ProfileRevision && anchor.Frame.ActorControlEpoch == message.ActorControlEpoch &&
                anchor.Generation == generation && now - anchor.SentAt < ActorStateDelta.FullFrameIntervalMs &&
                ActorStateDelta.TryCreate(anchor.Frame.Payload, data, out var patch, actorBoneDeltas))
                message = message with { Payload = patch, ActorStateBaseSequence = anchor.Frame.Sequence };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            long sentAt = Stopwatch.GetTimestamp();
            try { await TransportSocket.SendAsync(current, message, timeout.Token, largeTimelineTracks, traffic: Traffic).ConfigureAwait(false); }
            catch { current.Abort(); throw; }

            if (actorStateDeltas && message.ActorStateBaseSequence == null)
                liveAnchors[message.Key!] = new(message, now, generation);
            Interlocked.Increment(ref liveInFlight);
            liveReceipts = ReadLiveReceiptAsync(liveReceipts, current, message.Sequence, sentAt, completed);
            return true;
        }
        finally { writes.Release(); }
    }

    private async Task ReadLiveReceiptAsync(Task previous, ClientWebSocket current, long sequence, long sentAt, Action<MirrorWriteResult> completed)
    {
        try
        {
            await previous.ConfigureAwait(false);
            if (Volatile.Read(ref liveError) != null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var receipt = await RelayConnection.ReadReceiptAsync(current, sequence, timeout.Token, Traffic).ConfigureAwait(false);
            Traffic.RecordAck(sentAt);
            // A stale profile or permission change can reject a snapshot. Reliable commands still
            // receive their separate receipts. A later snapshot is sampled from the current state.
            if (!receipt.Accepted) Interlocked.Increment(ref liveAnchorGeneration);
            completed(receipt);
        }
        catch (Exception error)
        {
            Volatile.Write(ref liveError, error);
            current.Abort();
        }
        finally { Interlocked.Decrement(ref liveInFlight); }
    }

    private async Task FinishLiveReceiptsAsync()
    {
        await liveReceipts.ConfigureAwait(false);
        ThrowIfLiveWriteFailed();
    }

    private void ThrowIfLiveWriteFailed()
    {
        if (Volatile.Read(ref liveError) is { } error)
            throw new IOException("The live publisher connection ended.", error);
    }
}
