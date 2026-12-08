#nullable enable
using System;
using System.Collections.Generic;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game;

internal sealed class HyDutyEffectReplay(AaaDutyEffects original)
{
    // Keep only slots for which the catalog provides an unambiguous inverse.
    private readonly Dictionary<int, (ushort Baseline, ushort UndoTimeline, ushort LastWritten)> owned = [];
    private readonly Dictionary<int, ushort> attempted = [];
    internal ushort Content => original.Content;

    internal bool Matches(AaaDutyEffects local) =>
        original.Content == local.Content && original.Group == local.Group &&
        original.LayoutIds.AsSpan().SequenceEqual(local.LayoutIds);

    internal void Advance(AaaDutyEffects local, AaaDutyEffects source,
        IReadOnlyDictionary<(int Slot, ushort State), ushort> timelines, Func<int, ushort, ushort, bool> apply)
    {
        if (!Matches(local) || !Matches(source)) return;
        for (int slot = 0; slot < local.LayoutIds.Length; slot++)
        {
            ushort state = source.States[slot], current = local.States[slot];
            if (local.LayoutIds[slot] == 0 || state == current ||
                attempted.TryGetValue(slot, out ushort last) && last == state ||
                !timelines.TryGetValue((slot, state), out ushort next) ||
                !timelines.TryGetValue((slot, current), out ushort inverse)) continue;
            if (owned.TryGetValue(slot, out var previous) && previous.LastWritten != current) owned.Remove(slot);
            attempted[slot] = state;
            if (!apply(slot, state, next)) continue;
            owned[slot] = owned.TryGetValue(slot, out previous)
                ? (previous.Baseline, previous.UndoTimeline, state)
                : (current, inverse, state);
        }
    }

    internal bool Restore(AaaDutyEffects current, Func<int, ushort, ushort, bool> apply)
    {
        if (!Matches(current)) return false;
        bool restored = true;
        foreach (var (slot, last) in owned)
            if (current.States[slot] == last.LastWritten && last.Baseline != last.LastWritten)
                restored &= apply(slot, last.Baseline, last.UndoTimeline);
        owned.Clear();
        attempted.Clear();
        return restored;
    }
}
