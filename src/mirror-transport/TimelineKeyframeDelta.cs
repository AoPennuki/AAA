using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

internal sealed record TimelineKeyframeDelta(
    [property: JsonRequired] JsonElement[] Set,
    [property: JsonRequired] string[] Remove,
    float? Duration = null)
{
    internal const string WriteType = "actor_track_patch";
    internal const int MaxDocumentBytes = 256 * 1024;
    internal const int MaxPatchBytes = 32 * 1024;
    internal const int MaxEdits = 64;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly record struct Frame(string Id, float Time, JsonElement Data);

    internal static bool IsRootTrack(string? key) =>
        TransportSocket.TryActorTrackKey(key, out _) && key!.EndsWith(":root", StringComparison.Ordinal);

    internal static bool SupportsTrack(string? key, bool root, bool animation) =>
        root && IsRootTrack(key) || animation && AnimationKeyframeDelta.IsAnimationTrack(key);

    internal static bool TryCreateTrack(string key, JsonElement before, JsonElement after, out JsonElement patch) =>
        AnimationKeyframeDelta.IsAnimationTrack(key)
            ? AnimationKeyframeDelta.TryCreate(before, after, out patch)
            : TryCreate(before, after, out patch);

    internal static bool TryApplyTrack(string key, JsonElement baseline, JsonElement patch, out JsonElement full) =>
        key == CameraKeyframeDelta.Key ? CameraKeyframeDelta.TryApply(baseline, patch, out full) :
        AnimationKeyframeDelta.IsAnimationTrack(key)
            ? AnimationKeyframeDelta.TryApply(baseline, patch, out full)
            : TryApply(baseline, patch, out full);

    internal static bool TryCreate(JsonElement before, JsonElement after, out JsonElement patch)
    {
        patch = default;
        if (!TryReadTrack(before, out var previous, out float oldDuration) ||
            !TryReadTrack(after, out var next, out float newDuration)) return false;
        var removed = previous.Keys.Where(id => !next.ContainsKey(id)).ToArray();
        var changed = next.Values.Where(frame => !previous.TryGetValue(frame.Id, out var old) ||
            !JsonElement.DeepEquals(frame.Data, old.Data)).Select(frame => frame.Data).ToArray();
        if (removed.Length + changed.Length is 0 or > MaxEdits) return false;
        var delta = new TimelineKeyframeDelta(changed, removed, oldDuration == newDuration ? null : newDuration);
        if (!delta.TryMerge(before, previous, out var merged) || !JsonElement.DeepEquals(merged, after))
            return false;
        var encoded = TransportSocket.PayloadElement(delta);
        if (TransportSocket.RawPayloadBytes(encoded) > MaxPatchBytes) return false;
        patch = encoded;
        return true;
    }

    internal static bool TryApply(JsonElement baseline, JsonElement patch, out JsonElement full)
    {
        full = default;
        if (patch.ValueKind != JsonValueKind.Object || TransportSocket.RawPayloadBytes(patch) > MaxPatchBytes)
            return false;
        try
        {
            if (!TryUnpack(ref baseline, MaxDocumentBytes)) return false;
            var delta = patch.Deserialize<TimelineKeyframeDelta>(Web);
            return delta != null && TryReadTrack(baseline, out var frames, out _) && delta.TryMerge(baseline, frames, out full);
        }
        catch (JsonException) { return false; }
    }

    private bool TryMerge(JsonElement baseline, Dictionary<string, Frame> frames, out JsonElement output)
    {
        output = default;
        if (Set == null || Remove == null || Set.Length + Remove.Length is 0 or > MaxEdits ||
            Duration is { } duration && (!float.IsFinite(duration) || duration < 0)) return false;
        if (!ApplyFrames(frames, Set, Remove)) return false;
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var property in baseline.EnumerateObject())
            {
                if (property.NameEquals("Keyframes"))
                {
                    writer.WriteStartArray("Keyframes");
                    foreach (var frame in frames.Values.OrderBy(value => value.Time)) frame.Data.WriteTo(writer);
                    writer.WriteEndArray();
                }
                else if (property.NameEquals("Duration") && Duration is { } end) writer.WriteNumber("Duration", end);
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        if (bytes.WrittenCount > MaxDocumentBytes) return false;
        using var merged = JsonDocument.Parse(bytes.WrittenMemory);
        output = merged.RootElement.Clone();
        return true;
    }

    internal static bool TryUnpack(ref JsonElement baseline, int maximum)
    {
        if (TimelineTrackEnvelope.IsPacked(baseline))
        {
            if (TimelineTrackEnvelope.Read(baseline) is not { } packed || packed.Bytes > maximum) return false;
            var raw = TimelineTrackEnvelope.Decompress(packed.Data, packed.Bytes, packed.Hash);
            if (raw == null) return false;
            using var document = JsonDocument.Parse(raw);
            baseline = document.RootElement.Clone();
        }
        return baseline.ValueKind == JsonValueKind.Object && TransportSocket.RawPayloadBytes(baseline) <= maximum;
    }

    internal static string? ReadFrameId(JsonElement item) => TryReadFrame(item, out var frame) ? frame.Id : null;

    internal static bool TryCompareFrames(JsonElement before, JsonElement after, out JsonElement[] changed, out string[] removed)
    {
        changed = [];
        removed = [];
        if (!TryIndex(before, out var previous) || !TryIndex(after, out var next)) return false;
        removed = previous.Keys.Where(id => !next.ContainsKey(id)).ToArray();
        changed = next.Values.Where(frame => !previous.TryGetValue(frame.Id, out var old) ||
            !JsonElement.DeepEquals(frame.Data, old.Data)).Select(frame => frame.Data).ToArray();
        return changed.Length + removed.Length <= MaxEdits;
    }

    internal static bool TryMergeFrames(JsonElement baseline, JsonElement[] set, string[] remove, out JsonElement output)
    {
        output = default;
        if (!TryIndex(baseline, out var frames) || !ApplyFrames(frames, set, remove)) return false;
        output = TransportSocket.PayloadElement(frames.Values.OrderBy(frame => frame.Time).Select(frame => frame.Data));
        return true;
    }

    private static bool ApplyFrames(Dictionary<string, Frame> frames, JsonElement[] set, string[] remove)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in remove)
            if (!ValidId(id) || !touched.Add(id) || !frames.Remove(id)) return false;
        foreach (var item in set)
        {
            if (!TryReadFrame(item, out var frame) || !touched.Add(frame.Id)) return false;
            frames[frame.Id] = frame;
        }
        return true;
    }

    private static bool TryReadTrack(JsonElement track, out Dictionary<string, Frame> frames, out float duration)
    {
        frames = new(StringComparer.Ordinal);
        duration = 0;
        if (track.ValueKind != JsonValueKind.Object || TransportSocket.RawPayloadBytes(track) > MaxDocumentBytes ||
            !track.TryGetProperty("Keyframes", out var keys) || keys.ValueKind != JsonValueKind.Array ||
            !track.TryGetProperty("Duration", out var end) || !TryTime(end, out duration))
            return false;
        return TryIndex(keys, out frames);
    }

    private static bool TryIndex(JsonElement keys, out Dictionary<string, Frame> frames)
    {
        frames = new(StringComparer.Ordinal);
        if (keys.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in keys.EnumerateArray())
            if (!TryReadFrame(item, out var frame) || !frames.TryAdd(frame.Id, frame))
                return false;
        return true;
    }

    private static bool TryReadFrame(JsonElement item, out Frame frame)
    {
        frame = default;
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("Id", out var key) || key.ValueKind != JsonValueKind.String ||
            key.GetString() is not { } id || !ValidId(id) ||
            !item.TryGetProperty("Time", out var time) || !TryTime(time, out float seconds))
            return false;
        frame = new(id, seconds, item);
        return true;
    }

    internal static bool TryTime(JsonElement cell, out float time)
    {
        time = 0;
        return cell.ValueKind == JsonValueKind.Number && cell.TryGetSingle(out time) && float.IsFinite(time) && time >= 0;
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } && !id.Any(char.IsControl);
}
