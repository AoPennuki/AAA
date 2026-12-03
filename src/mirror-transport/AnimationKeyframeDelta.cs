using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

internal sealed record TrackLaneDelta([property: JsonRequired] TrackLaneDelta.Lane[] Lanes, float? Duration = null)
{
    internal sealed record Lane(
        [property: JsonRequired] string Name,
        [property: JsonRequired] JsonElement[] Set,
        [property: JsonRequired] string[] Remove,
        int? BoneIndex = null);

    private const int MaxDocumentBytes = 768 * 1024;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] AnimationLanes = ["Keyframes", "LipKeyframes", "GazeKeyframes", "NativeEyeKeyframes",
        "ParameterKeyframes", "RaceKeyframes", "VfxEvents"];
    private static readonly string[] CameraLanes = ["Keyframes", "LensKeyframes", "FovKeyframes", "DistanceKeyframes", "DofKeyframes"];

    internal static bool TryCreate(JsonElement before, JsonElement after, bool camera, out JsonElement patch)
    {
        patch = default;
        if (!ReadTrack(before, out var previous, out float oldDuration) ||
            !ReadTrack(after, out var next, out float newDuration))
            return false;

        var edits = new List<Lane>();
        int total = 0;
        foreach (string lane in camera ? CameraLanes : AnimationLanes)
            if (!Compare(previous, next, lane, null)) return false;
        if (!camera)
        {
            if (!ReadBoneTracks(previous, out var oldBones) || !ReadBoneTracks(next, out var bones) ||
                oldBones.GetArrayLength() != bones.GetArrayLength()) return false;
            for (int i = 0; i < bones.GetArrayLength(); i++)
                if (!Compare(oldBones[i], bones[i], "BoneTracks", i)) return false;
        }
        if (edits.Count == 0) return false;
        var delta = new TrackLaneDelta(edits.ToArray(), oldDuration == newDuration ? null : newDuration);
        if (!delta.TryMerge(before, previous, camera, out var updated) || !JsonElement.DeepEquals(updated, after))
            return false;
        var encoded = TransportSocket.PayloadElement(delta);
        if (TransportSocket.RawPayloadBytes(encoded) > TimelineKeyframeDelta.MaxPatchBytes) return false;
        patch = encoded;
        return true;

        bool Compare(JsonElement oldLane, JsonElement newLane, string name, int? bone)
        {
            string field = bone.HasValue ? "Keyframes" : name;
            if (!TryArray(oldLane, field, out var oldFrames) || !TryArray(newLane, field, out var newFrames))
                return false;
            if (JsonElement.DeepEquals(oldFrames, newFrames)) return true;
            if (!TimelineKeyframeDelta.TryCompareFrames(oldFrames, newFrames, out var changed, out var removed))
                return false;
            total += changed.Length + removed.Length;
            if (total > TimelineKeyframeDelta.MaxEdits || changed.Length + removed.Length == 0) return false;
            edits.Add(new(name, changed, removed, bone));
            return true;
        }
    }

    internal static bool TryApply(JsonElement baseline, JsonElement patch, bool camera, out JsonElement full)
    {
        full = default;
        if (patch.ValueKind != JsonValueKind.Object || TransportSocket.RawPayloadBytes(patch) > TimelineKeyframeDelta.MaxPatchBytes)
            return false;
        try
        {
            if (!TimelineKeyframeDelta.TryUnpack(ref baseline, MaxDocumentBytes) || !ReadTrack(baseline, out var track, out _))
                return false;
            var delta = patch.Deserialize<TrackLaneDelta>(Web);
            return delta != null && delta.TryMerge(baseline, track, camera, out full);
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return false; }
    }

    private bool TryMerge(JsonElement baseline, JsonElement track, bool camera, out JsonElement output)
    {
        output = default;
        if (Lanes is not { Length: > 0 and <= TimelineKeyframeDelta.MaxEdits } ||
            Duration is { } duration && (!float.IsFinite(duration) || duration < 0))
            return false;
        var touched = new HashSet<(string, int?)>();
        int total = 0;
        var replacements = new List<(Lane Lane, JsonElement Keys)>();
        foreach (var lane in Lanes)
        {
            if (lane?.Set == null || lane.Remove == null ||
                !touched.Add((lane.Name, lane.BoneIndex)) ||
                !TryFindLane(track, lane, camera, out var current))
                return false;
            int count = lane.Set.Length + lane.Remove.Length;
            total += count;
            if (count == 0 || total > TimelineKeyframeDelta.MaxEdits ||
                !TimelineKeyframeDelta.TryMergeFrames(current, lane.Set, lane.Remove, out var keys))
                return false;
            replacements.Add((lane, keys));
        }

        var root = JsonNode.Parse(JsonMarshal.GetRawUtf8Value(baseline));
        if (root is not JsonObject document || document["Track"] is not JsonObject editable) return false;
        foreach (var (lane, keys) in replacements)
        {
            JsonNode? replacement = JsonNode.Parse(JsonMarshal.GetRawUtf8Value(keys));
            if (lane.BoneIndex is { } index)
            {
                if (editable["BoneTracks"] is not JsonArray tracks || tracks[index] is not JsonObject bone) return false;
                bone["Keyframes"] = replacement;
            }
            else editable[lane.Name] = replacement;
        }
        if (Duration is { } end) editable["Duration"] = end;
        var merged = JsonSerializer.SerializeToElement(document);
        if (!ReadTrack(merged, out var updated, out _) || !camera && !UniqueBoneFrameIds(updated)) return false;
        output = merged;
        return true;
    }

    private static bool ReadTrack(JsonElement archive, out JsonElement track, out float duration)
    {
        track = default;
        duration = 0;
        return archive.ValueKind == JsonValueKind.Object && TransportSocket.RawPayloadBytes(archive) <= MaxDocumentBytes &&
            archive.TryGetProperty("Track", out track) && track.ValueKind == JsonValueKind.Object &&
            track.TryGetProperty("Duration", out var end) && TimelineKeyframeDelta.TryTime(end, out duration);
    }

    private static bool TryFindLane(JsonElement track, Lane lane, bool camera, out JsonElement frames)
    {
        frames = default;
        if (lane.BoneIndex is { } index)
            return !camera && lane.Name == "BoneTracks" && ReadBoneTracks(track, out var bones) &&
                index >= 0 && index < bones.GetArrayLength() && TryArray(bones[index], "Keyframes", out frames);
        return (camera ? CameraLanes : AnimationLanes).Contains(lane.Name, StringComparer.Ordinal) &&
            TryArray(track, lane.Name, out frames);
    }

    private static bool UniqueBoneFrameIds(JsonElement track)
    {
        if (!ReadBoneTracks(track, out var lanes)) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lane in lanes.EnumerateArray())
        {
            if (!TryArray(lane, "Keyframes", out var keys)) return false;
            foreach (var key in keys.EnumerateArray())
                if (TimelineKeyframeDelta.ReadFrameId(key) is not { } id || !ids.Add(id))
                    return false;
        }
        return true;
    }

    private static bool ReadBoneTracks(JsonElement track, out JsonElement bones) => TryArray(track, "BoneTracks", out bones);

    private static bool TryArray(JsonElement item, string name, out JsonElement array)
    {
        array = default;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out array) && array.ValueKind == JsonValueKind.Array;
    }
}

internal static class AnimationKeyframeDelta
{
    internal static bool IsAnimationTrack(string? key) =>
        TransportSocket.TryActorTrackKey(key, out _) && key!.EndsWith(":animation", StringComparison.Ordinal);

    internal static bool TryCreate(JsonElement before, JsonElement after, out JsonElement patch) =>
        TrackLaneDelta.TryCreate(before, after, camera: false, out patch);

    internal static bool TryApply(JsonElement baseline, JsonElement patch, out JsonElement full) =>
        TrackLaneDelta.TryApply(baseline, patch, camera: false, out full);
}
