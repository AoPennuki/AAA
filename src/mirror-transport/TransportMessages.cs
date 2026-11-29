using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

internal sealed record OpenSession([property: JsonRequired] int Version, string? Code = null, long? AfterRevision = null,
    bool AllowResume = false, string? ResumeToken = null, string? EditorToken = null, string[]? ActorRoles = null,
    bool RequirePairing = false, Guid? MemberId = null, string? MemberToken = null, Guid? PublisherId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, long>? ActorGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ActorTracks = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LargeTimelineTracks = false);
internal sealed record SessionOpened(string Type, int Version, string? Code = null, string? ResumeToken = null,
    long LastSequence = 0, bool RequirePairing = false, Guid? PublisherId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, long>? ActorGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SubscriberId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RoomId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LargeTimelineTracks = false);

internal sealed record WriteMessage([property: JsonRequired] string Type, [property: JsonRequired] long Sequence,
    string? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Payload = default,
    long? ProfileRevision = null, int? LifetimeMs = null, long? ExpectedRevision = null);

internal sealed record WriteReceipt(string Type, long Sequence, long Revision, string? Reason = null,
    long? ProjectRevision = null, string? EditorToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DeliverySequence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? LeaseExpiresAtUnixMs = null);

internal sealed record Delivery(string Type, long Revision = 0, long Sequence = 0, string? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Payload = default,
    long? ProfileRevision = null, long? ExpiresAtUnixMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, long>? ActorGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ActorOwnerId = null);
