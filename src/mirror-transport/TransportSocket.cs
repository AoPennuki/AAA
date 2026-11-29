using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class TransportSocket
{
    internal const int Version = 3;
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
        key is "timeline:camera" or "timeline:world" or "timeline:director" || TryActorTrackKey(key, out _);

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

    internal static bool ValidActorRoles(string[]? roles) =>
        roles is { Length: <= 16 } && roles.All(role => TryActorKey(role, out _)) &&
        roles.Distinct(StringComparer.Ordinal).Count() == roles.Length;

    internal static async Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellation, bool largeTracks = false,
        Func<bool>? canContinue = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        bool fragmented = bytes.Length > MaxBytes;
        if (fragmented && (!largeTracks || bytes.Length > MaxTrackBytes || !IsLargeTrack(message)))
            throw new JsonException("Outbound message exceeds limit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(fragmented ? 15 : 5));
        if (!fragmented)
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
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
    }

    internal static async Task<T?> ReceiveAsync<T>(WebSocket socket, CancellationToken cancellation,
        bool largeTracks = false) where T : class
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
                    var message = JsonSerializer.Deserialize<T>(bytes.AsSpan(0, used), Json)
                        ?? throw new JsonException("Expected an object.");
                    if (used > MaxBytes && !IsLargeTrack(message)) throw new JsonException("Inbound message exceeds limit.");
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
