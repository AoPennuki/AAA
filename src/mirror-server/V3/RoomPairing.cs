using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TimelineRecorder.Mirror.V3;

// All operations run under the owning transport session's lock.
internal sealed class RoomPairing(string hostToken)
{
    private const int MaxMembers = 240;
    private static readonly TimeSpan PendingJoinLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RoleInviteLifetime = TimeSpan.FromMinutes(15);
    private static readonly PairingReply Accepted = new(true);
    internal static readonly PairingReply Denied = new(false);

    private sealed record Member(string Token, string Name, long RequestedAt)
    {
        internal bool Joined { get; set; }
        internal bool ActorInviteOnly { get; set; }
        internal HashSet<Guid> Pending { get; } = [];
        internal Dictionary<Guid, RoleGrant> Roles { get; } = [];
    }

    private sealed record RoleGrant(long Id, long Revision);
    private sealed record DirectInvite(string Token, long IssuedAt)
    {
        internal Guid? RedeemedBy { get; set; }
    }

    private sealed record RoleInvite(string Code)
    {
        internal bool Matched { get; set; }
    }

    private readonly Dictionary<Guid, Member> members = [];
    private readonly Member host = new(hostToken, "Host", 0) { Joined = true };
    private readonly Dictionary<Guid, RoleInvite> roles = [];
    private readonly Dictionary<Guid, DirectInvite> directInvites = [];
    private long nextGrantId;
    private string? networkTicket;
    internal string? ShortCode { get; private set; }
    internal bool NetworkRoom => networkTicket != null;
    internal bool KeepPlacedObjects { get; private set; }
    internal bool ExtendedDutyActors { get; private set; }

    internal string OpenNetworkRoom(bool keepPlacedObjects, bool extendedDutyActors)
    {
        KeepPlacedObjects |= keepPlacedObjects;
        if (networkTicket == null) ExtendedDutyActors = extendedDutyActors && members.Count == 0;
        networkTicket ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        ShortCode ??= NetworkRoomCode.FromTicket(networkTicket);
        return networkTicket;
    }

    internal bool AdmitViewer(PairingCommand command, Func<Guid, bool> retained)
    {
        if (networkTicket == null || ExtendedDutyActors && !command.ExtendedDutyActors ||
            !(command.Type == "network_short_join"
            ? ShortCode != null && NetworkRoomCode.Matches(command.RoomCode, ShortCode)
            : IsCredential(command.InviteToken) && Matches(command.InviteToken!, networkTicket)) ||
            command.MemberId == Guid.Empty || !IsCredential(command.Credential) ||
            command.Text is not { Length: >= 1 and <= 64 } name || name.Any(char.IsControl)) return false;
        foreach (var entry in members.Where(e => !retained(e.Key) &&
            Stopwatch.GetElapsedTime(e.Value.RequestedAt) > TimeSpan.FromMinutes(1)).ToArray())
            members.Remove(entry.Key);
        if (members.ContainsKey(command.MemberId)) return IsJoined(command.MemberId, command.Credential);
        return members.Count < MaxMembers && members.TryAdd(command.MemberId,
            new(command.Credential, name, Stopwatch.GetTimestamp()) { Joined = true, ActorInviteOnly = true });
    }

    internal void ExpireNetworkMember(Guid id)
    {
        if (NetworkRoom) members.Remove(id);
    }

    internal NetworkMember[] NetworkMembers(Func<Guid, bool> online) =>
        AllMembers().Where(entry => entry.Value.Joined)
            .Select(entry => new NetworkMember(entry.Key, entry.Value.Name, online(entry.Key))).ToArray();

    internal void GrantViewing(Guid member, IEnumerable<Guid> roleIds, long revision)
    {
        if (FindMember(member) is not { Joined: true } viewer) return;
        foreach (var role in roleIds) AddGrant(viewer, role, revision);
    }


    internal bool CanPublish(Guid id, string? token) =>
        id != Guid.Empty && IsJoined(id, token);

    internal bool IsJoined(Guid id, string? token) => KnownMember(id, token) is { Joined: true };
    internal bool IsJoinedMember(Guid id) => FindMember(id) is { Joined: true };
    internal bool IsApprovedMember(Guid id) => id != Guid.Empty && FindMember(id) is { Joined: true, ActorInviteOnly: false };
    internal bool IsActorInviteOnly(Guid id) => FindMember(id) is { ActorInviteOnly: true };

    internal Dictionary<string, long>? SelectApprovedGrants(Guid memberId, string? token,
        IReadOnlyDictionary<string, long>? previous)
    {
        if (KnownMember(memberId, token) is not { Joined: true } member) return null;
        var grants = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (role, grant) in member.Roles)
        {
            string key = role.ToString("N");
            if (previous is null || previous.GetValueOrDefault(key) == grant.Id) grants.Add(key, grant.Id);
        }
        return grants;
    }

    internal (Dictionary<string, long> Grants, long Floor)? SelectGrants(Guid memberId, string? token, IReadOnlySet<string>? selected,
        IReadOnlyDictionary<string, long>? previous)
    {
        if (selected is null || KnownMember(memberId, token) is not { Joined: true } member) return null;
        var granted = new Dictionary<string, long>(StringComparer.Ordinal);
        long floor = 0;
        foreach (string key in selected)
        {
            if (member.Roles.TryGetValue(Guid.ParseExact(key, "N"), out var grant) &&
                (previous is null || previous[key] == grant.Id))
            {
                granted.Add(key, grant.Id);
                floor = Math.Max(floor, grant.Revision);
            }
            else if (previous is null) return null;
        }
        return (granted, floor);
    }

    internal PairingReply Execute(PairingCommand command, Func<Guid, Guid?> actorOwner, long revision, out Guid? revokedMember)
    {
        revokedMember = null;
        if (!IsCredential(command.Credential)) return Denied;
        foreach (var pending in members.Where(entry => !entry.Value.Joined &&
                     Stopwatch.GetElapsedTime(entry.Value.RequestedAt) >= PendingJoinLifetime).ToArray())
            members.Remove(pending.Key);

        bool isHost = Matches(command.Credential, hostToken);
        if (isHost && command.Type == "join_decision")
        {
            if (!members.TryGetValue(command.MemberId, out var applicant)) return Denied;
            if (command.Allow)
            {
                applicant.Joined = true;
                applicant.ActorInviteOnly = false;
            }
            else members.Remove(command.MemberId);
            return Accepted;
        }
        Guid caller = isHost ? Guid.Empty : command.MemberId;
        if (command.Type == "invite_redeem")
            return RedeemInvite(command, caller, actorOwner, revision);
        if (command.Type == "join")
        {
            if (KnownMember(caller, command.Credential) is { } prior)
                return new(true, Joined: prior.Joined);
            if (caller == Guid.Empty || members.Count >= MaxMembers ||
                command.Text is not { Length: >= 1 and <= 64 } name || name.Any(char.IsControl))
                return Denied;
            return members.TryAdd(caller, new(command.Credential, name, Stopwatch.GetTimestamp()))
                ? Accepted : Denied;
        }

        if (KnownMember(caller, command.Credential) is not { } member) return Denied;
        switch (command.Type)
        {
            case "status":
                return new(true, Joined: member.Joined, Roles: member.Roles.Keys.ToArray(), PendingRoles: member.Pending.ToArray());
            case "leave" when !isHost:
                members.Remove(caller);
                return Accepted;
            case "pair_request" when member.Joined && command.Text is { Length: 19 } code:
                var match = roles.FirstOrDefault(role => role.Value.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
                if (match.Value is null || actorOwner(match.Key) is not { } owner || owner == caller) return Denied;
                if (!member.Roles.ContainsKey(match.Key)) member.Pending.Add(match.Key);
                return new(true, RoleId: match.Key);
            default:
                return member.Joined ? ManageRoles(command, caller, actorOwner, revision, out revokedMember) : Denied;
        }
    }

    private PairingReply ManageRoles(PairingCommand command, Guid owner, Func<Guid, Guid?> actorOwner, long revision,
        out Guid? revokedMember)
    {
        revokedMember = null;
        bool isHost = owner == Guid.Empty;
        switch (command.Type)
        {
            case "requests":
                return new(true, Requests: new(
                    isHost ? members.Where(entry => !entry.Value.Joined)
                        .Select(entry => new MirrorRoomJoinRequest(entry.Key, entry.Value.Name)).Take(64).ToArray() : [],
                    AllMembers().SelectMany(entry => entry.Value.Pending.Where(role => actorOwner(role) == owner)
                        .Select(role => new MirrorRoomRoleRequest(entry.Key, entry.Value.Name, role))).Take(64).ToArray()));
            case "role_code" when actorOwner(command.RoleId) == owner:
                if (!roles.TryGetValue(command.RoleId, out var invite))
                {
                    string code;
                    do { code = "AR-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)); }
                    while (roles.Values.Any(role => role.Code == code));
                    roles.Add(command.RoleId, invite = new(code));
                }
                return new(true, RoleCode: invite.Code);
            case "invite_issue" when actorOwner(command.RoleId) == owner:
                string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                directInvites[command.RoleId] = new(ticket, Stopwatch.GetTimestamp());
                return new(true, RoleCode: ticket);
            case "role_members" when actorOwner(command.RoleId) == owner:
                return new(true, RoleMembers: AllMembers().Where(entry => entry.Value.Roles.ContainsKey(command.RoleId))
                    .Select(entry => new MirrorRoomRoleRequest(entry.Key, entry.Value.Name, command.RoleId)).ToArray());
        }

        Guid? target = command.TargetMemberId ?? (isHost ? command.MemberId : null);
        if (target is not { } targetId || targetId == owner || actorOwner(command.RoleId) != owner ||
            FindMember(targetId) is not { Joined: true } member)
            return Denied;
        switch (command.Type)
        {
            case "pair_decision" when roles.TryGetValue(command.RoleId, out var invite):
                if (member.Pending.Remove(command.RoleId))
                {
                    if (command.Allow)
                    {
                        AddGrant(member, command.RoleId, revision);
                        invite.Matched = true;
                    }
                    return Accepted;
                }
                return command.Allow && member.Roles.ContainsKey(command.RoleId) ? Accepted : Denied;
            case "role_access":
                if (command.Allow && (!roles.TryGetValue(command.RoleId, out var shared) || !shared.Matched)) return Denied;
                member.Pending.Remove(command.RoleId);
                if (command.Allow) AddGrant(member, command.RoleId, revision);
                else if (member.Roles.Remove(command.RoleId)) revokedMember = targetId;
                return Accepted;
            default:
                return Denied;
        }
    }

    private PairingReply RedeemInvite(PairingCommand command, Guid caller, Func<Guid, Guid?> actorOwner, long revision)
    {
        if (!IsCredential(command.InviteToken)) return Denied;
        var match = directInvites.FirstOrDefault(entry => Matches(command.InviteToken!, entry.Value.Token));
        if (match.Value is not { } invite || Stopwatch.GetElapsedTime(invite.IssuedAt) >= RoleInviteLifetime ||
            actorOwner(match.Key) is not { } owner || owner == caller) return Denied;
        var member = KnownMember(caller, command.Credential);
        if (invite.RedeemedBy is { } redeemed)
            return redeemed == caller && member is { Joined: true } && member.Roles.ContainsKey(match.Key)
                ? new(true, Joined: true, RoleId: match.Key) : Denied;
        if (member is null)
        {
            if (caller == Guid.Empty || members.Count >= MaxMembers ||
                command.Text is not { Length: >= 1 and <= 64 } name || name.Any(char.IsControl)) return Denied;
            member = new(command.Credential, name, Stopwatch.GetTimestamp());
            if (!members.TryAdd(caller, member)) return Denied;
        }
        if (!member.Joined)
        {
            member.Joined = true;
            member.ActorInviteOnly = true;
        }
        member.Pending.Remove(match.Key);
        AddGrant(member, match.Key, revision);
        invite.RedeemedBy = caller;
        return new(true, Joined: true, RoleId: match.Key);
    }

    private void AddGrant(Member member, Guid role, long revision)
    {
        if (!member.Roles.ContainsKey(role))
            member.Roles.Add(role, new RoleGrant(++nextGrantId, revision));
    }

    internal void RemoveRole(Guid role)
    {
        roles.Remove(role);
        directInvites.Remove(role);
        foreach (var (_, member) in AllMembers())
        {
            member.Pending.Remove(role);
            member.Roles.Remove(role);
        }
    }

    private Member? FindMember(Guid id) => id == Guid.Empty ? host : members.GetValueOrDefault(id);

    private IEnumerable<KeyValuePair<Guid, Member>> AllMembers() => members.Prepend(KeyValuePair.Create(Guid.Empty, host));

    private Member? KnownMember(Guid id, string? token) =>
        IsCredential(token) && FindMember(id) is { } member && Matches(token!, member.Token) ? member : null;

    private static bool IsCredential(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);

    private static bool Matches(string token, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token), Encoding.ASCII.GetBytes(expected));
}
