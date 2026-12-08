#nullable enable
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    private readonly HashSet<long> hostileRoomActors = [];

    // Only the verified remote carrier update consumes these local generations.
    internal void SetHostileRoomActors(IEnumerable<long> generations)
    {
        hostileRoomActors.Clear();
        hostileRoomActors.UnionWith(generations);
    }

    private static void UpdateRoomHostility(Entry entry, Character* actor, bool hostile)
    {
        if (hostile)
        {
            if (!entry.RoomHostilityApplied) entry.OriginalHostility = actor->CharacterData.IsHostile;
            if (!actor->CharacterData.IsHostile) actor->CharacterData.IsHostile = true;
            entry.RoomHostilityApplied = true;
        }
        else if (entry.RoomHostilityApplied)
        {
            actor->CharacterData.IsHostile = entry.OriginalHostility;
            entry.RoomHostilityApplied = false;
        }
    }
}
