using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed record MirrorWriteResult(bool Accepted, long Sequence, long Revision, string? Reason, long? ProjectRevision = null)
{
    internal string? EditorToken { get; init; }
    public long? DeliverySequence { get; init; }
    public DateTimeOffset? LeaseExpiresAt { get; init; }
}

public sealed partial class MirrorPublisher : IDisposable
{
    private ClientWebSocket socket;
    private readonly Uri endpoint;
    private readonly string? resumeToken;
    private readonly MirrorRoomMember? member;
    private readonly Guid? publisherId;
    private readonly bool largeTimelineTracks;
    private readonly object socketGate = new();
    private bool disposed;
    private WriteMessage? uncertainWrite;
    private readonly SemaphoreSlim writes = new(1);
    private readonly SemaphoreSlim workspaceWrites = new(1);
    private readonly HashSet<string> workspaceChunks = new(StringComparer.Ordinal);
    private HashSet<string> committedChunks = new(StringComparer.Ordinal);
    private MirrorWorkspaceReceipt? committedWorkspace;
    private MirrorWorkspaceKind committedKind;
    private long nextSequence;

    private MirrorPublisher(ClientWebSocket socket, Uri endpoint, SessionOpened hello, MirrorRoomMember? member = null)
    {
        this.socket = socket;
        this.endpoint = endpoint;
        PairCode = hello.Code!;
        resumeToken = hello.ResumeToken;
        this.member = member;
        publisherId = hello.PublisherId;
        largeTimelineTracks = hello.LargeTimelineTracks;
        if (hello.RequirePairing && member is null)
            RoomAccess = new MirrorRoomHost(new Uri(endpoint, "/"), PairCode, resumeToken!);
        nextSequence = hello.LastSequence;
    }

    public string PairCode { get; }
    public MirrorRoomHost? RoomAccess { get; }

    public static Task<MirrorPublisher> ConnectAsync(Uri relay, CancellationToken cancellation = default) =>
        ConnectAsync(relay, allowResume: false, requirePairing: false, cancellation);

    public static Task<MirrorPublisher> ConnectResumableAsync(Uri relay, CancellationToken cancellation = default) =>
        ConnectAsync(relay, allowResume: true, requirePairing: false, cancellation);

    public static Task<MirrorPublisher> ConnectRoomAsync(Uri relay, CancellationToken cancellation = default) =>
        ConnectAsync(relay, allowResume: true, requirePairing: true, cancellation);

    public static async Task<MirrorPublisher> ConnectMemberAsync(MirrorRoomMember member, CancellationToken cancellation = default)
    {
        var endpoint = RelayConnection.Endpoint(member.Relay, publish: true);
        var (socket, hello) = await RelayConnection.OpenAsync(endpoint, MemberRequest(member), cancellation).ConfigureAwait(false);
        if (hello.RequirePairing && hello.PublisherId is { } id && id != Guid.Empty && hello.ResumeToken is null &&
            hello.Code == member.RoomCode && hello.LastSequence >= 0)
            return new MirrorPublisher(socket, endpoint, hello, member);
        socket.Dispose();
        throw new JsonException("Relay did not open the member publisher.");
    }

    private static OpenSession MemberRequest(MirrorRoomMember member, Guid? publisherId = null) =>
        new(TransportSocket.Version, member.RoomCode, MemberId: member.Id, MemberToken: member.Credential,
            PublisherId: publisherId);

    private static async Task<MirrorPublisher> ConnectAsync(Uri relay, bool allowResume, bool requirePairing,
        CancellationToken cancellation)
    {
        var endpoint = RelayConnection.Endpoint(relay, publish: true);
        var (socket, hello) = await RelayConnection.OpenAsync(endpoint,
            new OpenSession(TransportSocket.Version, AllowResume: allowResume, RequirePairing: requirePairing), cancellation);
        if (TransportSocket.IsPairCode(hello.Code) && hello.LastSequence == 0 && hello.RequirePairing == requirePairing &&
            hello.PublisherId is null &&
            (!allowResume || hello.ResumeToken is { Length: 64 } token && token.All(Uri.IsHexDigit)))
            return new MirrorPublisher(socket, endpoint, hello);
        socket.Dispose();
        throw new JsonException("Relay didn't return a pairing code.");
    }

    public Task<MirrorWriteResult> PublishProfileAsync(JsonElement data, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("profile", 0, Payload: data), cancellation);

    public Task<MirrorWriteResult> PublishStateAsync(JsonElement data, long profileRevision, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("state", 0, Payload: data, ProfileRevision: profileRevision), cancellation);

    public Task<MirrorWriteResult> PublishActorProfileAsync(MirrorActorProfile profile, CancellationToken cancellation = default) =>
        PublishActorProfileAsync(profile.RoleId, MirrorActorPackets.Profile(profile), cancellation);

    internal Task<MirrorWriteResult> PublishActorProfileAsync(Guid role, JsonElement data, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("actor_profile", 0, role.ToString("N"), data), cancellation);

    public Task<MirrorWriteResult> PublishActorStateAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        long profileRevision, CancellationToken cancellation = default) =>
        PublishActorStateAsync(profile.RoleId, MirrorActorPackets.Frame(frame, profile), profileRevision, cancellation);

    internal Task<MirrorWriteResult> PublishActorStateAsync(Guid role, JsonElement data, long profileRevision,
        CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("actor_state", 0, role.ToString("N"), data, profileRevision), cancellation);

    internal Task<MirrorWriteResult> PatchActorAsync(Guid role, long profile, long property, JsonElement data) =>
        WriteAsync(new WriteMessage("actor_patch", 0, role.ToString("N"), data, profile, ExpectedRevision: property), default);

    public Task<MirrorWriteResult> RemoveActorAsync(Guid role, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("actor_remove", 0, role.ToString("N")), cancellation);

    public Task<MirrorWriteResult> PublishEventAsync(string key, JsonElement data, int lifetimeMs, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("event", 0, key, data, LifetimeMs: lifetimeMs), cancellation);

    public Task<MirrorWriteResult> UpsertAsync(string key, JsonElement data, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("project_upsert", 0, UserProjectKey(key), data), cancellation);

    public Task<MirrorWriteResult> RemoveAsync(string key, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("project_remove", 0, UserProjectKey(key)), cancellation);

    public Task<MirrorWriteResult> UpsertAsync(string key, long expectedRevision, JsonElement data, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("project_upsert", 0, UserProjectKey(key), data, ExpectedRevision: expectedRevision), cancellation);

    public Task<MirrorWriteResult> RemoveAsync(string key, long expectedRevision, CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("project_remove", 0, UserProjectKey(key), ExpectedRevision: expectedRevision), cancellation);

    public Task<MirrorWriteResult> UpsertActorTrackAsync(string key, long expectedRevision, JsonElement data,
        CancellationToken cancellation = default) =>
        WriteActorTrackAsync("actor_track_upsert", key, expectedRevision, data, cancellation);

    public Task<MirrorWriteResult> RemoveActorTrackAsync(string key, long expectedRevision, CancellationToken cancellation = default) =>
        WriteActorTrackAsync("actor_track_remove", key, expectedRevision, default, cancellation);

    private Task<MirrorWriteResult> WriteActorTrackAsync(string kind, string key, long expectedRevision, JsonElement data,
        CancellationToken cancellation)
    {
        if (!TransportSocket.TryActorTrackKey(key, out _))
            throw new ArgumentException("Expected the shared root or animation track for a role.", nameof(key));
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        return WriteAsync(new WriteMessage(kind, 0, key, data, ExpectedRevision: expectedRevision), cancellation);
    }

    public async Task<MirrorEditorInvitation> InviteEditorAsync(CancellationToken cancellation = default)
    {
        var result = await WriteAsync(new WriteMessage("editor_invite", 0), cancellation);
        if (!result.Accepted || result.EditorToken is not { Length: 64 } token)
            throw new InvalidOperationException(result.Reason ?? "Relay did not issue an editor credential.");
        return new MirrorEditorInvitation(PairCode, token);
    }

    public Task<MirrorWriteResult> RevokeEditorAsync(MirrorEditorInvitation invitation, CancellationToken cancellation = default)
    {
        if (invitation.PairCode != PairCode) throw new ArgumentException("Invitation belongs to another room.", nameof(invitation));
        return WriteAsync(new WriteMessage("editor_revoke", 0, invitation.Credential), cancellation);
    }

    public Task<MirrorWriteResult> HeartbeatAsync(CancellationToken cancellation = default) =>
        WriteAsync(new WriteMessage("heartbeat", 0), cancellation);

    public async Task<MirrorWorkspaceReceipt> PublishWorkspaceAsync(ReadOnlyMemory<byte> data, MirrorWorkspaceKind kind,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var bundle = WorkspaceCodec.Encode(data.Span, kind);
        await workspaceWrites.WaitAsync(cancellation);
        try
        {
            var manifest = bundle.Manifest;
            var incoming = Enumerable.Range(0, manifest.ChunkCount)
                .Select(index => WorkspaceCodec.ChunkKey(manifest, index)).ToHashSet(StringComparer.Ordinal);
            // Prior committed chunks remain available until a new manifest is acknowledged.
            foreach (var obsolete in workspaceChunks.Where(key => !committedChunks.Contains(key) && !incoming.Contains(key)).ToArray())
            {
                var removed = await WriteAsync(new WriteMessage("project_remove", 0, obsolete), cancellation);
                if (!removed.Accepted) return new MirrorWorkspaceReceipt(removed, manifest.Hash, manifest.ChunkCount);
                workspaceChunks.Remove(obsolete);
            }
            if (committedWorkspace is { } previous && previous.Hash == manifest.Hash && committedKind == kind)
                return previous;

            for (int i = 0; i < manifest.ChunkCount; i++)
            {
                string key = WorkspaceCodec.ChunkKey(manifest, i);
                if (workspaceChunks.Contains(key)) continue;
                int offset = i * WorkspaceCodec.ChunkBytes;
                int count = Math.Min(WorkspaceCodec.ChunkBytes, manifest.CompressedLength - offset);
                var payload = JsonSerializer.SerializeToElement(new { data = Convert.ToBase64String(bundle.Compressed, offset, count) });
                var chunk = await WriteAsync(new WriteMessage("project_upsert", 0, key, payload), cancellation);
                if (!chunk.Accepted) return new MirrorWorkspaceReceipt(chunk, manifest.Hash, manifest.ChunkCount);
                workspaceChunks.Add(key);
            }

            var committed = await WriteAsync(new WriteMessage("project_upsert", 0, WorkspaceCodec.ManifestKey,
                JsonSerializer.SerializeToElement(manifest)), cancellation);
            var receipt = new MirrorWorkspaceReceipt(committed, manifest.Hash, manifest.ChunkCount);
            if (committed.Accepted)
            {
                committedChunks = incoming;
                committedWorkspace = receipt;
                committedKind = kind;
            }
            return receipt;
        }
        finally
        {
            workspaceWrites.Release();
        }
    }

    private static string UserProjectKey(string key) =>
        key.StartsWith(WorkspaceCodec.Prefix, StringComparison.Ordinal)
            ? throw new ArgumentException("Workspace transport keys are reserved.", nameof(key))
            : key;

    private async Task<MirrorWriteResult> WriteAsync(WriteMessage message, CancellationToken cancellation)
    {
        await writes.WaitAsync(cancellation);
        try
        {
            var current = GetSocket();
            await FinishLiveReceiptsAsync().ConfigureAwait(false);
            if (uncertainWrite is not null) throw new InvalidOperationException("Restore the publisher before sending again.");
            if (!largeTimelineTracks && TransportSocket.IsTimelineKey(message.Key) && TimelineTrackEnvelope.IsPacked(message.Payload))
                throw new NotSupportedException("The room relay doesn't support large timeline tracks.");
            var sent = message with { Sequence = checked(++nextSequence) };
            if (resumeToken is not null || member is not null)
                uncertainWrite = sent.Payload.ValueKind == JsonValueKind.Undefined
                    ? sent : sent with { Payload = sent.Payload.Clone() };
            return await ConfirmAsync(current, sent, cancellation);
        }
        finally
        {
            writes.Release();
        }
    }

    private async Task<MirrorWriteResult> ConfirmAsync(ClientWebSocket current, WriteMessage sent, CancellationToken cancellation)
    {
        try
        {
            var receipt = await RelayConnection.WriteAsync(current, sent, cancellation, largeTimelineTracks);
            uncertainWrite = null;
            return receipt;
        }
        catch
        {
            current.Abort();
            throw;
        }
    }

    public async Task<MirrorWriteResult?> ReconnectAsync(CancellationToken cancellation = default)
    {
        if (resumeToken is null && member is null)
            throw new InvalidOperationException("This publisher does not have a resume credential.");
        await workspaceWrites.WaitAsync(cancellation);
        try
        {
            await writes.WaitAsync(cancellation);
            try
            {
                var old = GetSocket();
                old.Abort();
                await liveReceipts.ConfigureAwait(false);
                old.Dispose();
                liveError = null;
                liveReceipts = Task.CompletedTask;
                var (replacement, hello) = await ReopenAsync(cancellation);
                lock (socketGate)
                {
                    if (disposed || hello.Code != PairCode || hello.ResumeToken != resumeToken ||
                        hello.RequirePairing != (RoomAccess is not null || member is not null) || hello.PublisherId != publisherId ||
                        hello.LargeTimelineTracks != largeTimelineTracks ||
                        hello.LastSequence < 0 || (uncertainWrite is { } uncertain && hello.LastSequence > uncertain.Sequence))
                    {
                        replacement.Dispose();
                        throw new InvalidOperationException("Relay returned an inconsistent publisher session.");
                    }
                    socket = replacement;
                }
                nextSequence = Math.Max(nextSequence, hello.LastSequence);
                return uncertainWrite is { } pending ? await ConfirmAsync(replacement, pending, cancellation) : null;
            }
            finally { writes.Release(); }
        }
        finally { workspaceWrites.Release(); }
    }

    private async Task<(ClientWebSocket, SessionOpened)> ReopenAsync(CancellationToken cancellation)
    {
        var request = member is null ? new OpenSession(TransportSocket.Version, PairCode, ResumeToken: resumeToken)
            : MemberRequest(member, publisherId);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        window.CancelAfter(TimeSpan.FromSeconds(25));
        for (int attempt = 1; ; attempt++)
        {
            try { return await RelayConnection.OpenAsync(endpoint, request, window.Token); }
            catch (Exception error) when (!window.IsCancellationRequested &&
                error is InvalidOperationException or IOException or WebSocketException or OperationCanceledException)
            {
                await Task.Delay(Math.Min(1000, 100 * attempt), window.Token);
            }
        }
    }

    public async Task EndAsync(CancellationToken cancellation = default)
    {
        await writes.WaitAsync(cancellation);
        try
        {
            var current = GetSocket();
            await FinishLiveReceiptsAsync().ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await current.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Publisher ended", timeout.Token);
            await TransportSocket.ReceiveAsync<WriteReceipt>(current, timeout.Token);
        }
        finally
        {
            Dispose();
            writes.Release();
        }
    }

    private ClientWebSocket GetSocket()
    {
        lock (socketGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return socket;
        }
    }

    public void Dispose()
    {
        lock (socketGate)
        {
            if (disposed) return;
            disposed = true;
            socket.Dispose();
        }
    }
}
