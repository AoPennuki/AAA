using System.Text;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

namespace AaaP2p;

internal sealed record ActorPacketState(JsonElement Profile, JsonElement Frame);
internal sealed record ActorPacketPatch(JsonElement? Profile, Dictionary<string, JsonElement> Fields);

internal static class ActorPacketPort
{
    private static readonly string[] Channels = ["root", "animation", "effects", "poseMode", "pose", "poseOffsets", "ikTargets"];
    private static readonly JsonElement Null = JsonSerializer.SerializeToElement<object?>(null);

    internal static ActorPacketState Encode(MirrorActorProfile profile, MirrorActorFrame frame) =>
        new(MirrorActorPackets.Profile(profile), MirrorActorPackets.Frame(frame, profile));

    internal static ActorPacketPatch? Difference(ActorPacketState? previous, ActorPacketState next)
    {
        bool newProfile = previous == null || !JsonElement.DeepEquals(previous.Profile, next.Profile);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (string key in Channels)
        {
            bool present = next.Frame.TryGetProperty(key, out var current);
            if (newProfile)
            {
                if (present) fields.Add(key, current);
            }
            else if (previous!.Frame.TryGetProperty(key, out var old) != present ||
                present && !JsonElement.DeepEquals(old, current))
                fields.Add(key, present ? current : Null);
        }
        return newProfile || fields.Count > 0 ? new(newProfile ? next.Profile : null, fields) : null;
    }

    internal static ActorPacketState Apply(Guid actor, ActorPacketState? previous, ActorPacketPatch patch)
    {
        if (patch.Fields == null || patch.Fields.Count > Channels.Length ||
            patch.Fields.Keys.Any(key => !Channels.Contains(key, StringComparer.Ordinal)) ||
            patch.Profile == null && previous == null)
            throw new JsonException("Invalid actor patch.");

        var profile = MirrorActorPackets.ReadProfile(patch.Profile ?? previous!.Profile);
        if (profile.RoleId != actor) throw new JsonException("A profile cannot replace the source actor identity.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["roleId"] = JsonSerializer.SerializeToElement(actor) };
        // A rig or appearance replacement carries a fresh frame. Retaining a
        // previous packed bone frame here could attach its IDs to the new rig.
        if (patch.Profile == null && previous != null)
            foreach (var item in previous.Frame.EnumerateObject())
                fields[item.Name] = item.Value;
        foreach (var (name, value) in patch.Fields)
        {
            if (value.ValueKind == JsonValueKind.Null) fields.Remove(name);
            else fields[name] = value;
        }
        var frame = MirrorActorPackets.ReadFrame(JsonSerializer.SerializeToElement(fields), profile);
        var state = Encode(profile, frame);
        if (Encoding.UTF8.GetByteCount(state.Profile.GetRawText()) + Encoding.UTF8.GetByteCount(state.Frame.GetRawText()) >
            RoomPacketWire.ActorStateBytes) throw new JsonException("Actor state exceeds the room's per-actor limit.");
        return state;
    }
}
