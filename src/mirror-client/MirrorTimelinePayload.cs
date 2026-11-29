using System.Security.Cryptography;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public static class MirrorTimelinePayload
{
    private const int InlineBytes = 48 * 1024;

    public static JsonElement Pack(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || TimelineTrackEnvelope.IsPacked(payload))
            throw new ArgumentException("Expected an AAA timeline track object.", nameof(payload));
        byte[] raw = TransportSocket.SerializePayload(payload);
        if (raw.Length <= InlineBytes) return payload;
        if (raw.Length > TimelineTrackEnvelope.MaxDocumentBytes || WorkspaceCodec.Compress(raw, out int written) is not { } compressed)
            throw new ArgumentException("Timeline track exceeds the transfer size limits.", nameof(payload));
        var envelope = new TimelineTrackEnvelope(raw.Length, written, Convert.ToHexString(SHA256.HashData(raw)), compressed[..written]);
        return JsonSerializer.SerializeToElement(new Dictionary<string, TimelineTrackEnvelope> { [TimelineTrackEnvelope.Property] = envelope });
    }

    public static JsonElement Unpack(JsonElement payload)
    {
        if (!TimelineTrackEnvelope.IsPacked(payload)) return payload;
        var envelope = TimelineTrackEnvelope.Read(payload) ?? throw new InvalidDataException("Invalid timeline track envelope.");
        byte[] document = WorkspaceCodec.Decompress(envelope.Data, envelope.Bytes, envelope.Hash) ??
            throw new InvalidDataException("Timeline track data failed length or hash verification.");
        using var json = JsonDocument.Parse(document, new JsonDocumentOptions { MaxDepth = 64 });
        return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() :
            throw new InvalidDataException("Expected a decoded timeline track object.");
    }
}
