using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal sealed record TimelineTrackEnvelope(int Bytes, int CompressedBytes, string Hash, byte[] Data)
{
    internal const int MaxCompressedBytes = 256 * 1024;
    internal const int MaxDocumentBytes = 8 * 1024 * 1024;
    internal const string Property = "$aaaTrack";

    internal static bool IsPacked(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(Property, out _);

    internal static TimelineTrackEnvelope? Read(JsonElement payload)
    {
        if (!IsPacked(payload) || !payload.TryGetProperty(Property, out var body) || body.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            var item = body.Deserialize<TimelineTrackEnvelope>();
            return item is { Bytes: > 0 and <= MaxDocumentBytes, CompressedBytes: > 0 and <= MaxCompressedBytes,
                Hash: { Length: 64 }, Data: not null } && item.Data.Length == item.CompressedBytes &&
                item.Hash.All(Uri.IsHexDigit) ? item : null;
        }
        catch (JsonException) { return null; }
    }
}
