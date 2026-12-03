using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal enum MirrorRelayFailureKind { HandshakeTimeout, ReplyTimeout, Tls, Proxy, Unreachable, HandshakeRejected }

internal sealed class MirrorRelayFailure(MirrorRelayFailureKind kind, Exception cause)
    : IOException($"AAA relay transport failure: {kind}.", cause)
{
    internal MirrorRelayFailureKind Kind { get; } = kind;
}

internal static class RelayConnection
{
    internal static Uri Endpoint(Uri relay, bool publish) => Endpoint(relay, publish ? "publish" : "subscribe");

    internal static Uri Endpoint(Uri relay, string route)
    {
        if (!IsValidOrigin(relay))
            throw new ArgumentException("Use a WSS relay origin or a loopback WS origin.", nameof(relay));
        return new Uri(relay, "/mirror/v3/" + route);
    }

    internal static bool IsValidOrigin(Uri relay) => relay.IsAbsoluteUri &&
        (relay.Scheme == "wss" || relay.Scheme == "ws" && relay.IsLoopback) &&
        relay.AbsolutePath == "/" && relay.UserInfo.Length == 0 && relay.Query.Length == 0 && relay.Fragment.Length == 0;

    internal static async Task<MirrorWriteResult> WriteAsync(ClientWebSocket socket, WriteMessage sent,
        CancellationToken cancellation, bool largeTracks = false, WireTraffic? traffic = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bool packedTrack = largeTracks && TransportSocket.IsTimelineKey(sent.Key) && TimelineTrackEnvelope.IsPacked(sent.Payload);
        timeout.CancelAfter(TimeSpan.FromSeconds(packedTrack ? 25 : 8));
        long sentAt = traffic == null ? 0 : Stopwatch.GetTimestamp();
        await TransportSocket.SendAsync(socket, sent, timeout.Token, largeTracks, traffic: traffic);
        var receipt = await ReadReceiptAsync(socket, sent.Sequence, timeout.Token, traffic);
        traffic?.RecordAck(sentAt);
        return receipt;
    }

    internal static async Task<MirrorWriteResult> ReadReceiptAsync(ClientWebSocket socket, long sequence, CancellationToken cancellation, WireTraffic? traffic = null)
    {
        var receipt = await TransportSocket.ReceiveAsync<WriteReceipt>(socket, cancellation, traffic: traffic);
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

    internal static async Task ConnectWebSocketAsync(ClientWebSocket socket, Uri endpoint, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(endpoint.IsLoopback ? 8 : 15));
        try { await socket.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new MirrorRelayFailure(MirrorRelayFailureKind.HandshakeTimeout, error);
        }
        catch (WebSocketException error) when (!cancellation.IsCancellationRequested)
        {
            throw new MirrorRelayFailure(ClassifyHandshake(error), error);
        }
    }

    internal static MirrorRelayFailureKind ClassifyHandshake(WebSocketException error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException) return MirrorRelayFailureKind.Tls;
            if (cause is HttpRequestException http)
            {
                if (http.HttpRequestError == HttpRequestError.SecureConnectionError) return MirrorRelayFailureKind.Tls;
                if (http.HttpRequestError == HttpRequestError.ProxyTunnelError ||
                    http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired) return MirrorRelayFailureKind.Proxy;
                if (http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
                    return MirrorRelayFailureKind.Unreachable;
            }
            if (cause is SocketException) return MirrorRelayFailureKind.Unreachable;
        }
        return MirrorRelayFailureKind.HandshakeRejected;
    }

    internal static async Task<T> ExchangeAsync<T>(Func<CancellationToken, Task<T>> exchange,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try { return await exchange(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new MirrorRelayFailure(MirrorRelayFailureKind.ReplyTimeout, error);
        }
    }

    internal static async Task<(ClientWebSocket Socket, SessionOpened Hello)> OpenAsync(Uri endpoint,
        OpenSession request, CancellationToken cancellation)
    {
        var socket = new ClientWebSocket();
        try
        {
            await ConnectWebSocketAsync(socket, endpoint, cancellation).ConfigureAwait(false);
            var hello = await ExchangeAsync(async token =>
            {
                await TransportSocket.SendAsync(socket, request, token).ConfigureAwait(false);
                return await TransportSocket.ReceiveAsync<SessionOpened>(socket, token).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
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
