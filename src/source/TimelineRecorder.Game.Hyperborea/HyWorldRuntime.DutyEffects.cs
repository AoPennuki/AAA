#nullable enable
using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    private readonly record struct DutyOwnedList(nint Layout, nint Director, nint List);
    private sealed record DutyEffectLease(DutyOwnedList Owner, Guid Visit, HyDutyEffectReplay Replay,
        IReadOnlyDictionary<(int Slot, ushort State), ushort> Timelines);
    private DutyEffectLease? dutyEffectLease;
    private bool restoreRoomDutyEffects;

    internal void ApplyRoomDutyEffects(string? localLayout, AaaHostDutyEffects? incoming)
    {
        if (incoming == null || incoming.Effects.Group == 0 || localLayout == null ||
            !new MirrorDutyLayout(RoomAreaView?.Territory ?? 0, incoming.Effects.Content).Matches(localLayout, incoming.Layout))
        {
            restoreRoomDutyEffects = dutyEffectLease != null;
            RestoreRoomDutyEffects();
            return;
        }
        if (!CanControlActor || origin == null || destination is not { InstanceContent: not 0 } map ||
            ReadDutyContentId(map.Id) != incoming.Effects.Content ||
            !ReadOwnedDutyEffects(incoming.Effects.Content, out var owner, out var baseline)) return;
        if (dutyEffectLease is { } previous)
        {
            if (previous.Owner != owner || !previous.Replay.Matches(baseline!)) dutyEffectLease = null;
            else if (previous.Visit != incoming.Effects.Visit)
            {
                RestoreRoomDutyEffects();
                if (dutyEffectLease != null || !ReadOwnedDutyEffects(incoming.Effects.Content, out owner, out baseline)) return;
            }
        }
        var snapshot = incoming.Effects;
        var lease = dutyEffectLease ?? new(owner, snapshot.Visit, new(baseline!), KnownDutyTimelines(map));
        if (!lease.Replay.Matches(snapshot)) return;
        dutyEffectLease = lease;
        restoreRoomDutyEffects = false;
        lease.Replay.Advance(baseline!, snapshot, lease.Timelines,
            (slot, state, timeline) => ApplyOwnedDutyEffect(owner, baseline!, slot, state, timeline));
    }

    private static Dictionary<(int Slot, ushort State), ushort> KnownDutyTimelines(HyMap map)
    {
        var timelines = new Dictionary<(int, ushort), ushort>();
        var conflicting = new HashSet<(int, ushort)>();
        foreach (var phase in map.Phases)
        {
            if (phase.MapEffects.Length > AaaDutyEffects.Capacity) continue;
            foreach (string entry in phase.MapEffects)
            {
                string[] fields = entry.Split('/');
                if (fields.Length != 3 || !byte.TryParse(fields[0], out byte slot) || slot >= AaaDutyEffects.Capacity ||
                    !ushort.TryParse(fields[1], out ushort state) || !ushort.TryParse(fields[2], out ushort timeline)) continue;
                var key = ((int)slot, state);
                if (timeline == 0) timeline = state;
                if (timelines.TryGetValue(key, out ushort previous) && previous != timeline) conflicting.Add(key);
                else timelines[key] = timeline;
            }
        }
        foreach (var key in conflicting) timelines.Remove(key);
        return timelines;
    }

    private bool ReadOwnedDutyEffects(ushort content, out DutyOwnedList owner, out AaaDutyEffects? baseline)
    {
        owner = default;
        baseline = null;
        if (!CanControlActor || origin is not { } saved || destination is not { InstanceContent: not 0 } map || map.Phases.Length == 0 ||
            ReadDutyContentId(map.Id) != content ||
            ContentDirector.MemberFunctionPointers.ApplyMapEffect == null || BlockReason(entering: false) != null ||
            !IsOriginalPlayer(saved))
            return false;
        var layout = ActiveLayout();
        var active = ReadLayout();
        // Default HY travel does not start a ContentDirector. If the game has
        // not initialized one for this layout, there is nothing owned to replay.
        if (!OwnsLayoutTerritory(active, map) || active.ContentCondition != content ||
            GameMain.Instance()->CurrentContentFinderConditionId != content) return false;
        var director = NativeDutyEffects.ReadDirector((nint)layout);
        if (director == null || director->MapEffects == null) return false;
        baseline = NativeDutyEffects.Read(director->MapEffects, content, Guid.Empty);
        owner = new((nint)layout, (nint)director, (nint)director->MapEffects);
        return baseline != null;
    }

    private bool ApplyOwnedDutyEffect(DutyOwnedList owner, AaaDutyEffects knownList, int slot,
        ushort state, ushort timeline)
    {
        if (!HasSceneIsolation || ContentDirector.MemberFunctionPointers.ApplyMapEffect == null) return false;
        var director = NativeDutyEffects.ReadDirector(owner.Layout);
        if (!StillOwnsSlot(director, owner, knownList, slot)) return false;
        director->ApplyMapEffect((uint)slot, state, timeline);
        director = NativeDutyEffects.ReadDirector(owner.Layout);
        return StillOwnsSlot(director, owner, knownList, slot) && director->MapEffects->Items[slot].State == state;
    }

    private static bool StillOwnsSlot(ContentDirector* director, DutyOwnedList owner, AaaDutyEffects known, int slot) =>
        (nint)director == owner.Director && director != null && (nint)director->MapEffects == owner.List &&
        director->MapEffects->ContentDirectorManagedSGRowId == known.Group &&
        director->MapEffects->ItemCount == known.LayoutIds.Length &&
        director->MapEffects->Items[slot].LayoutId == known.LayoutIds[slot];

    private void RestoreRoomDutyEffects()
    {
        if (dutyEffectLease is not { } lease) { restoreRoomDutyEffects = false; return; }
        if (!ReadOwnedDutyEffects(lease.Replay.Content, out var owner, out var current)) return;
        if (lease.Owner == owner && lease.Replay.Matches(current!) &&
            !lease.Replay.Restore(current!, (slot, state, timeline) => ApplyOwnedDutyEffect(owner, current!, slot, state, timeline)))
            log.Warning("AAA could not read back one or more restored map mechanism states.");
        dutyEffectLease = null;
        restoreRoomDutyEffects = false;
    }
}
