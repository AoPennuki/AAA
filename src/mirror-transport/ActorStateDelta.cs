using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

// A patch is relative to a full frame on this connection. Independent samples
// can be skipped without leaving the next sample dependent on the skipped one.
internal static class ActorStateDelta
{
    internal const int MaxFrameBytes = 40 * 1024;
    internal const int FullFrameIntervalMs = 2000;
    internal const string BaselineChanged = "Actor state baseline changed";

    private static bool OptionalField(string name) =>
        name is "poseMode" or "pose" or "poseOffsets" or "ikTargets" or "sampleTimeMs";

    private sealed record BoneEdit(string Channel, byte[] Records);
    private sealed record Diff(Dictionary<string, JsonElement> Set, string[] Remove,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BoneEdit? Bone);

    private static bool RequiredField(string name) => name is "root" or "animation" or "effects";

    private static Dictionary<string, JsonElement>? ReadFrameFields(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object) return null;
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var part in frame.EnumerateObject())
            if (!(part.Name == "roleId" || RequiredField(part.Name) || OptionalField(part.Name)) ||
                !fields.TryAdd(part.Name, part.Value))
                return null;

        return ValidFrameFields(fields) ? fields : null;
    }

    private static bool ValidFrameFields(Dictionary<string, JsonElement> fields) =>
        fields.GetValueOrDefault("roleId") is { ValueKind: JsonValueKind.String } identity &&
        identity.TryGetGuid(out var role) && role != Guid.Empty &&
        fields.GetValueOrDefault("root").ValueKind == JsonValueKind.Object &&
        fields.GetValueOrDefault("animation").ValueKind == JsonValueKind.Object &&
        fields.GetValueOrDefault("effects").ValueKind == JsonValueKind.Object;

    internal static bool TryCreate(JsonElement baseline, JsonElement frame, out JsonElement patch, bool boneDeltas = false)
    {
        patch = default;
        var before = ReadFrameFields(baseline);
        var after = ReadFrameFields(frame);
        if (before == null || after == null || !JsonElement.DeepEquals(before["roleId"], after["roleId"]) ||
            (boneDeltas && PoseChannel(before) != PoseChannel(after)))
            return false;

        var set = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in after)
            if (!before.TryGetValue(name, out var previous) || !JsonElement.DeepEquals(previous, value))
                set.Add(name, value);
        var remove = before.Keys.Where(name => !after.ContainsKey(name)).ToArray();
        var bone = boneDeltas ? WriteBoneEdit(before, after, set) : null;
        var delta = TransportSocket.PayloadElement(new Diff(set, remove, bone));
        // Account for the base sequence field in the containing write/delivery.
        if (TransportSocket.RawPayloadBytes(delta) + 43 >= TransportSocket.RawPayloadBytes(frame))
            return false;

        patch = delta;
        return true;
    }

    internal static bool TryApply(JsonElement baseline, JsonElement patch, out JsonElement frame, int? boneCount = null)
    {
        frame = default;
        var fields = ReadFrameFields(baseline);
        if (fields == null || patch.ValueKind != JsonValueKind.Object) return false;
        bool hasBone = patch.TryGetProperty("bone", out var bone);
        if (patch.EnumerateObject().Count() != (hasBone ? 3 : 2) ||
            !patch.TryGetProperty("set", out var set) || set.ValueKind != JsonValueKind.Object ||
            !patch.TryGetProperty("remove", out var remove) || remove.ValueKind != JsonValueKind.Array)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in set.EnumerateObject())
        {
            if (!(RequiredField(part.Name) || OptionalField(part.Name)) || !names.Add(part.Name)) return false;
            fields[part.Name] = part.Value;
        }
        foreach (var item in remove.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name || !OptionalField(name) ||
                !names.Add(name) || !fields.Remove(name))
                return false;
        }
        if (hasBone && (boneCount is not { } count || !ApplyBoneEdit(baseline, fields, names, bone, count))) return false;
        if (!ValidFrameFields(fields)) return false;

        frame = TransportSocket.PayloadElement(fields);
        return TransportSocket.RawPayloadBytes(frame) <= MaxFrameBytes;
    }

    private static BoneEdit? WriteBoneEdit(Dictionary<string, JsonElement> before,
        Dictionary<string, JsonElement> after, Dictionary<string, JsonElement> set)
    {
        var channel = PoseChannel(after);
        if (channel == null || PoseChannel(before) != channel || !set.TryGetValue(channel, out var next) ||
            !next.TryGetBytesFromBase64(out var current) || !before[channel].TryGetBytesFromBase64(out var baseline) ||
            BonePacketDelta.Create(baseline, current) is not { } edit) return null;

        var patch = new BoneEdit(channel, edit);
        if (TransportSocket.RawPayloadBytes(TransportSocket.PayloadElement(patch)) + 4 >=
            TransportSocket.RawPayloadBytes(next) + channel.Length)
            return null;

        set.Remove(channel);
        return patch;
    }

    private static bool ApplyBoneEdit(JsonElement baseline, Dictionary<string, JsonElement> fields, HashSet<string> edited,
        JsonElement bone, int count)
    {
        if (bone.ValueKind != JsonValueKind.Object || bone.EnumerateObject().Count() != 2 ||
            !bone.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.String ||
            !bone.TryGetProperty("records", out var bytes) || bytes.ValueKind != JsonValueKind.String)
            return false;

        var name = channel.GetString();
        if (name is not ("pose" or "poseOffsets") || edited.Contains(name) || PoseChannel(fields) != name ||
            !baseline.TryGetProperty("poseMode", out var mode) || mode.ValueKind != JsonValueKind.True ||
            !bytes.TryGetBytesFromBase64(out var delta) || !fields[name].TryGetBytesFromBase64(out var original))
            return false;

        if (BonePacketDelta.Apply(original, delta, count) is not { } rebuilt) return false;
        fields[name] = TransportSocket.PayloadElement(rebuilt);
        return true;
    }

    private static string? PoseChannel(Dictionary<string, JsonElement> fields)
    {
        if (fields.GetValueOrDefault("poseMode").ValueKind != JsonValueKind.True) return null;
        bool absolute = fields.GetValueOrDefault("pose").ValueKind == JsonValueKind.String;
        bool relative = fields.GetValueOrDefault("poseOffsets").ValueKind == JsonValueKind.String;
        return absolute == relative ? null : absolute ? "pose" : "poseOffsets";
    }
}
