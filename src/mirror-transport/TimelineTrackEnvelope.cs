using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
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
    internal static byte[]? Compress(ReadOnlySpan<byte> content, out int written)
    {
        byte[] compressed = new byte[MaxCompressedBytes];
        return BrotliEncoder.TryCompress(content, compressed, out written, quality: 5, window: 22) ? compressed : null;
    }

    internal static byte[]? Decompress(ReadOnlySpan<byte> compressed, int byteLength, string hash)
    {
        byte[] document = new byte[byteLength];
        var decoder = default(BrotliDecoder);
        try
        {
            if (decoder.Decompress(compressed, document, out int consumed, out int written) != OperationStatus.Done ||
                consumed != compressed.Length || written != document.Length)
                return null;
        }
        finally { decoder.Dispose(); }
        return Convert.ToHexString(SHA256.HashData(document)) == hash ? document : null;
    }

}
