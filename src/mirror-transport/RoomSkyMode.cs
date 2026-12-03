using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class RoomSkyMode
{
    private const string Prefix = "world:sky:";

    internal static string Key(string layout) =>
        Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layout)));

    internal static bool IsKey(string? key) => key?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static bool TryRead(string key, JsonElement payload, out bool custom)
    {
        custom = false;
        if (payload.ValueKind != JsonValueKind.Object || payload.GetPropertyCount() != 2 ||
            !payload.TryGetProperty("layout", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 256 } layout || string.IsNullOrWhiteSpace(layout) || layout.Any(char.IsControl) ||
            !payload.TryGetProperty("custom", out var mode) || mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            key != Key(layout)) return false;
        custom = mode.GetBoolean();
        return true;
    }
}
