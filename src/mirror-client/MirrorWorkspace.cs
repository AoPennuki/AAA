using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public enum MirrorWorkspaceKind { Scene = 1, Actor = 2 }

public sealed record MirrorWorkspace(MirrorWorkspaceKind Kind, string Hash, ReadOnlyMemory<byte> Content);
public sealed record MirrorWorkspaceReceipt(MirrorWriteResult Write, string Hash, int ChunkCount);

internal sealed record WorkspaceManifest(int Version, MirrorWorkspaceKind Kind, string Hash, int ByteLength,
    int CompressedLength, int ChunkCount);

internal static class WorkspaceCodec
{
    internal const string Prefix = "workspace:";
    internal const string ManifestKey = Prefix + "manifest";
    internal const int ChunkBytes = 24 * 1024;
    internal const int MaxCompressedBytes = TimelineTrackEnvelope.MaxCompressedBytes;
    internal const int MaxDocumentBytes = TimelineTrackEnvelope.MaxDocumentBytes;

    internal static (WorkspaceManifest Manifest, byte[] Compressed) Encode(ReadOnlySpan<byte> content, MirrorWorkspaceKind kind)
    {
        if (content.Length is <= 0 or > MaxDocumentBytes)
            throw new ArgumentException("Workspace exceeds the uncompressed size limit.", nameof(content));
        if (!IsWorkspace(content, kind))
            throw new ArgumentException("Content does not match the requested AAA workspace format.", nameof(content));

        if (Compress(content, out int written) is not { } compressed)
            throw new ArgumentException("Workspace exceeds the compressed size limit.", nameof(content));

        var manifest = new WorkspaceManifest(1, kind, Convert.ToHexString(SHA256.HashData(content)),
            content.Length, written, Count(written));
        return (manifest, compressed);
    }

    internal static bool IsValid(WorkspaceManifest manifest) =>
        manifest.Version == 1 && manifest.Kind is MirrorWorkspaceKind.Scene or MirrorWorkspaceKind.Actor &&
        manifest.ByteLength is > 0 and <= MaxDocumentBytes &&
        manifest.CompressedLength is > 0 and <= MaxCompressedBytes &&
        manifest.ChunkCount == Count(manifest.CompressedLength) &&
        manifest.Hash is { Length: 64 } && manifest.Hash.All(Uri.IsHexDigit);

    internal static int Count(int bytes) => (bytes + ChunkBytes - 1) / ChunkBytes;

    internal static string ChunkKey(WorkspaceManifest manifest, int part) =>
        $"{Prefix}chunk:{manifest.Hash}:{part:D2}";

    internal static MirrorWorkspace? Decode(WorkspaceManifest manifest, byte[] compressed)
    {
        if (Decompress(compressed, manifest.ByteLength, manifest.Hash) is not { } document ||
            !IsWorkspace(document, manifest.Kind)) return null;
        return new MirrorWorkspace(manifest.Kind, manifest.Hash, document);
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

    internal static bool IsWorkspace(ReadOnlySpan<byte> document, MirrorWorkspaceKind kind)
    {
        if (document is [0xEF, 0xBB, 0xBF, ..]) document = document[3..];
        try
        {
            var json = new Utf8JsonReader(document, new JsonReaderOptions { MaxDepth = 64 });
            if (!json.Read()) return false;
            using var value = JsonDocument.ParseValue(ref json);
            var root = value.RootElement;
            if (json.Read() || root.ValueKind != JsonValueKind.Object) return false;
            return kind switch
            {
                MirrorWorkspaceKind.Scene => root.TryGetProperty("Actors", out var actors) &&
                    actors.ValueKind == JsonValueKind.Array && root.TryGetProperty("Version", out var version) &&
                    version.ValueKind == JsonValueKind.Number,
                MirrorWorkspaceKind.Actor => root.TryGetProperty("Format", out var format) &&
                    format.ValueKind == JsonValueKind.String && format.GetString() == "AAA.ActorProject" &&
                    root.TryGetProperty("Actor", out var actor) && actor.ValueKind == JsonValueKind.Object,
                _ => false
            };
        }
        catch (JsonException) { return false; }
    }
}
