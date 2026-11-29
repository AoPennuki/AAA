#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Aaa.MapAdditionalContent;

internal readonly record struct LoadedScene(string Resource, long Generation, uint NativeFilter);
internal readonly record struct InstanceKey(string Lgb, uint Group, uint Layer, uint Instance);

internal sealed record PlacementEntry(InstanceKey Key, string Prefab, SceneAsset.Placement Transform);
internal sealed record AdditionalPhase(string Resource, uint FromFilter, uint Filter, PlacementEntry[] Entries,
    bool RestoresNativeOverlay = false);

internal enum AssetState { Missing, Hidden, Visible, Unknown }
internal enum LoadState { Waiting, Ready, Failed }

// Backend methods execute on the scene thread. Prepare must keep new content hidden.
// Failed Prepare or Publish must leave their pre-call state intact. A failed Restore
// retains ownership so the loader can retry cleanup without starting another batch.
internal interface IAdditiveScene
{
    LoadedScene? Current { get; }
    AssetState Observe(LoadedScene scene, InstanceKey key);
    bool TryPrepareHidden(LoadedScene scene, PlacementEntry entry);
    LoadState PreparedState(LoadedScene scene, InstanceKey key);
    bool TryPublish(LoadedScene scene, IReadOnlyList<InstanceKey> prepared, IReadOnlyList<InstanceKey> reveal);

    // Restore only owned objects and visibility changes. If the scene has expired, this
    // must use backend ownership bookkeeping and must never dereference old layout pointers.
    bool TryRestore(LoadedScene scene, IReadOnlyList<InstanceKey> owned, IReadOnlyList<InstanceKey> revealed);
}

internal sealed class AdditionalContentLoader(IAdditiveScene backend, TimeProvider clock)
{
    private static readonly TimeSpan PrepareTimeout = TimeSpan.FromSeconds(10);

    private sealed record Batch(LoadedScene Scene, long StartedAt, List<InstanceKey> Owned, List<InstanceKey> ToReveal)
    {
        internal bool Published { get; set; }
        internal bool Restoring { get; set; }
    }

    private Batch? batch;
    internal bool HasBatch => batch != null;

    internal LoadState Begin(LoadedScene expected, AdditionalPhase phase)
    {
        if (backend.Current != expected || batch != null || expected.Generation <= 0 ||
            expected.NativeFilter == 0 || expected.NativeFilter != phase.FromFilter || phase.Filter == 0 ||
            (phase.Filter == expected.NativeFilter) != phase.RestoresNativeOverlay ||
            !string.Equals(expected.Resource, phase.Resource, StringComparison.OrdinalIgnoreCase) ||
            phase.Entries.Length == 0 ||
            phase.Entries.Select(entry => entry.Key).Distinct().Count() != phase.Entries.Length)
            return LoadState.Failed;

        var observed = phase.Entries.Select(entry => (Entry: entry, State: backend.Observe(expected, entry.Key))).ToArray();
        if (observed.Any(item => item.State == AssetState.Unknown))
            return LoadState.Failed;

        batch = new(expected, clock.GetTimestamp(), [], []);
        foreach (var (entry, state) in observed)
        {
            if (backend.Current != expected)
                return Abort();
            if (state == AssetState.Hidden)
                batch.ToReveal.Add(entry.Key);
            if (state != AssetState.Missing)
                continue;
            if (!backend.TryPrepareHidden(expected, entry))
                return Abort();
            batch.Owned.Add(entry.Key);
        }

        return Advance();
    }

    internal LoadState Advance()
    {
        if (batch == null)
            return LoadState.Failed;
        if (batch.Restoring || backend.Current != batch.Scene)
            return Abort();
        if (batch.Published)
            return LoadState.Ready;

        var states = batch.Owned.Select(key => backend.PreparedState(batch.Scene, key)).ToArray();
        if (states.Contains(LoadState.Failed))
            return Abort();
        if (states.Contains(LoadState.Waiting))
            return clock.GetElapsedTime(batch.StartedAt) >= PrepareTimeout ? Abort() : LoadState.Waiting;
        if (backend.Current != batch.Scene ||
            !backend.TryPublish(batch.Scene, batch.Owned, batch.ToReveal))
            return Abort();

        batch.Published = true;
        return LoadState.Ready;
    }

    internal bool Restore()
    {
        if (batch == null)
            return true;
        batch.Restoring = true;
        if (!backend.TryRestore(batch.Scene, batch.Owned, batch.Published ? batch.ToReveal : []))
            return false;
        batch = null;
        return true;
    }

    private LoadState Abort()
    {
        Restore();
        return LoadState.Failed;
    }
}

