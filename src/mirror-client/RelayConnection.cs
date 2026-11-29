using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class RelayConnection
{
    internal static Uri Endpoint(Uri relay, bool publish) => Endpoint(relay, publish ? "publish" : "subscribe");

    internal static Uri Endpoint(Uri relay, string route)
    {
        if (!relay.IsAbsoluteUri ||
            !(relay.Scheme == "wss" || relay.Scheme == "ws" && relay.IsLoopback) ||
            relay.AbsolutePath != "/" || relay.UserInfo.Length != 0 || relay.Query.Length != 0 || relay.Fragment.Length != 0)
            throw new ArgumentException("Use a WSS relay origin or a loopback WS origin.", nameof(relay));
        return new Uri(relay, "/mirror/v3/" + route);
    }

    internal static async Task<MirrorWriteResult> WriteAsync(ClientWebSocket socket, WriteMessage sent,
        CancellationToken cancellation, bool largeTracks = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bool packedTrack = largeTracks && TransportSocket.IsTimelineKey(sent.Key) && TimelineTrackEnvelope.IsPacked(sent.Payload);
        timeout.CancelAfter(TimeSpan.FromSeconds(packedTrack ? 25 : 8));
        await TransportSocket.SendAsync(socket, sent, timeout.Token, largeTracks);
        return await ReadReceiptAsync(socket, sent.Sequence, timeout.Token);
    }

    internal static async Task<MirrorWriteResult> ReadReceiptAsync(ClientWebSocket socket, long sequence, CancellationToken cancellation)
    {
        var receipt = await TransportSocket.ReceiveAsync<WriteReceipt>(socket, cancellation);
        if (receipt is null || receipt.Sequence != sequence || receipt.Revision < 0 || receipt.DeliverySequence is <= 0 ||
            receipt.ProjectRevision is < 0 || receipt.LeaseExpiresAtUnixMs is < 0 or > 253402300799999L ||
            receipt.Type is not ("ack" or "rejected"))
            throw new JsonException("Relay didn't acknowledge the submitted sequence.");
        return new MirrorWriteResult(receipt.Type == "ack", receipt.Sequence, receipt.Revision, receipt.Reason,
            receipt.ProjectRevision)
        {
            EditorToken = receipt.EditorToken,
            DeliverySequence = receipt.DeliverySequence,
            LeaseExpiresAt = receipt.LeaseExpiresAtUnixMs is { } expires ? DateTimeOffset.FromUnixTimeMilliseconds(expires) : null,
        };
    }

    internal static async Task<(ClientWebSocket Socket, SessionOpened Hello)> OpenAsync(Uri endpoint,
        OpenSession request, CancellationToken cancellation)
    {
        var socket = new ClientWebSocket();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(endpoint, timeout.Token);
            await TransportSocket.SendAsync(socket, request, timeout.Token);
            var hello = await TransportSocket.ReceiveAsync<SessionOpened>(socket, timeout.Token);
            if (hello is null || hello.Type != "opened" || hello.Version != TransportSocket.Version)
                throw new InvalidOperationException("Relay rejected the pairing or protocol.");
            return (socket, hello);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
