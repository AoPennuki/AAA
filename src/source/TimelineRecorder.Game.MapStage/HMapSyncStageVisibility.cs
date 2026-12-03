// SPDX-License-Identifier: AGPL-3.0-only
// Instance visibility and held-state lifecycle adapted from HMapSync, World/LayoutInstanceVisibility.cs
// and Services/ZoneLoadService.cs at f62459344c41597ffbf7a7abc8124e595ad4bc84.
// Modified 2026-11-27 to track exact per-channel originals and validate rollback.

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Aaa.MapStageP1;

internal readonly record struct StageInstanceKey(ushort Layer, ushort Group, uint Root, uint RootSubId,
    uint Instance, uint SubId, byte Type);
internal readonly record struct StageInstanceValue(bool Visible, Vector4? Color, bool? Collision)
{
    internal bool Renders => Visible && (Color is not { } color || color != Vector4.Zero);
    internal StageInstanceValue Hidden(bool collision) => this with
    {
        Visible = Color.HasValue ? Visible : false,
        Color = Color.HasValue ? Vector4.Zero : null,
        Collision = collision && Collision.HasValue ? false : Collision
    };

    // A channel modified by the game while held is no longer owned by this preview.
    internal static StageInstanceValue Restore(StageInstanceValue live, StageInstanceValue original, StageInstanceValue applied) => new(
        live.Visible == applied.Visible ? original.Visible : live.Visible,
        live.Color == applied.Color ? original.Color : live.Color,
        live.Collision == applied.Collision ? original.Collision : live.Collision);
}

internal readonly record struct StageInstance(StageInstanceKey Key, string Asset, int HideState, nint Instance,
    nint Graphics, nint Resource, nint Collider, StageInstanceValue Value)
{
    private bool SameInstance(StageInstance other) => Key == other.Key && Instance == other.Instance &&
        StringComparer.OrdinalIgnoreCase.Equals(Asset, other.Asset);

    internal bool SameRender(StageInstance other) => SameInstance(other) &&
        Graphics == other.Graphics && Resource == other.Resource;
    internal bool SameCollision(StageInstance other) => SameInstance(other) && Collider == other.Collider;
    internal bool SameObject(StageInstance other) => SameRender(other) && SameCollision(other);
}

internal sealed record StageInstanceFrame(SceneIdentity Identity, BuiltInStage? Stage, bool Complete, bool CollisionReady,
    IReadOnlyList<string> LayerResources, IReadOnlyDictionary<StageInstanceKey, StageInstance> Instances);
internal readonly record struct StageInstanceWrite(StageInstance Expected, StageInstanceValue Value);

internal interface IStageInstanceEngine
{
    StageInstanceFrame? Read();
    // The implementation revalidates live handles and rolls back partially completed writes.
    bool TryApply(StageInstanceFrame expected, IReadOnlyList<StageInstanceWrite> changes, out bool rolledBack);
}

internal sealed class HMapSyncStageVisibility(IStageInstanceEngine engine)
{
    private sealed record Override(StageInstance Original, StageInstanceValue Applied, StageInstanceValue? Alternate = null)
    {
        internal bool CollisionUnavailable(StageInstance live) => Original.SameCollision(live) &&
            !live.Value.Collision.HasValue && Original.Value.Collision != Applied.Collision;

        internal StageInstanceValue Restore(StageInstance live)
        {
            bool render = Original.SameRender(live);
            bool collision = Original.SameCollision(live);
            var applied = Applied;
            if (Alternate is { } alternate)
            {
                if (live.Value.Visible == alternate.Visible) applied = applied with { Visible = alternate.Visible };
                if (live.Value.Color == alternate.Color) applied = applied with { Color = alternate.Color };
                if (live.Value.Collision == alternate.Collision) applied = applied with { Collision = alternate.Collision };
            }
            var original = Original.Value;
            return StageInstanceValue.Restore(live.Value, new(
                render ? original.Visible : live.Value.Visible,
                render ? original.Color : live.Value.Color,
                collision ? original.Collision : live.Value.Collision), applied);
        }
    }
    private readonly Dictionary<StageInstanceKey, Override> held = [];
    private SceneIdentity? owner;
    private bool faulted;

    internal int Selected { get; private set; } = -1;
    internal bool Collision { get; private set; }
    internal bool HasOverride => held.Count > 0;
    internal bool Faulted => faulted;

    internal bool HasOriginalScenery(StageInstanceFrame frame, int state) =>
        frame.Complete && !faulted && frame.Instances.Values.Any(part => part.HideState == state &&
            (held.TryGetValue(part.Key, out var previous) ? previous.Restore(part) : part.Value).Renders);

    internal StageInstanceFrame? Capture()
    {
        var frame = engine.Read();
        // Generation identifies the native layout. GPose can change without replacing it.
        if (frame is { } current && owner is { } previous &&
            (current.Identity.Generation != previous.Generation || current.Identity.LoadedLvb != previous.LoadedLvb))
            Release();
        return frame;
    }

    internal SelectionResult Select(StageInstanceFrame? frame, int phase, bool collision)
    {
        if (faulted) return SelectionResult.NativeRejected;
        if (frame is not { Complete: true, Stage: { } stage } || phase < 0 ||
            phase >= stage.Choices.Count || (collision && !frame.CollisionReady))
            return SelectionResult.UnverifiedOrNotLoaded;

        var writes = new List<StageInstanceWrite>();
        var next = held.Where(pair => !frame.Instances.ContainsKey(pair.Key)).ToDictionary();
        bool visibleChosen = stage.Choices[phase].VisibleState < 0;
        bool unavailable = false;
        foreach (var part in frame.Instances.Values)
        {
            var original = part.Value;
            if (held.TryGetValue(part.Key, out var previous))
            {
                unavailable |= previous.CollisionUnavailable(part);
                original = previous.Restore(part);
            }
            if (part.HideState == stage.Choices[phase].VisibleState && original.Renders) visibleChosen = true;

            var desired = part.HideState == phase ? original.Hidden(collision) : original;
            if (desired != original) next.Add(part.Key, new(part with { Value = original }, desired));
            if (desired != part.Value) writes.Add(new(part, desired));
        }
        if (unavailable || !visibleChosen) return SelectionResult.UnverifiedOrNotLoaded;
        if (!TryWrite(frame, writes)) return SelectionResult.NativeRejected;

        held.Clear();
        foreach (var item in next) held.Add(item.Key, item.Value);
        owner = frame.Identity;
        Selected = phase;
        Collision = collision;
        return writes.Count == 0 ? SelectionResult.Observed : SelectionResult.Requested;
    }

    internal bool FollowGame()
    {
        if (held.Count == 0)
        {
            Release();
            return true;
        }
        var frame = Capture();
        if (held.Count == 0) return true;
        // Different entries may be temporarily unavailable during streaming. Restore the entries
        // that can be identified now, and keep pending originals until the layout actually leaves.
        if (frame == null) return false;
        var writes = new List<StageInstanceWrite>();
        var restored = new List<StageInstanceKey>();
        foreach (var (key, previous) in held)
        {
            if (!frame.Instances.TryGetValue(key, out var part)) continue;
            if (previous.CollisionUnavailable(part)) continue;
            var desired = previous.Restore(part);
            if (desired != part.Value) writes.Add(new(part, desired));
            restored.Add(key);
        }
        if (!TryWrite(frame, writes)) return false;
        foreach (var key in restored) held.Remove(key);
        if (held.Count != 0) return false;
        Release();
        return true;
    }

    private bool TryWrite(StageInstanceFrame frame, IReadOnlyList<StageInstanceWrite> writes)
    {
        if (writes.Count == 0 || engine.TryApply(frame, writes, out bool rolledBack)) return true;
        if (!rolledBack)
        {
            faulted = true;
            owner = frame.Identity;
            foreach (var write in writes)
            {
                if (held.TryGetValue(write.Expected.Key, out var previous))
                {
                    var original = previous.Restore(write.Expected);
                    held[write.Expected.Key] = new(write.Expected with { Value = original }, write.Value, write.Expected.Value);
                }
                else held[write.Expected.Key] = new(write.Expected, write.Value);
            }
        }
        return false;
    }

    private void Release()
    {
        held.Clear();
        owner = null;
        Selected = -1;
        Collision = false;
        faulted = false;
    }
}
