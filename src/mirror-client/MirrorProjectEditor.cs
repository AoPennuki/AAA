using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed class MirrorEditorInvitation
{
    internal MirrorEditorInvitation(string pairCode, string credential)
    {
        PairCode = pairCode;
        Credential = credential;
    }

    public string PairCode { get; }
    public string Credential { get; }
}

public sealed class MirrorProjectEditor : IDisposable
{
    private readonly Uri endpoint;
    private readonly OpenSession request;
    private readonly object socketGate = new();
    private readonly SemaphoreSlim writes = new(1);
    private ClientWebSocket? socket;
    private bool largeTimelineTracks;
    private bool cameraTrackDeltas;
    private long sequence;
    private bool disposed;

    private MirrorProjectEditor(Uri endpoint, OpenSession request, ClientWebSocket socket, SessionOpened hello)
    {
        this.endpoint = endpoint;
        this.request = request;
        this.socket = socket;
        sequence = hello.LastSequence;
        largeTimelineTracks = hello.LargeTimelineTracks;
        cameraTrackDeltas = hello.CameraTrackDeltas;
    }

    public static Task<MirrorProjectEditor> ConnectAsync(Uri relay, MirrorEditorInvitation invitation,
        CancellationToken cancellation = default) =>
        ConnectAsync(relay, invitation.PairCode, invitation.Credential, cancellation);

    public static Task<MirrorProjectEditor> ConnectAsync(Uri relay, string pairCode, string credential,
        CancellationToken cancellation = default)
    {
        if (!TransportSocket.IsPairCode(pairCode) || credential is not { Length: 64 } || !credential.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected a pairing code and a separate editor credential.");
        return ConnectAsync(relay, new OpenSession(TransportSocket.Version, pairCode, EditorToken: credential), cancellation);
    }

    public static Task<MirrorProjectEditor> ConnectRoomAsync(MirrorRoomMember member, CancellationToken cancellation = default) =>
        ConnectAsync(member.Relay, new OpenSession(TransportSocket.Version, member.RoomCode,
            MemberId: member.Id, MemberToken: member.Credential, CameraTrackDeltas: true), cancellation);

    private static async Task<MirrorProjectEditor> ConnectAsync(Uri relay, OpenSession request, CancellationToken cancellation)
    {
        var endpoint = RelayConnection.Endpoint(relay, "edit");
        var (socket, hello) = await RelayConnection.OpenAsync(endpoint, request, cancellation);
        if (hello.LastSequence >= 0) return new MirrorProjectEditor(endpoint, request, socket, hello);
        socket.Dispose();
        throw new JsonException("Relay supplied an invalid last edit sequence.");
    }

    public Task<MirrorWriteResult> UpsertAsync(string key, long expectedRevision, JsonElement value,
        CancellationToken cancellation = default) =>
        WriteAsync("project_upsert", key, expectedRevision, value, cancellation);

    internal Task<MirrorWriteResult> UpdateCameraTrackAsync(long expectedRevision, JsonElement full, JsonElement delta,
        CancellationToken cancellation) =>
        WriteAsync("project_upsert", CameraKeyframeDelta.Key, expectedRevision, full, cancellation, delta);

    public Task<MirrorWriteResult> RemoveAsync(string key, long expectedRevision,
        CancellationToken cancellation = default) =>
        WriteAsync("project_remove", key, expectedRevision, default, cancellation);

    public Task<MirrorWriteResult> AcquireObjectLeaseAsync(string key, CancellationToken cancellation = default) =>
        WriteAsync("object_lock", key, null, default, cancellation);

    public Task<MirrorWriteResult> RenewObjectLeaseAsync(string key, CancellationToken cancellation = default) =>
        WriteAsync("object_renew", key, null, default, cancellation);

    public Task<MirrorWriteResult> ReleaseObjectLeaseAsync(string key, CancellationToken cancellation = default) =>
        WriteAsync("object_unlock", key, null, default, cancellation);

    private async Task<MirrorWriteResult> WriteAsync(string type, string key, long? expectedRevision,
        JsonElement payload, CancellationToken cancellation, JsonElement cameraPatch = default)
    {
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        if (key.StartsWith(WorkspaceCodec.Prefix, StringComparison.Ordinal))
            throw new ArgumentException("An editor can only modify individual project entries.", nameof(key));

        await writes.WaitAsync(cancellation);
        try
        {
            var current = GetSocket();
            if (current == null) (current, _) = await ReopenAsync(cancellation);
            if (cameraTrackDeltas && cameraPatch.ValueKind == JsonValueKind.Object)
            {
                type = CameraKeyframeDelta.WriteType;
                payload = cameraPatch;
            }
            var sent = new WriteMessage(type, checked(++sequence), key, payload, ExpectedRevision: expectedRevision);
            try { return await ConfirmAsync(current, sent, cancellation); }
            catch (Exception error) when (expectedRevision.HasValue && !cancellation.IsCancellationRequested &&
                error is IOException or WebSocketException or OperationCanceledException)
            {
                if (await RecoverReceiptAsync(sent, cancellation) is { } receipt) return receipt;
                throw;
            }
        }
        finally { writes.Release(); }
    }

    private async Task<MirrorWriteResult?> RecoverReceiptAsync(WriteMessage sent, CancellationToken cancellation)
    {
        try
        {
            var (replacement, lastSequence) = await ReopenAsync(cancellation);
            // A disconnect releases leases. Ask for the receipt of an already committed edit.
            return lastSequence == sent.Sequence ? await ConfirmAsync(replacement, sent, cancellation) : null;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is IOException or WebSocketException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<MirrorWriteResult> ConfirmAsync(ClientWebSocket current, WriteMessage sent, CancellationToken cancellation)
    {
        if (!largeTimelineTracks && TransportSocket.IsTimelineKey(sent.Key) && TimelineTrackEnvelope.IsPacked(sent.Payload))
            throw new NotSupportedException("The room relay doesn't support large timeline tracks.");
        try { return await RelayConnection.WriteAsync(current, sent, cancellation, largeTimelineTracks); }
        catch
        {
            lock (socketGate)
                if (ReferenceEquals(socket, current)) socket = null;
            current.Abort();
            current.Dispose();
            throw;
        }
    }

    private ClientWebSocket? GetSocket()
    {
        lock (socketGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return socket;
        }
    }

    private async Task<(ClientWebSocket Socket, long LastSequence)> ReopenAsync(CancellationToken cancellation)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var (replacement, hello) = await RelayConnection.OpenAsync(endpoint, request, cancellation);
                lock (socketGate)
                {
                    if (disposed || hello.LastSequence < 0)
                    {
                        replacement.Dispose();
                        ObjectDisposedException.ThrowIf(disposed, this);
                        throw new JsonException("Relay supplied an invalid last edit sequence.");
                    }
                    socket = replacement;
                    largeTimelineTracks = hello.LargeTimelineTracks;
                    cameraTrackDeltas = hello.CameraTrackDeltas;
                }
                sequence = Math.Max(sequence, hello.LastSequence);
                return (replacement, hello.LastSequence);
            }
            catch (InvalidOperationException error) when (error is not ObjectDisposedException &&
                attempt < 4 && !cancellation.IsCancellationRequested)
            {
                // An interrupted connection can still be detaching at the relay.
                await Task.Delay(75, cancellation);
            }
        }
    }

    public void Dispose()
    {
        lock (socketGate)
        {
            if (disposed) return;
            disposed = true;
            socket?.Dispose();
            socket = null;
        }
    }
}
