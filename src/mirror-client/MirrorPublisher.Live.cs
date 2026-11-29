using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed partial class MirrorPublisher
{
    private const int MaxLiveInFlight = 32;
    private Task liveReceipts = Task.CompletedTask;
    private Exception? liveError;
    private int liveInFlight;

    // Single WebSocket writer. Live messages are never retried after a disconnect.
    internal async Task<bool> SendLiveStateAsync(Guid role, JsonElement data, long profileRevision, Action<MirrorWriteResult> completed)
    {
        await writes.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfLiveWriteFailed();
            if (Volatile.Read(ref liveInFlight) >= MaxLiveInFlight) return false;
            var current = GetSocket();
            var message = new WriteMessage("actor_state", checked(++nextSequence), role.ToString("N"), data, profileRevision);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await TransportSocket.SendAsync(current, message, timeout.Token, largeTimelineTracks).ConfigureAwait(false); }
            catch { current.Abort(); throw; }

            Interlocked.Increment(ref liveInFlight);
            liveReceipts = ReadLiveReceiptAsync(liveReceipts, current, message.Sequence, completed);
            return true;
        }
        finally { writes.Release(); }
    }

    private async Task ReadLiveReceiptAsync(Task previous, ClientWebSocket current, long sequence, Action<MirrorWriteResult> completed)
    {
        try
        {
            await previous.ConfigureAwait(false);
            if (Volatile.Read(ref liveError) != null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var receipt = await RelayConnection.ReadReceiptAsync(current, sequence, timeout.Token).ConfigureAwait(false);
            // A stale profile or permission change can reject a snapshot. Reliable commands still
            // receive their separate receipts. A later snapshot is sampled from the current state.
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
