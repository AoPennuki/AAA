using System;
using System.Collections.Generic;

namespace TimelineRecorder.Mirror.V3;

// Server-side area-of-interest index for the sightseeing rooms. Positions live on the
// server so guests can be filtered without relying on any client-side proxy.
//
// Enter:  a player inside EnterRadius receives the full actor snapshot and spawns the unit.
// Leave:  a player beyond LeaveRadius loses the detailed subscription and releases the unit.
// Between the two radii the current state is kept, which prevents spawn/despawn flicker.
public sealed class AoiGrid(float enterRadius = AoiPolicy.EnterRadius, float leaveRadius = AoiPolicy.LeaveRadius,
    float cellSize = AoiPolicy.CellSize)
{
    private readonly Dictionary<long, HashSet<Guid>> cells = new();
    private readonly Dictionary<Guid, Entry> entries = new();

    private sealed class Entry
    {
        public Guid Member;
        public float X, Z;
        public long Cell;
        public bool Placed;
        public bool InRange;
        public readonly HashSet<Guid> Interested = new();
    }

    public int Count => entries.Count;
    public bool Contains(Guid member) => entries.ContainsKey(member);

    public void Remove(Guid member)
    {
        if (!entries.Remove(member, out var entry)) return;
        if (cells.TryGetValue(entry.Cell, out var bucket))
        {
            bucket.Remove(member);
            if (bucket.Count == 0) cells.Remove(entry.Cell);
        }
        foreach (var other in entries.Values) other.Interested.Remove(member);
    }

    public void Update(Guid member, float x, float z)
    {
        if (!entries.TryGetValue(member, out var entry))
        {
            entry = new Entry { Member = member };
            entries[member] = entry;
        }
        entry.X = x;
        entry.Z = z;
        long cell = CellOf(x, z);
        if (!entry.Placed || cell != entry.Cell)
        {
            if (entry.Placed && cells.TryGetValue(entry.Cell, out var previous)) previous.Remove(member);
            if (!cells.TryGetValue(cell, out var bucket)) cells[cell] = bucket = new HashSet<Guid>();
            bucket.Add(member);
            entry.Cell = cell;
            entry.Placed = true;
        }
        RecomputeInterest(entry);
        // A move also changes what the nearby members should hold for this one.
        foreach (var neighbourCell in NearbyCells(entry.X, entry.Z))
            if (cells.TryGetValue(neighbourCell, out var bucket))
                foreach (var other in bucket)
                    if (other != member && entries.TryGetValue(other, out var candidate))
                        RecomputeInterest(candidate);
    }

    // Members whose unit the given member should currently hold, sorted for stable output.
    public IReadOnlyList<Guid> InterestOf(Guid member)
    {
        if (!entries.TryGetValue(member, out var entry)) return Array.Empty<Guid>();
        var result = new List<Guid>(entry.Interested);
        result.Sort();
        return result;
    }

    // Members that should hold a unit for this member (the reverse direction).
    public IReadOnlyList<Guid> ObserversOf(Guid member)
    {
        var result = new List<Guid>();
        foreach (var other in entries.Values)
            if (other.Interested.Contains(member)) result.Add(other.Member);
        result.Sort();
        return result;
    }

    private void RecomputeInterest(Entry entry)
    {
        var candidates = new HashSet<Guid>();
        foreach (var cell in NearbyCells(entry.X, entry.Z))
            if (cells.TryGetValue(cell, out var bucket))
                foreach (var member in bucket)
                    if (member != entry.Member) candidates.Add(member);

        var keep = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            if (!entries.TryGetValue(candidate, out var other)) continue;
            float distance = Distance(entry.X, entry.Z, other.X, other.Z);
            bool wasInterested = entry.Interested.Contains(candidate);
            if (distance <= enterRadius || (wasInterested && distance <= leaveRadius))
                keep.Add(candidate);
        }
        entry.Interested.Clear();
        foreach (var kept in keep) entry.Interested.Add(kept);
    }

    public AoiTier TierFor(Guid member, Guid other)
    {
        if (!entries.TryGetValue(member, out var a) || !entries.TryGetValue(other, out var b)) return AoiTier.None;
        return AoiPolicy.TierFor(Distance(a.X, a.Z, b.X, b.Z));
    }

    private IEnumerable<long> NearbyCells(float x, float z)
    {
        long minX = CellCoord(x - leaveRadius), maxX = CellCoord(x + leaveRadius);
        long minZ = CellCoord(z - leaveRadius), maxZ = CellCoord(z + leaveRadius);
        for (long cx = minX; cx <= maxX; cx++)
            for (long cz = minZ; cz <= maxZ; cz++)
                yield return Combine(cx, cz);
    }

    private long CellOf(float x, float z) => Combine(CellCoord(x), CellCoord(z));
    private long CellCoord(float value) => (long)MathF.Floor(value / cellSize);
    private static long Combine(long x, long z) => (x << 32) ^ (z & 0xFFFFFFFFL);

    private static float Distance(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx, dz = az - bz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}

public enum AoiTier { None = 0, Far = 1, Mid = 2, Near = 3 }

public static class AoiPolicy
{
    // Distances are world units (metres).
    public const float EnterRadius = 100f;
    public const float LeaveRadius = 125f;
    public const float NearRadius = 40f;
    public const float MidRadius = 80f;
    public const float CellSize = 64f;

    // Updates per second per tier; appearance changes stay event driven.
    public const int NearHz = 30;
    public const int MidHz = 10;
    public const int FarHz = 4;

    public static AoiTier TierFor(float distance) => distance switch
    {
        <= NearRadius => AoiTier.Near,
        <= MidRadius => AoiTier.Mid,
        <= LeaveRadius => AoiTier.Far,
        _ => AoiTier.None,
    };

    public static int RateFor(AoiTier tier) => tier switch
    {
        AoiTier.Near => NearHz,
        AoiTier.Mid => MidHz,
        AoiTier.Far => FarHz,
        _ => 0,
    };

    // Minimum interval between state updates for a tier.
    public static TimeSpan IntervalFor(AoiTier tier) =>
        tier == AoiTier.None ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1.0 / RateFor(tier));
}
