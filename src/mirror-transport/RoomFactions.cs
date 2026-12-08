using System.Collections.ObjectModel;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal enum RoomFaction : byte { Neutral, Team1, Team2, Team3, Team4 }
internal enum RoomRelation : byte { Neutral, Friendly, Hostile }

internal static class RoomFactions
{
    internal const string Key = "room:factions";
    internal static readonly IReadOnlyDictionary<Guid, RoomFaction> Default =
        new ReadOnlyDictionary<Guid, RoomFaction>(new Dictionary<Guid, RoomFaction>());

    internal static RoomFaction Of(IReadOnlyDictionary<Guid, RoomFaction> assignments, Guid member) =>
        assignments.GetValueOrDefault(member, RoomFaction.Team1);

    internal static RoomRelation Between(IReadOnlyDictionary<Guid, RoomFaction> assignments, Guid local, Guid remote)
    {
        var viewer = Of(assignments, local);
        var owner = Of(assignments, remote);
        return viewer == RoomFaction.Neutral || owner == RoomFaction.Neutral ? RoomRelation.Neutral :
            viewer == owner ? RoomRelation.Friendly : RoomRelation.Hostile;
    }

    internal static JsonElement Encode(IReadOnlyDictionary<Guid, RoomFaction> assignments) =>
        JsonSerializer.SerializeToElement(assignments);

    internal static bool TryRead(JsonElement payload, out IReadOnlyDictionary<Guid, RoomFaction> assignments)
    {
        assignments = Default;
        if (payload.ValueKind != JsonValueKind.Object || payload.GetPropertyCount() > 129) return false;

        var result = new Dictionary<Guid, RoomFaction>();
        foreach (var item in payload.EnumerateObject())
        {
            if (!Guid.TryParseExact(item.Name, "D", out var member) ||
                item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetByte(out byte team) ||
                team > (byte)RoomFaction.Team4 || !result.TryAdd(member, (RoomFaction)team)) return false;
        }
        assignments = new ReadOnlyDictionary<Guid, RoomFaction>(result);
        return true;
    }
}
