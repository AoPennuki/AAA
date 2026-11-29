using System;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public readonly record struct MirrorRoleAssignment(Guid RoomId, Guid OwnerId, Guid RoleId, bool Paused = false)
{
    [JsonIgnore]
    public bool IsValid => RoomId != Guid.Empty && RoleId != Guid.Empty;

    public bool Matches(Guid room, Guid owner, Guid role) => RoomId == room && OwnerId == owner && RoleId == role;
}
