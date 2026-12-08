#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Aaa.MapAdditionalContent;
using Aaa.MapStageRebuild;
using LayerKey = Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey;

namespace TimelineRecorder.Game;

internal readonly record struct DutyLayerObservation(bool HasVariants, uint? Selection);

internal sealed class DutyLayerEvidence
{
    private readonly (uint Filter, HashSet<LayerKey> Layers)[] stages;
    private readonly HashSet<LayerKey> differing;

    internal DutyLayerEvidence(ColdStageLayoutProof.Catalog catalog, IEnumerable<uint> selected)
    {
        var keys = selected.ToHashSet();
        stages = catalog.Stages.Where(stage => keys.Contains(stage.Key))
            .Select(stage => (stage.Key, stage.Layers.Where(layer => layer.HasScenery).Select(layer => layer.Id).ToHashSet()))
            .ToArray();
        var perLayer = stages.SelectMany(stage => stage.Layers).GroupBy(layer => layer);
        differing = perLayer.Where(group => group.Count() != stages.Length).Select(group => group.Key).ToHashSet();
    }

    internal bool HasVariants => differing.Count != 0;
    internal IReadOnlySet<LayerKey> Differing => differing;

    internal bool SupportsTransition(uint from, uint to)
    {
        if (from == to) return false;
        var source = stages.SingleOrDefault(stage => stage.Filter == from).Layers;
        var target = stages.SingleOrDefault(stage => stage.Filter == to).Layers;
        return source != null && target != null && source.Any(differing.Contains) &&
            target.Any(differing.Contains) && !source.SetEquals(target);
    }

    internal static uint[] Candidates(IEnumerable<SceneAsset.Filter> filters, uint territory, uint content) =>
        filters.Where(item => item.Key != 0).GroupBy(item => item.Key)
            .Where(group => group.Count() == 1).Select(group => group.First())
            .Where(item => (item.Territory == territory || item.Territory == 0) &&
                (item.Content == content || item.Content == 0) && (item.Territory != 0 || item.Content != 0))
            .Select(item => item.Key).ToArray();

    internal DutyLayerObservation Identify(IReadOnlySet<LayerKey> active)
    {
        if (!HasVariants) return default;
        if (active.Count == 0) return new(true, null);
        uint? selection = null;
        foreach (var (filter, layers) in stages)
        {
            if (!active.All(layers.Contains) || layers.Count(differing.Contains) != active.Count) continue;
            if (selection.HasValue) return new(true, null);
            selection = filter;
        }
        return new(true, selection);
    }
}
