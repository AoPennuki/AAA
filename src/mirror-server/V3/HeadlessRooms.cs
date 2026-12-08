namespace ActorMirrorRelay.V3;

// Four permanent sightseeing rooms hosted without a game client. The room key is what
// clients join with; the pairing code path stays unchanged for normal rooms.
public sealed record HeadlessRoom(uint Territory, string Key, string DisplayName, int Capacity);

public static class HeadlessRooms
{
    public const int Capacity = 240;

    public static readonly HeadlessRoom[] All =
    [
        new(1347, "v7f1", "永夏岛 v7f1", Capacity),
        new(1349, "v7f3", "永夏岛 v7f3", Capacity),
        new(1353, "v7t1", "永夏岛 v7t1", Capacity),
        new(1352, "q7f2", "永夏岛 q7f2", Capacity),
    ];

    public static bool TryGet(string key, out HeadlessRoom room)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                room = candidate;
                return true;
            }
        }
        room = default!;
        return false;
    }
}
