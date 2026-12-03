using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Mirror.V3;

public enum RoomDirectorOperation { Play = 1, Pause, Stop, Seek }

public sealed record RoomDirectorCommand(
    [property: JsonRequired] RoomDirectorOperation Operation,
    [property: JsonRequired] string ProjectSha256,
    [property: JsonRequired] string Layout,
    [property: JsonRequired] float PositionSeconds,
    [property: JsonRequired] bool Playing)
{
    internal bool IsValid =>
        ProjectSha256 is { Length: 64 } digest && digest.All(Uri.IsHexDigit) &&
        Layout is { Length: > 0 and <= 240 } && !Layout.Any(char.IsControl) &&
        float.IsFinite(PositionSeconds) && PositionSeconds is >= 0 and <= 86400 &&
        (Operation switch
        {
            RoomDirectorOperation.Play => Playing,
            RoomDirectorOperation.Pause or RoomDirectorOperation.Stop => !Playing,
            RoomDirectorOperation.Seek => true,
            _ => false
        });
}

internal sealed record RoomDirectorSchedule(
    [property: JsonRequired] RoomDirectorCommand Command,
    [property: JsonRequired] long ApplyAtRelayMs)
{
    internal const string Key = "director:transport";
    internal const string WriteType = "director_transport";
    internal const int LeadMilliseconds = 450;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static RoomDirectorCommand? ReadCommand(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var command = value.Deserialize<RoomDirectorCommand>(Web);
            return command?.IsValid == true ? command : null;
        }
        catch (JsonException) { return null; }
    }

    internal static RoomDirectorSchedule? ReadSchedule(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var schedule = value.Deserialize<RoomDirectorSchedule>(Web);
            return schedule is { ApplyAtRelayMs: > 0, Command.IsValid: true } ? schedule : null;
        }
        catch (JsonException) { return null; }
    }

    internal float PositionAt(double relayMs) => Command.PositionSeconds + (Command.Playing
        ? (float)(Math.Max(0, relayMs - ApplyAtRelayMs) / 1000)
        : 0);
}

internal static class RoomDirectorActorClaim
{
    internal static bool Matches(JsonElement frame, string fingerprint, (long Start, long Current) window, out int slot)
    {
        slot = 0;
        // A baseline inherited on controller handoff has no live source clock.
        return frame.TryGetProperty("sampleTimeMs", out var sample) && sample.ValueKind == JsonValueKind.Number &&
            frame.TryGetProperty("effects", out var effects) && effects.ValueKind == JsonValueKind.Object &&
            effects.TryGetProperty("DirectorActor", out var claim) && claim.ValueKind == JsonValueKind.Object &&
            claim.TryGetProperty("ProjectSha256", out var project) && project.ValueKind == JsonValueKind.String &&
            string.Equals(project.GetString(), fingerprint, StringComparison.OrdinalIgnoreCase) &&
            claim.TryGetProperty("TransportRevision", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.TryGetInt64(out long generation) && generation >= window.Start && generation <= window.Current &&
            claim.TryGetProperty("Slot", out var actorSlot) && actorSlot.ValueKind == JsonValueKind.Number &&
            actorSlot.TryGetInt32(out slot) && slot > 0;
    }
}
