using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

public enum MirrorBoneSlot { Character, MainHand, OffHand, Prop, Ornament }
public sealed record MirrorBoneId(string Name, int Partial, MirrorBoneSlot Slot);
public sealed record MirrorBoneSample(ushort BoneIndex, Vector3? Position, Quaternion? Rotation, Vector3? Scale);
public sealed record MirrorIkTarget([property: JsonRequired] ushort BoneIndex, [property: JsonRequired] Vector3 ModelPosition);
public enum MirrorNativeActorKind { None, Player, Npc, Hostile }
public sealed record MirrorNativeNpc(uint BaseId, uint NameId);
public sealed record MirrorDutyActor(ushort ContentId, uint EntityId, uint BaseId, bool Environment)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? HomeWorldId { get; init; }
}

public sealed record MirrorActorProfile(Guid RoleId, string LayoutId, string RigId,
    IReadOnlyList<MirrorBoneId> Bones, JsonElement Appearance)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EditableRoot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RootEditAcks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalPlayer { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? HostilePeers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public MirrorNativeActorKind NativeKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MirrorNativeNpc? NativeNpc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deleted { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MirrorDutyActor? DutyActor { get; init; }
}
public sealed record MirrorActorRoot([property: JsonRequired] Vector3 Position,
    [property: JsonRequired] float Yaw, Quaternion? Rotation)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, long>? Versions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, Guid>? Authors { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? PendingEdits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, long>? AppliedVersions { get; init; }
}
public sealed record MirrorActorFrame(Guid RoleId, MirrorActorRoot Root,
    IReadOnlyList<MirrorBoneSample> Bones, JsonElement Animation, JsonElement Effects)
{
    public bool PoseMode { get; init; }
    public bool BoneOffsets { get; init; }
    public long? SampleTimeMs { get; init; }
    public IReadOnlyList<MirrorIkTarget> IkTargets { get; init; } = [];
}

public enum MirrorActorCueKind { AnimationStart = 1, AnimationStop, VfxStart, VfxStop }
public sealed record MirrorActorCue(Guid RoleId, long ProfileRevision, string Instance, MirrorActorCueKind Kind, JsonElement Data)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SampleTimeMs { get; init; }
}

public static class MirrorActorPackets
{
    internal const int MaxHostilePeers = 239;
    internal const int MaxBones = BonePacketFormat.MaxBones;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { IncludeFields = true };

    private sealed record FrameWire(Guid RoleId, [property: JsonRequired] MirrorActorRoot Root,
        bool? PoseMode, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Pose,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? PoseOffsets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MirrorIkTarget>? IkTargets,
        JsonElement Animation, JsonElement Effects,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SampleTimeMs = null);

    public static JsonElement Profile(MirrorActorProfile profile)
    {
        ValidateProfile(profile);
        return JsonSerializer.SerializeToElement(profile, Json);
    }

    public static JsonElement Frame(MirrorActorFrame frame, MirrorActorProfile profile)
    {
        if (profile.RoleId == Guid.Empty || profile.Bones is null || profile.Bones.Count > MaxBones)
            throw Invalid("Invalid frame profile identity.");
        ValidateFrame(frame, profile);
        byte[]? pose = frame.Bones.Count == 0 ? null : MirrorBonePacket.Encode(frame.Bones, profile.Bones.Count);
        return JsonSerializer.SerializeToElement(new FrameWire(frame.RoleId, frame.Root,
            frame.PoseMode, frame.BoneOffsets ? null : pose, frame.BoneOffsets ? pose : null,
            frame.IkTargets.Count == 0 ? null : frame.IkTargets, frame.Animation, frame.Effects, frame.SampleTimeMs), Json);
    }

    public static JsonElement Cue(MirrorActorCue cue)
    {
        ValidateCue(cue);
        return JsonSerializer.SerializeToElement(cue, Json);
    }

    // Both objects use FrameWire. Optional payload channels can appear or disappear between frames.
    internal static bool SameLiveFrame(JsonElement previous, JsonElement next)
    {
        int fields = 0;
        foreach (var property in previous.EnumerateObject())
        {
            if (property.NameEquals("sampleTimeMs")) continue;
            if (!next.TryGetProperty(property.Name, out var value) || !JsonElement.DeepEquals(property.Value, value))
                return false;
            fields++;
        }
        return fields == next.EnumerateObject().Count(property => !property.NameEquals("sampleTimeMs"));
    }

    internal static MirrorActorProfile ReadProfile(JsonElement data)
    {
        var profile = data.Deserialize<MirrorActorProfile>(Json) ?? throw Invalid("Missing actor profile.");
        ValidateProfile(profile);
        return profile with
        {
            Bones = Array.AsReadOnly(profile.Bones.ToArray()),
            HostilePeers = profile.HostilePeers is { } peers ? Array.AsReadOnly(peers.ToArray()) : null
        };
    }

    internal static MirrorActorFrame ReadFrame(JsonElement data, MirrorActorProfile profile)
    {
        var wire = data.Deserialize<FrameWire>(Json) ?? throw Invalid("Missing actor state.");
        if (wire.PoseOffsets != null && (wire.PoseMode != true || wire.Pose != null))
            throw Invalid("Offset channels require explicit pose mode and a single bone channel space.");
        IReadOnlyList<MirrorBoneSample> bones = (wire.PoseOffsets ?? wire.Pose) is { Length: > 0 } pose
            ? MirrorBonePacket.Decode(pose, profile.Bones.Count) : [];
        var frame = new MirrorActorFrame(wire.RoleId, wire.Root,
            bones, wire.Animation, wire.Effects)
        {
            // Older V3 frames encoded an empty bone packet when playing animation alone.
            PoseMode = wire.PoseMode ?? (bones.Count > 0),
            BoneOffsets = wire.PoseOffsets != null,
            SampleTimeMs = wire.SampleTimeMs,
            IkTargets = wire.IkTargets ?? []
        };
        ValidateFrame(frame, profile);
        return frame;
    }

    internal static MirrorActorCue ReadCue(JsonElement data)
    {
        var cue = data.Deserialize<MirrorActorCue>(Json) ?? throw Invalid("Missing actor cue.");
        ValidateCue(cue);
        return cue;
    }

    internal static bool Finite(Vector3 vector, float bound) =>
        Finite(vector.X, bound) && Finite(vector.Y, bound) && Finite(vector.Z, bound);

    internal static bool ValidRotation(Quaternion rotation) => BonePacketFormat.ValidRotation(rotation);

    private static bool Finite(float number, float bound) => float.IsFinite(number) && Math.Abs(number) <= bound;

    private static void ValidateProfile(MirrorActorProfile profile)
    {
        if (profile.RoleId == Guid.Empty || !Text(profile.LayoutId, 256) || !Text(profile.RigId, 128) ||
            profile.Appearance.ValueKind != JsonValueKind.Object || profile.Bones is null || profile.Bones.Count > MaxBones ||
            profile.DisplayName != null && !Text(profile.DisplayName, 128) || !Enum.IsDefined(profile.NativeKind) ||
            profile.HostilePeers is { } peers && (!profile.LocalPlayer || peers.Count > MaxHostilePeers ||
                peers.Distinct().Count() != peers.Count) ||
            profile.NativeNpc is { } npc && (profile.NativeKind is not (MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile) ||
                npc.BaseId == 0 || npc.NameId == 0) ||
            profile.DutyActor is { } duty && !IsDutyActorValid(duty, profile.NativeKind, profile.LocalPlayer))
            throw Invalid("Invalid actor profile.");
        var distinct = new HashSet<MirrorBoneId>(profile.Bones.Count);
        foreach (var bone in profile.Bones)
            if (bone is null || !Text(bone.Name, 64) || bone.Partial is < 0 or > 255 || !Enum.IsDefined(bone.Slot) ||
                !distinct.Add(bone))
                throw Invalid("Invalid or duplicate bone identity.");
    }

    internal static bool IsDutyActorValid(MirrorDutyActor duty, MirrorNativeActorKind kind, bool localPlayer)
    {
        if (duty.ContentId == 0 || duty.EntityId >= 0xE0000000 || duty.HomeWorldId == 0) return false;
        if (kind == MirrorNativeActorKind.Player)
            return duty.EntityId != 0 && (duty.Environment ? !localPlayer && duty.HomeWorldId.HasValue : localPlayer);
        return duty.Environment && !localPlayer && !duty.HomeWorldId.HasValue &&
            kind is MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile;
    }

    private static void ValidateFrame(MirrorActorFrame frame, MirrorActorProfile profile)
    {
        if (frame.RoleId != profile.RoleId || frame.SampleTimeMs is < 0 or > 50_000_000_000_000L || frame.Root is null || !Finite(frame.Root.Position, 100_000) ||
            !Finite(frame.Root.Yaw, 7) || (frame.Root.Rotation is { } rotation && !ValidRotation(rotation)) ||
            frame.Animation.ValueKind != JsonValueKind.Object || frame.Effects.ValueKind != JsonValueKind.Object ||
            frame.Bones is null || frame.IkTargets is null ||
            (frame.BoneOffsets && frame.Bones.Count == 0) ||
            (!frame.PoseMode && (frame.Bones.Count != 0 || frame.IkTargets.Count != 0)))
            throw Invalid("Invalid actor frame.");
        if (frame.IkTargets.Count > profile.Bones.Count) throw Invalid("Too many IK targets.");
        int previous = -1;
        foreach (var target in frame.IkTargets)
        {
            if (target is null || target.BoneIndex <= previous || target.BoneIndex >= profile.Bones.Count ||
                !Finite(target.ModelPosition, 10_000))
                throw Invalid("Invalid or out-of-order IK target.");
            previous = target.BoneIndex;
        }
    }

    private static void ValidateCue(MirrorActorCue cue)
    {
        if (cue.RoleId == Guid.Empty || cue.ProfileRevision <= 0 || !Text(cue.Instance, 96) || !Enum.IsDefined(cue.Kind) ||
            cue.SampleTimeMs is < 0 or > 50_000_000_000_000L || cue.Data.ValueKind != JsonValueKind.Object)
            throw Invalid("Invalid actor cue.");
    }

    private static bool Text(string? value, int max) =>
        value is { Length: > 0 } && value.Length <= max && value.All(character => !char.IsControl(character));

    private static JsonException Invalid(string reason) => new(reason);
}
