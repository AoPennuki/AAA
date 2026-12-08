using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

public sealed record MirrorRoomJoinRequest(Guid MemberId, string Name);
public sealed record MirrorRoomRoleRequest(Guid MemberId, string Name, Guid RoleId);
public sealed record MirrorRoomRequests(MirrorRoomJoinRequest[] Join, MirrorRoomRoleRequest[] Pair);
public sealed record MirrorRoomRoleAccess(IReadOnlyList<Guid> Approved, IReadOnlyList<Guid> Pending);

internal sealed record PairingCommand([property: JsonRequired] int Version, string RoomCode, string Type,
    string Credential, Guid MemberId = default, Guid RoleId = default, string? Text = null, bool Allow = false,
    Guid? TargetMemberId = null, Guid? SubscriberId = null, string[]? ActorRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, long>? ActorGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InviteToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool KeepPlacedObjects = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExtendedDutyActors = false);

public sealed record NetworkMember(Guid Id, string Name, bool Online);
public sealed record NetworkRole(Guid Id, string Name, Guid Controller)
{
    public Guid Owner { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ControlEpoch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ProfileRevision { get; init; }
}
public sealed record NetworkRoster(NetworkMember[] Members, NetworkRole[] Roles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RelayTimeMs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RoomFactions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExtendedDutyActors { get; init; }
}

internal sealed record PairingReply(bool Accepted, bool Joined = false, string? RoleCode = null,
    Guid[]? Roles = null, MirrorRoomRequests? Requests = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RoleId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? PendingRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, long>? ActorGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MirrorRoomRoleRequest[]? RoleMembers = null, NetworkRoster? Roster = null, string? ShortCode = null, string? RoomCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ControlEpoch = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ProfileRevision = 0);
