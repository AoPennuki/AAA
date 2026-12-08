using System.Net.WebSockets;

namespace TimelineRecorder.Mirror.V3;

public sealed class MirrorSubscriber : IAsyncDisposable
{
    private readonly ClientWebSocket socket;
    private readonly MirrorReplica replica;
    private readonly MirrorRoomMember? member;
    private readonly bool largeTimelineTracks;
    private readonly ReplicaReader reader;
    internal bool AppliedCueAcks { get; }
    private readonly SemaphoreSlim reads = new(1);
    private MirrorUpdate? pendingScopeUpdate;
    private int disposed;

    private MirrorSubscriber(ClientWebSocket socket, MirrorReplica replica, MirrorRoomMember? member, MirrorUpdate? scopeUpdate,
        bool largeTimelineTracks, bool appliedCueAcks, bool actorStateDeltas, bool actorBoneDeltas, bool rootTrackDeltas,
        bool animationTrackDeltas, bool cameraTrackDeltas, bool sceneAssemblies)
    {
        this.socket = socket;
        this.replica = replica;
        this.member = member;
        pendingScopeUpdate = scopeUpdate;
        this.largeTimelineTracks = largeTimelineTracks;
        AppliedCueAcks = appliedCueAcks;
        reader = new ReplicaReader(replica, appliedCueAcks, actorStateDeltas, actorBoneDeltas, rootTrackDeltas, animationTrackDeltas,
            cameraTrackDeltas, sceneAssemblies);
    }

    public static Task<MirrorSubscriber> ConnectAsync(Uri relay, string pairCode, MirrorReplica replica,
        CancellationToken cancellation = default) => ConnectAsync(relay, pairCode, replica, null, null, cancellation);

    public static Task<MirrorSubscriber> ConnectRolesAsync(Uri relay, string pairCode, MirrorReplica replica,
        IEnumerable<Guid> roles, CancellationToken cancellation = default)
        => ConnectAsync(relay, pairCode, replica, SelectRoles(roles), null, cancellation);

    public static Task<MirrorSubscriber> ConnectRoomAsync(MirrorRoomMember member, MirrorReplica replica,
        IEnumerable<Guid> roles, CancellationToken cancellation = default) =>
        ConnectAsync(member.Relay, member.RoomCode, replica, SelectRoles(roles), member, cancellation);

    internal static Task<MirrorSubscriber> ConnectRoomWithCueAcksAsync(MirrorRoomMember member,
        MirrorReplica replica, IEnumerable<Guid> roles, CancellationToken cancellation) =>
        ConnectAsync(member.Relay, member.RoomCode, replica, SelectRoles(roles), member, cancellation, requestCueAcks: true);

    internal async Task AcknowledgeCueAsync(long revision, bool applied, CancellationToken cancellation)
    {
        using var send = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        send.CancelAfter(TimeSpan.FromSeconds(5));
        await TransportSocket.SendAsync(socket, new CueApplicationReceipt("cue_done", revision, applied), send.Token, traffic: replica.Traffic)
            .ConfigureAwait(false);
    }

    internal static string[] SelectRoles(IEnumerable<Guid> roles)
    {
        string[] selected = roles.Select(role => role.ToString("N")).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Take(TransportSocket.MaxActorRecords + 1).ToArray();
        if (selected.Length > TransportSocket.MaxActorRecords || selected.Contains(Guid.Empty.ToString("N")))
            throw new ArgumentException($"Choose up to {TransportSocket.MaxActorRecords} nonempty role IDs.", nameof(roles));
        return selected;
    }

    private static async Task<MirrorSubscriber> ConnectAsync(Uri relay, string pairCode, MirrorReplica replica,
        string[]? roles, MirrorRoomMember? member, CancellationToken cancellation, bool requestCueAcks = false)
    {
        var endpoint = RelayConnection.Endpoint(relay, publish: false);
        if (!TransportSocket.IsPairCode(pairCode))
            throw new ArgumentException("Expected a 16-digit pairing code.", nameof(pairCode));
        var grants = replica.Attach(endpoint, pairCode, roles, member?.Id);
        try
        {
            if (grants is not null) roles = grants.Keys.ToArray();
            var (socket, hello) = await RelayConnection.OpenAsync(endpoint,
                new OpenSession(TransportSocket.Version, pairCode, replica.Current.Revision, ActorRoles: roles,
                    MemberId: member?.Id, MemberToken: member?.Credential, ActorGrants: grants,
                    ActorTracks: member is not null, LargeTimelineTracks: member is not null,
                    CueReaderId: requestCueAcks ? replica.CueReaderId : null, ActorStateDeltas: true, ActorBoneDeltas: true,
                    RootTrackDeltas: member is not null, AnimationTrackDeltas: member is not null,
                    CameraTrackDeltas: member is not null, SceneObjectTracks: member is not null, SceneAssemblies: member is not null,
                    ExtendedDutyActors: member is not null), cancellation);
            try
            {
                var scopeUpdate = member is null ? null : replica.ConfirmRoomGrants(roles!, hello.ActorGrants, hello.SubscriberId,
                    hello.RoomId);
                return new MirrorSubscriber(socket, replica, member, scopeUpdate, hello.LargeTimelineTracks && member is not null,
                    requestCueAcks && hello.AppliedCueAcks, hello.ActorStateDeltas, hello.ActorStateDeltas && hello.ActorBoneDeltas,
                    member is not null && hello.RootTrackDeltas, member is not null && hello.AnimationTrackDeltas,
                    member is not null && hello.LargeTimelineTracks && hello.CameraTrackDeltas, member is not null && hello.SceneAssemblies);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        catch
        {
            replica.Detach();
            throw;
        }
    }

    public Task<bool> FollowRolesAsync(IEnumerable<Guid> roles, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (member is null) throw new InvalidOperationException("Following roles requires a room subscription.");
        return member.FollowRolesAsync(replica, roles, cancellation);
    }

    public async Task<MirrorUpdate?> ReadNextAsync(CancellationToken cancellation = default)
    {
        await reads.WaitAsync(cancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (pendingScopeUpdate is { } update)
            {
                pendingScopeUpdate = null;
                return update;
            }
            while (await TransportSocket.ReceiveAsync<Delivery>(socket, cancellation, largeTimelineTracks, replica.Traffic) is { } message)
                if (reader.Receive(message) is { } received) return received;
            if (socket.State == WebSocketState.CloseReceived)
            {
                using var close = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                close.CancelAfter(TimeSpan.FromSeconds(1));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token); }
                catch (WebSocketException) { }
                catch (OperationCanceledException) { }
            }
            return null;
        }
        catch
        {
            socket.Abort();
            throw;
        }
        finally
        {
            reads.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        socket.Dispose();
        await reads.WaitAsync();
        try { replica.Detach(); }
        finally { reads.Release(); }
    }
}
