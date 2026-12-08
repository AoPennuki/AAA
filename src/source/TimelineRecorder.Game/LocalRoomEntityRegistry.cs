#nullable enable
using System;
using System.Collections.Generic;

namespace TimelineRecorder.Game;

// Simulant 04e74fe, Core/Entity/EntityRegistry.cs (GPL-3.0-only).
// The framework thread owns this registry. The native observation must agree
// with both object tables before a caller reads, writes or reclaims a lease.
internal sealed class LocalRoomEntityRegistry
{
    internal readonly record struct Observation(nint Address, ulong ObjectId, uint EntityId, uint BaseId, byte Kind);
    internal readonly record struct Lease(long World, long Generation, ushort Slot);
    private sealed record Registration(Lease Lease, Observation Identity, bool Retiring = false);

    private readonly Dictionary<ushort, Registration> entries = [];
    private long world = 1;
    private long generation;

    internal Lease RegisterCreated(ushort slot, Observation observation)
    {
        if (observation.Address == 0) throw new ArgumentException("An observed object is required.", nameof(observation));
        var lease = new Lease(world, ++generation, slot);
        entries[slot] = new(lease, observation);
        return lease;
    }

    internal bool Matches(Lease lease, Observation? observed, bool cleanup = false) =>
        lease.World == world && entries.TryGetValue(lease.Slot, out var entry) &&
        entry.Lease == lease && (!entry.Retiring || cleanup) && observed == entry.Identity;

    internal void Retire(Lease lease)
    {
        if (entries.TryGetValue(lease.Slot, out var entry) && entry.Lease == lease)
            entries[lease.Slot] = entry with { Retiring = true };
    }

    internal void Forget(Lease lease)
    {
        if (entries.TryGetValue(lease.Slot, out var entry) && entry.Lease == lease)
            entries.Remove(lease.Slot);
    }

    internal void Reset()
    {
        ++world;
        entries.Clear();
    }
}
