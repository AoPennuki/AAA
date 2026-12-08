using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class TransportSocket
{
    internal const int Version = 3;
    internal const int MaxProjectRecords = 512;
    internal const int MaxProjectEntryBytes = 48 * 1024;
    internal const int MaxVersionedKeys = 1024;
    internal const int MaxJournalRecords = 256;
    internal const int StandardActorRecords = 192;
    internal const int ExtendedDutyActorRecords = 48;
    internal const int MaxActorRecords = StandardActorRecords + ExtendedDutyActorRecords;
    internal const string ActorTrackPrefix = "timeline:actor:";
    private const int MaxBytes = 64 * 1024;
    private const int MaxTrackBytes = 384 * 1024;
    private const int FragmentBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 24,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static int PayloadBytes(JsonElement value) => value.ValueKind == JsonValueKind.Undefined
        ? 0 : SerializePayload(value).Length;

    internal static JsonElement PayloadElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    internal static int RawPayloadBytes(JsonElement value) => JsonMarshal.GetRawUtf8Value(value).Length;

    internal static byte[] SerializePayload(JsonElement value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    internal static bool IsPairCode(string? code)
    {
        if (code is null || code.Length != 16) return false;
        foreach (char character in code)
            if (!Uri.IsHexDigit(character)) return false;
        return true;
    }

    internal static bool TryActorKey(string? key, out Guid role) =>
        Guid.TryParseExact(key, "N", out role) && role != Guid.Empty && key == role.ToString("N");

    internal static bool IsActorTrackKey(string? key) => key?.StartsWith(ActorTrackPrefix, StringComparison.Ordinal) == true;

    internal static bool IsTimelineKey(string? key) =>
        key is "timeline:camera" or "timeline:world" or "timeline:director" || TryActorTrackKey(key, out _) || IsSceneObjectTrack(key);

    // Kind 7 is the editor-only parent of a user-created placement group.
    internal static bool IsAssemblyContainer(string? key, JsonElement data) =>
        key?.StartsWith("object:live-", StringComparison.Ordinal) == true && data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("Entry", out var entry) && entry.ValueKind == JsonValueKind.Object &&
        entry.TryGetProperty("Kind", out var kind) && kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out int value) && value == 7;

    internal static bool ValidPlacementName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);

    internal static bool TryPlacementKey(string? key, out Guid placement)
    {
        placement = default;
        return key is { Length: 44 } && key.StartsWith("object:live-", StringComparison.Ordinal) &&
            TryActorKey(key[12..], out placement);
    }

    internal static bool IsSceneObjectTrack(string? key) => key is { Length: 43 } &&
        key.StartsWith("live:", StringComparison.Ordinal) && key.EndsWith(":track", StringComparison.Ordinal) &&
        Guid.TryParseExact(key.AsSpan(5, 32), "N", out var id) && id != Guid.Empty;

    internal static bool TryActorTrackKey(string? key, out string role)
    {
        role = "";
        int start = ActorTrackPrefix.Length;
        if (!IsActorTrackKey(key) || key!.Length <= start + 32 ||
            key[(start + 32)..] is not (":root" or ":animation"))
            return false;
        string candidate = key.Substring(start, 32);
        if (!TryActorKey(candidate, out _)) return false;
        role = candidate;
        return true;
    }

    internal static bool ValidActorRoles(string[]? roles, int capacity = StandardActorRecords) =>
        roles is not null && roles.Length <= capacity && roles.All(role => TryActorKey(role, out _)) &&
        roles.Distinct(StringComparer.Ordinal).Count() == roles.Length;

    internal static async Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellation, bool largeTracks = false,
        Func<bool>? canContinue = null, WireTraffic? traffic = null)
    {
        long encodingStarted = traffic == null ? 0 : Stopwatch.GetTimestamp();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        long encoding = traffic == null ? 0 : Stopwatch.GetTimestamp() - encodingStarted;
        bool fragmented = bytes.Length > MaxBytes;
        if (fragmented && (!largeTracks || bytes.Length > MaxTrackBytes || !IsLargeTrack(message)))
            throw new JsonException("Outbound message exceeds limit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(fragmented ? 15 : 5));
        if (!fragmented)
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            traffic?.Sent(bytes.Length, encoding);
            return;
        }
        for (int offset = 0; offset < bytes.Length; offset += FragmentBytes)
        {
            if (canContinue?.Invoke() == false)
            {
                // Closing the connection discards the unfinished message at the recipient.
                socket.Abort();
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            }
            int count = Math.Min(FragmentBytes, bytes.Length - offset);
            await socket.SendAsync(bytes.AsMemory(offset, count), WebSocketMessageType.Text,
                offset + count == bytes.Length, timeout.Token);
        }
        traffic?.Sent(bytes.Length, encoding);
    }

    internal static async Task<T?> ReceiveAsync<T>(WebSocket socket, CancellationToken cancellation,
        bool largeTracks = false, WireTraffic? traffic = null) where T : class
    {
        byte[] bytes = ArrayPool<byte>.Shared.Rent(MaxBytes);
        int capacity = MaxBytes;
        try
        {
            int used = 0;
            while (used < capacity)
            {
                var result = await socket.ReceiveAsync(bytes.AsMemory(used, capacity - used), cancellation);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Text) throw new JsonException("Expected a text message.");
                used += result.Count;
                if (result.EndOfMessage)
                {
                    long parseStarted = traffic == null ? 0 : Stopwatch.GetTimestamp();
                    var message = JsonSerializer.Deserialize<T>(bytes.AsSpan(0, used), Json)
                        ?? throw new JsonException("Expected an object.");
                    if (used > MaxBytes && !IsLargeTrack(message)) throw new JsonException("Inbound message exceeds limit.");
                    if (traffic != null) traffic.Received(used, Stopwatch.GetTimestamp() - parseStarted);
                    return message;
                }
                if (used == MaxBytes && capacity == MaxBytes && largeTracks)
                {
                    var expanded = ArrayPool<byte>.Shared.Rent(MaxTrackBytes);
                    bytes.AsSpan(0, used).CopyTo(expanded);
                    ArrayPool<byte>.Shared.Return(bytes);
                    bytes = expanded;
                    capacity = MaxTrackBytes;
                }
            }
            throw new JsonException("Inbound message exceeds limit.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static bool IsLargeTrack<T>(T message) => message switch
    {
        WriteMessage { Type: "project_upsert" or "actor_track_upsert" } write =>
            IsTimelineKey(write.Key) && TimelineTrackEnvelope.IsPacked(write.Payload),
        Delivery { Type: "project_upsert" or "follow_track" } delivery =>
            IsTimelineKey(delivery.Key) && TimelineTrackEnvelope.IsPacked(delivery.Payload),
        _ => false
    };
}
