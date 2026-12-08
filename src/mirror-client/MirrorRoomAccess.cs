using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public enum MirrorRoomAdmission { Pending, Approved, Unavailable }

public readonly record struct MirrorActorInvite(string RoomCode, string Token)
{
    private const string Prefix = "AAA2-";

    public string? ShortCode { get; init; }
    public string DisplayCode => ShortCode is { } code && NetworkRoomCode.TryNormalize(code, out var shortCode)
        ? NetworkRoomCode.Display(shortCode) : ToString();

    public override string ToString() => $"{Prefix}{RoomCode}-{Token}";

    public static bool TryParse(string input, out MirrorActorInvite invite)
    {
        invite = default;
        var text = input.Trim();
        if (text.Length != Prefix.Length + 16 + 1 + 64 ||
            !text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || text[Prefix.Length + 16] != '-') return false;
        string room = text.Substring(Prefix.Length, 16);
        string token = text[(Prefix.Length + 17)..];
        if (!room.All(Uri.IsHexDigit) || !token.All(Uri.IsHexDigit)) return false;
        invite = new(room.ToUpperInvariant(), token.ToUpperInvariant());
        return true;
    }
}

public sealed class MirrorRoomHost
{
    private readonly Uri endpoint;
    private readonly string credential;

    internal MirrorRoomHost(Uri relay, string code, string credential)
    {
        endpoint = RelayConnection.Endpoint(relay, "pair");
        Code = code;
        this.credential = credential;
        Member = new MirrorRoomMember(relay, code, "Host", Guid.Empty, credential);
    }

    public string Code { get; }
    public MirrorRoomMember Member { get; }

    public async Task<MirrorRoomRequests> GetRequestsAsync(CancellationToken cancellation = default) =>
        (await RunAsync("requests", cancellation)).Requests ?? throw new InvalidOperationException("Room is unavailable.");

    public async Task<bool> DecideJoinAsync(Guid member, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("join_decision", cancellation, member, allow: allow)).Accepted;

    public async Task<bool> SetProjectEditAccessAsync(Guid member, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("edit_access", cancellation, member, allow: allow)).Accepted;

    public async Task<bool> ReleaseObjectLeaseAsync(string key, CancellationToken cancellation = default) =>
        (await RunAsync("edit_unlock", cancellation, text: key)).Accepted;

    public async Task<string?> GetRoleCodeAsync(Guid role, CancellationToken cancellation = default) =>
        (await RunAsync("role_code", cancellation, role: role)).RoleCode;

    public async Task<bool> DecidePairAsync(Guid member, Guid role, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("pair_decision", cancellation, member, role, allow)).Accepted;

    // An additional approved member may receive an already paired host role.
    public async Task<bool> SetRoleAccessAsync(Guid member, Guid role, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("role_access", cancellation, member, role, allow)).Accepted;

    private Task<PairingReply> RunAsync(string command, CancellationToken cancellation,
        Guid member = default, Guid role = default, bool allow = false, string? text = null) => PairingClient.ExchangeAsync(endpoint,
        new(TransportSocket.Version, Code, command, credential, member, role, Text: text, Allow: allow), cancellation);
}

public sealed class MirrorRoomMember
{
    private readonly Uri endpoint;
    private readonly string name;
    private readonly ConcurrentDictionary<Guid, (long Epoch, Guid Controller, long ProfileRevision)> actorControls = new();
    private readonly object controlGate = new();
    private long controlViewReset;

    internal void ForgetActorControl(Guid role)
    {
        lock (controlGate)
        {
            actorControls.TryRemove(role, out _);
            ++controlViewReset;
        }
    }

    internal long ReadActorControlEpoch(Guid role) => actorControls.GetValueOrDefault(role).Epoch;

    internal bool CanPublishActor(Guid role) =>
        !actorControls.TryGetValue(role, out var current) || current.Controller == Id;

    private void ObserveActorControl(Guid role, long epoch, Guid controller, long profileRevision) =>
        actorControls.AddOrUpdate(role, (epoch, controller, profileRevision), (_, prior) =>
            prior.ProfileRevision > profileRevision ? prior : (epoch, controller, profileRevision));
    internal string Credential { get; }
    internal Uri Relay { get; }
    public string RoomCode { get; }
    public Guid Id { get; }

    public MirrorRoomMember(Uri relay, string roomCode, string name) :
        this(relay, roomCode, name, Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32))) { }

    internal MirrorRoomMember(Uri relay, string roomCode, string name, Guid id, string credential)
    {
        endpoint = RelayConnection.Endpoint(relay, "pair");
        if (!TransportSocket.IsPairCode(roomCode)) throw new ArgumentException("Expected a room code.", nameof(roomCode));
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl)) throw new ArgumentException("Invalid name.", nameof(name));
        Relay = relay;
        RoomCode = roomCode;
        this.name = name;
        Id = id;
        Credential = credential;
    }

    public Task<MirrorActorInvite> OpenNetworkRoomAsync(CancellationToken stop) => OpenNetworkRoomAsync(stop, keepPlacedObjects: false);

    public async Task<MirrorActorInvite> OpenNetworkRoomAsync(CancellationToken stop, bool keepPlacedObjects)
    {
        var reply = await PairingClient.ExchangeAsync(endpoint, new(TransportSocket.Version, RoomCode, "network_open",
            Credential, Id, KeepPlacedObjects: keepPlacedObjects, ExtendedDutyActors: true), stop);
        return reply.Accepted && reply.RoleCode is { } ticket
            ? new MirrorActorInvite(RoomCode, ticket) { ShortCode = reply.ShortCode } :
            throw new InvalidOperationException("服务器未启用正式房间");
    }

    public static async Task<MirrorRoomMember?> JoinShortCodeAsync(Uri relay, string shortCode, string name, CancellationToken stop)
    {
        if (!NetworkRoomCode.TryNormalize(shortCode, out var code)) return null;
        var id = Guid.NewGuid();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var reply = await PairingClient.ExchangeAsync(RelayConnection.Endpoint(relay, "pair"),
            new(TransportSocket.Version, code, "network_short_join", secret, id, Text: name, ExtendedDutyActors: true), stop).ConfigureAwait(false);
        return reply.Accepted && reply.Joined && TransportSocket.IsPairCode(reply.RoomCode)
            ? new(relay, reply.RoomCode!, name, id, secret) : null;
    }

    public async Task<bool> EnterNetworkRoomAsync(MirrorActorInvite invite, CancellationToken stop) =>
        (await PairingClient.ExchangeAsync(endpoint, new(TransportSocket.Version, RoomCode, "network_join",
            Credential, Id, Text: name, InviteToken: invite.Token, ExtendedDutyActors: true), stop)).Accepted;

    private readonly RoomDirectorClock directorClock = new();

    internal bool TryReadRelayTime(out double now) => directorClock.TryEstimate(Environment.TickCount64, out now);

    public async Task<NetworkRoster> ReadRosterAsync(CancellationToken stop)
    {
        long version = Volatile.Read(ref controlViewReset);
        long sent = Environment.TickCount64;
        var roster = (await RunAsync("network_roster", stop)).Roster ?? throw new InvalidOperationException("读取成员列表失败");
        if (roster.RelayTimeMs is { } relayAt) directorClock.Observe(sent, Environment.TickCount64, relayAt);
        lock (controlGate)
            if (version == controlViewReset)
                foreach (var role in roster.Roles) ObserveActorControl(role.Id, role.ControlEpoch, role.Controller, role.ProfileRevision);
        return roster;
    }

    public async Task<bool> AssignControllerAsync(Guid role, Guid member, CancellationToken stop)
    {
        var reply = await RunAsync("network_control", stop, role: role, target: member);
        if (reply.Accepted) ObserveActorControl(role, reply.ControlEpoch, member, reply.ProfileRevision);
        return reply.Accepted;
    }

    public async Task<bool> RequestJoinAsync(CancellationToken cancellation = default) =>
        (await RunAsync("join", cancellation, text: name)).Accepted;

    public async Task<MirrorRoomAdmission> GetAdmissionAsync(CancellationToken cancellation = default)
    {
        var reply = await RunAsync("status", cancellation).ConfigureAwait(false);
        return !reply.Accepted ? MirrorRoomAdmission.Unavailable :
            reply.Joined ? MirrorRoomAdmission.Approved : MirrorRoomAdmission.Pending;
    }

    public async Task<bool> CanEditProjectAsync(CancellationToken cancellation = default) =>
        (await RunAsync("edit_status", cancellation)).Accepted;

    public async Task<bool> RequestPairAsync(string roleCode, CancellationToken cancellation = default) =>
        (await RunAsync("pair_request", cancellation, text: roleCode)).Accepted;

    public async Task<Guid?> RequestRolePairAsync(string roleCode, CancellationToken cancellation = default)
    {
        var reply = await RunAsync("pair_request", cancellation, text: roleCode);
        return reply.Accepted && reply.RoleId is { } id && id != Guid.Empty ? id : null;
    }

    public async Task<IReadOnlyList<MirrorRoomRoleRequest>> GetRoleRequestsAsync(CancellationToken cancellation = default) =>
        (await RunAsync("requests", cancellation)).Requests?.Pair ??
        throw new InvalidOperationException("Room membership is unavailable.");

    public async Task<string?> GetRoleCodeAsync(Guid role, CancellationToken cancellation = default) =>
        (await RunAsync("role_code", cancellation, role: role)).RoleCode;

    public async Task<MirrorActorInvite?> IssueActorInviteAsync(Guid role, CancellationToken cancellation = default)
    {
        var reply = await RunAsync("invite_issue", cancellation, role: role).ConfigureAwait(false);
        return reply.Accepted && reply.RoleCode is { Length: 64 } token && token.All(Uri.IsHexDigit)
            ? new MirrorActorInvite(RoomCode, token) : null;
    }

    public async Task<Guid?> RedeemActorInviteAsync(MirrorActorInvite invite, CancellationToken cancellation = default)
    {
        if (!string.Equals(invite.RoomCode, RoomCode, StringComparison.OrdinalIgnoreCase)) return null;
        var reply = await PairingClient.ExchangeAsync(endpoint,
            new(TransportSocket.Version, RoomCode, "invite_redeem", Credential, Id, Text: name, InviteToken: invite.Token),
            cancellation).ConfigureAwait(false);
        return reply.Accepted && reply.Joined && reply.RoleId is { } role && role != Guid.Empty ? role : null;
    }

    public async Task<IReadOnlyList<MirrorRoomRoleRequest>> GetActorGrantsAsync(Guid role, CancellationToken cancellation = default) =>
        (await RunAsync("role_members", cancellation, role: role).ConfigureAwait(false)).RoleMembers ??
            throw new InvalidOperationException("Role sharing is unavailable.");

    public async Task<bool> DecidePairAsync(Guid member, Guid role, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("pair_decision", cancellation, role: role, allow: allow, target: member)).Accepted;

    public async Task<bool> SetRoleAccessAsync(Guid member, Guid role, bool allow, CancellationToken cancellation = default) =>
        (await RunAsync("role_access", cancellation, role: role, allow: allow, target: member)).Accepted;

    // Null while awaiting room approval or when access to the room has ended.
    public async Task<IReadOnlyList<Guid>?> GetApprovedRolesAsync(CancellationToken cancellation = default)
    {
        var reply = await RunAsync("status", cancellation);
        return reply.Joined ? reply.Roles ?? throw new JsonException("Missing approved role list.") : null;
    }

    public async Task<MirrorRoomRoleAccess?> GetRoleAccessAsync(CancellationToken cancellation = default)
    {
        var reply = await RunAsync("status", cancellation);
        if (!reply.Joined) return null;
        if (reply.Roles is null || reply.PendingRoles is null) throw new JsonException("Missing room role access state.");
        return new(reply.Roles, reply.PendingRoles);
    }

    public async Task<bool> LeaveAsync(CancellationToken cancellation = default) =>
        (await RunAsync("leave", cancellation)).Accepted;

    internal async Task<bool> FollowRolesAsync(MirrorReplica replica, IEnumerable<Guid> roles, CancellationToken cancellation)
    {
        string[] selected = MirrorSubscriber.SelectRoles(roles);
        if (replica.RoomSubscriptionId is not { } subscriber) return false;
        return (await PairingClient.ExchangeAsync(endpoint,
            new(TransportSocket.Version, RoomCode, "follow_roles", Credential, Id, SubscriberId: subscriber, ActorRoles: selected),
            cancellation)).Accepted;
    }

    internal async Task<IReadOnlyDictionary<Guid, long>?> FollowApprovedRolesAsync(MirrorReplica replica,
        IReadOnlyDictionary<Guid, long>? previous, CancellationToken cancellation)
    {
        if (replica.RoomSubscriptionId is not { } subscriber) return null;
        var requested = previous?.ToDictionary(entry => entry.Key.ToString("N"), entry => entry.Value, StringComparer.Ordinal);
        var reply = await PairingClient.ExchangeAsync(endpoint,
            new(TransportSocket.Version, RoomCode, "follow_approved", Credential, Id, SubscriberId: subscriber, ActorGrants: requested),
            cancellation).ConfigureAwait(false);
        if (!reply.Accepted) return null;
        if (reply.ActorGrants is not { Count: <= TransportSocket.MaxActorRecords } grants)
            throw new JsonException("Missing the approved role grants.");
        var authorized = new Dictionary<Guid, long>();
        foreach (var (key, grant) in grants)
        {
            if (grant <= 0 || !TransportSocket.TryActorKey(key, out var role) ||
                (previous is not null && previous.GetValueOrDefault(role) != grant))
                throw new JsonException("Invalid approved role grant.");
            authorized.Add(role, grant);
        }
        return authorized;
    }

    private Task<PairingReply> RunAsync(string command, CancellationToken cancellation, string? text = null,
        Guid role = default, bool allow = false, Guid? target = null) => PairingClient.ExchangeAsync(endpoint,
        new(TransportSocket.Version, RoomCode, command, Credential, Id, role, text, allow, target), cancellation);
}

internal static class PairingClient
{
    internal static async Task<PairingReply> ExchangeAsync(Uri endpoint, PairingCommand command, CancellationToken cancellation)
    {
        using var socket = new ClientWebSocket();
        await RelayConnection.ConnectWebSocketAsync(socket, endpoint, cancellation).ConfigureAwait(false);
        return await RelayConnection.ExchangeAsync(async token =>
        {
            await TransportSocket.SendAsync(socket, command, token).ConfigureAwait(false);
            return await TransportSocket.ReceiveAsync<PairingReply>(socket, token).ConfigureAwait(false) ??
                throw new JsonException("Relay did not reply to the pairing request.");
        }, cancellation).ConfigureAwait(false);
    }
}
