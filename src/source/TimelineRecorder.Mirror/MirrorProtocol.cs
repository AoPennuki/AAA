#nullable enable

using System;
using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TimelineRecorder.Mirror;

internal sealed record MirrorHello(int Version, string? Code = null);
internal readonly record struct MirrorVector([property: JsonRequired] float X, [property: JsonRequired] float Y,
    [property: JsonRequired] float Z);
internal readonly record struct MirrorRotation([property: JsonRequired] float X, [property: JsonRequired] float Y,
    [property: JsonRequired] float Z, [property: JsonRequired] float W);
internal readonly record struct MirrorAnimation([property: JsonRequired] uint Slot, [property: JsonRequired] ushort Id,
    [property: JsonRequired] float Speed);
internal readonly record struct MirrorWeapons([property: JsonRequired] bool MainHidden, [property: JsonRequired] bool OffHidden,
    [property: JsonRequired] bool PropHidden, [property: JsonRequired] bool GlobalHidden);

internal sealed record MirrorActorEffects([property: JsonRequired] bool Visible, MirrorVector? Wetness,
    float? Opacity, float? Size, MirrorVector? MainHandSize, MirrorVector? OffHandSize, MirrorWeapons? Weapons)
{
    internal bool IsValid() => ValidVector(Wetness, 10) && ValidScalar(Opacity, 3) &&
        ValidScalar(Size, 100) && Size is not 0 && ValidVector(MainHandSize, 100) && ValidVector(OffHandSize, 100);

    private static bool ValidVector(MirrorVector? value, float max) =>
        value is not { } v || ValidScalar(v.X, max) && ValidScalar(v.Y, max) && ValidScalar(v.Z, max);

    private static bool ValidScalar(float? value, float max) =>
        value is not { } n || float.IsFinite(n) && n >= 0 && n <= max;
}

internal sealed record MirrorFrame([property: JsonRequired] long Sequence, [property: JsonRequired] uint Territory,
    [property: JsonRequired] MirrorVector Position, [property: JsonRequired] float Yaw,
    MirrorRotation? Rotation, [property: JsonRequired] MirrorAnimation[] Animation, MirrorActorEffects? Effects = null)
{
    internal bool IsValid()
    {
        if (Sequence <= 0 || Territory == 0 || !Within(Position.X, 100_000) ||
            !Within(Position.Y, 100_000) || !Within(Position.Z, 100_000) || !Within(Yaw, 7) ||
            Animation is null || Animation.Length != 14 || Effects is { } effects && !effects.IsValid()) return false;

        if (Rotation is { } q)
        {
            float squaredLength = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (!float.IsFinite(squaredLength) || squaredLength < 0.9f || squaredLength > 1.1f) return false;
        }

        for (int i = 0; i < Animation.Length; i++)
        {
            var slot = Animation[i];
            if (slot.Slot != (uint)i || !float.IsFinite(slot.Speed) || slot.Speed < 0 || slot.Speed > 8)
                return false;
        }
        return true;
    }

    private static bool Within(float value, float magnitude) => float.IsFinite(value) && System.Math.Abs(value) <= magnitude;
}

internal static class MirrorProtocol
{
    internal const int Version = 2;
    private const int MaxBytes = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    internal static bool IsCode(string? code)
    {
        if (code is null || code.Length != 16) return false;
        foreach (char character in code)
            if (!System.Uri.IsHexDigit(character)) return false;
        return true;
    }

    internal static Task SendAsync<T>(WebSocket socket, T value, CancellationToken cancellation) =>
        socket.SendAsync(new System.ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value, Json)),
            WebSocketMessageType.Text, true, cancellation);

    internal static async Task<T?> ReceiveAsync<T>(WebSocket socket, CancellationToken cancellation) where T : class
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
        try
        {
            int used = 0;
            while (used < MaxBytes)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(used, MaxBytes - used), cancellation);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Text) throw new JsonException("Expected a text message.");
                used += result.Count;
                if (result.EndOfMessage)
                    return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, used), Json)
                        ?? throw new JsonException("Empty message.");
            }
            throw new JsonException("Message exceeds the size limit.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
