#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Aaa.MapAdditionalContent;

namespace Aaa.MapStageRebuild;

internal static class ColdStageLayoutProof
{
    internal readonly record struct LayerKey(ushort Group, ushort Key);
    internal readonly record struct ModelRoot(byte Type, uint InstanceId);
    internal readonly record struct StageRoot(byte Type, uint InstanceId)
    {
        internal static bool IsStageContent(int type) => type is 3 or 4 or 6 or 83;
    }
    internal sealed record Layer(LayerKey Id, string Name, ModelRoot[] ModelRoots)
    {
        public StageRoot[] StageContent { get; init; } = [];
        public bool Filtered { get; init; }
        public bool HasScenery => ModelRoots.Length != 0 || StageContent.Length != 0;
    }
    internal sealed record Profile(string Resource, uint From, uint To, Layer[] Common, Layer[] Outgoing, Layer[] Incoming);
    internal sealed record LoadedLayer(LayerKey Id, HashSet<ModelRoot> ActiveModelRoots)
    {
        public HashSet<StageRoot> ActiveStageContent { get; init; } = [];
        public Dictionary<(uint Key, byte Type, uint Id, uint SubId), (int Total, int Active)> Colliders { get; init; } = [];
    }
    internal sealed record Capture(string Resource, long Generation, uint Filter, LoadedLayer[] Layers);
    internal enum Result { WrongResource, SameGeneration, WrongFilter, IncompleteBaseline, CommonLayerMissing, CommonModelLost, OldLayerRetained, TargetLayerMissing, ModelNotObserved, StageContentNotObserved, OriginModelLost, CollisionChanged, Confirmed, WrongScene, NativeSelectorMismatch, MissingTransition }

    internal sealed record Stage(uint Key, uint Territory, uint Content, Layer[] Layers);
    internal sealed record Catalog(string Resource, Stage[] Stages)
    {
        internal IReadOnlySet<uint> ProbeGroupRoots { get; } = Stages.SelectMany(stage => stage.Layers)
            .Where(layer => layer.Filtered).SelectMany(layer => layer.StageContent)
            .Where(root => root.Type == 6).Select(root => root.InstanceId).ToHashSet();

        internal uint[] Choices(uint original, uint territory, uint content)
        {
            var selectable = new List<uint>();
            foreach (var stage in Stages)
            {
                if (stage.Key == original)
                {
                    selectable.Add(original);
                    continue;
                }
                if ((stage.Territory != 0 && stage.Territory != territory) ||
                    (stage.Content != 0 && stage.Content != content) ||
                    Between(original, stage.Key) == null)
                    continue;
                // Several filters can offer the same scenery. Each listed phase must be
                // reachable from every other listed phase, using the same rule as dispatch.
                if (!selectable.Any(key => Between(key, stage.Key) == null))
                    selectable.Add(stage.Key);
            }
            return selectable.Count > 1 ? selectable.ToArray() : [];
        }

        internal Profile? Between(uint from, uint to, bool returningToOrigin = false)
        {
            if (from == to) return null;
            var source = Stages.FirstOrDefault(stage => stage.Key == from)?.Layers;
            var target = Stages.FirstOrDefault(stage => stage.Key == to)?.Layers;
            if (source is not { Length: > 0 } || target is not { Length: > 0 }) return null;
            var targetIds = target.Select(layer => layer.Id).ToHashSet();
            var common = source.Where(layer => targetIds.Contains(layer.Id)).ToArray();
            var sourceIds = source.Select(layer => layer.Id).ToHashSet();
            var outgoing = source.Where(layer => !targetIds.Contains(layer.Id)).ToArray();
            var incoming = target.Where(layer => !sourceIds.Contains(layer.Id)).ToArray();
            return incoming.Any(layer => layer.HasScenery) || outgoing.Any(layer => layer.HasScenery) ||
                returningToOrigin && (incoming.Length != 0 || outgoing.Length != 0)
                ? new(Resource, from, to, common, outgoing, incoming) : null;
        }
    }

    internal static Profile Read(string resource, uint from, uint to, Func<string, byte[]> read, bool returningToOrigin = false)
    {
        if (from == 0 || to == 0 || from == to) throw new InvalidDataException("Two distinct explicit filter keys are required.");
        return ReadCatalog(resource, read).Between(from, to, returningToOrigin)
            ?? throw new InvalidDataException("This filter pair does not provide identifiable scene content.");
    }

    internal static Catalog ReadCatalog(string resource, Func<string, byte[]> read)
    {
        var lvb = new SceneAsset(read(resource));
        var filters = lvb.Filters().Where(filter => filter.Key != 0).GroupBy(filter => filter.Key)
            .Where(group => group.Count() == 1).Select(group => group.Single());

        var layers = lvb.GroupPaths().Where(path => path.EndsWith(".lgb", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(path => new SceneAsset(read(path)).GroupLayers())
            .Where(layer => layer.Ordinary && layer.Instances.Length != 0).ToArray();
        if (layers.Any(layer => layer.Rule > 2 || layer.Group > ushort.MaxValue))
            throw new InvalidDataException("Unrecognized ordinary layer rule or group.");

        var models = new Dictionary<(string Path, int Depth), bool>();
        var roots = layers.ToDictionary(layer => layer, layer => layer.Instances.Where(instance => instance.Type == 1 ||
            (layer.Rule != 0 && instance is { Type: 6, Prefab: { } prefab } && HasPrefabModel(prefab, 0, read, models)))
            .Select(instance => new ModelRoot((byte)instance.Type, instance.Key)).Distinct().ToArray());
        var stages = filters.Select(filter => (Filter: filter, Layers: Select(layers, roots, filter.Key)))
            .Where(stage => stage.Layers != null)
            .Select(stage => new Stage(stage.Filter.Key, stage.Filter.Territory, stage.Filter.Content, stage.Layers!)).ToArray();
        return new(resource, stages);
    }

    private static bool HasPrefabModel(string path, int depth, Func<string, byte[]> read,
        Dictionary<(string Path, int Depth), bool> models)
    {
        if (depth >= 4 || !path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) || path.Contains("..", StringComparison.Ordinal)) return false;
        var key = (path.ToLowerInvariant(), depth);
        if (models.TryGetValue(key, out bool cached)) return cached;
        bool hasModel = false;
        try
        {
            var asset = new SceneAsset(read(path), readRenderPlacements: true);
            hasModel = asset.PrefabLayers().Where(layer => layer.Ordinary)
                .SelectMany(layer => layer.Instances)
                .Any(instance => instance is { Type: 1, RenderPath: { } model } &&
                    model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
                    instance is { Type: 6, Prefab: { } nested } && HasPrefabModel(nested, depth + 1, read, models));
        }
        catch (IOException) { }
        catch (InvalidDataException) { }
        catch (ArgumentOutOfRangeException) { }
        catch (IndexOutOfRangeException) { }
        catch (OverflowException) { }
        models[key] = hasModel;
        return hasModel;
    }

    private static Layer[]? Select(SceneAsset.Layer[] layers, Dictionary<SceneAsset.Layer, ModelRoot[]> roots, uint filter)
    {
        var admitted = layers.Where(layer => layer.Includes(filter)).ToArray();
        if (admitted.Select(layer => layer.Key).Distinct().Count() != admitted.Length)
            return null;
        return admitted.Select(layer => new Layer(new((ushort)layer.Group, layer.Key), layer.Name, roots[layer])
        {
            Filtered = layer.Rule != 0,
            StageContent = layer.Instances.Where(instance => StageRoot.IsStageContent(instance.Type))
                .Select(instance => new StageRoot((byte)instance.Type, instance.Key)).Distinct().ToArray()
        }).ToArray();
    }

    internal static Result Compare(Profile profile, Capture before, Capture after, Capture? origin = null)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(profile.Resource, before.Resource) ||
            !StringComparer.OrdinalIgnoreCase.Equals(profile.Resource, after.Resource)) return Result.WrongResource;
        if (before.Generation >= after.Generation) return Result.SameGeneration;
        if (before.Filter != profile.From || after.Filter != profile.To) return Result.WrongFilter;

        var newLayers = after.Layers.ToDictionary(layer => layer.Id);
        if (profile.Common.Any(layer => !newLayers.ContainsKey(layer.Id))) return Result.CommonLayerMissing;
        if (profile.Outgoing.Any(layer => newLayers.ContainsKey(layer.Id))) return Result.OldLayerRetained;
        if (profile.Incoming.Any(layer => !newLayers.ContainsKey(layer.Id))) return Result.TargetLayerMissing;

        // A return can also be recovery from a partially built preview. Compare the new layout
        // to the saved native layout, even when the preview failed to load its own layers.
        if (origin != null)
        {
            if (origin.Generation > before.Generation) return Result.IncompleteBaseline;
            return CompareOriginal(profile.Resource, profile.To, profile.Common.Concat(profile.Incoming), after, origin);
        }

        var oldLayers = before.Layers.ToDictionary(layer => layer.Id);
        if (profile.Common.Concat(profile.Outgoing).Any(layer => !oldLayers.ContainsKey(layer.Id)) ||
            profile.Incoming.Any(layer => oldLayers.ContainsKey(layer.Id))) return Result.IncompleteBaseline;
        foreach (var layer in profile.Common)
        {
            var beforeLayer = oldLayers[layer.Id];
            var afterLayer = newLayers[layer.Id];
            if (layer.ModelRoots.Any(beforeLayer.ActiveModelRoots.Contains) && !beforeLayer.ActiveModelRoots.Overlaps(afterLayer.ActiveModelRoots))
                return Result.CommonModelLost;
            if (!CollidersMatch(beforeLayer, afterLayer)) return Result.CollisionChanged;
        }
        if (profile.Incoming.Any(layer => layer.ModelRoots.Length != 0))
            return profile.Incoming.Any(layer => layer.ModelRoots.Any(newLayers[layer.Id].ActiveModelRoots.Contains))
                ? Result.Confirmed : Result.ModelNotObserved;
        if (profile.Incoming.Any(layer => layer.StageContent.Length != 0))
            return profile.Incoming.Any(layer => layer.StageContent.Any(newLayers[layer.Id].ActiveStageContent.Contains))
                ? Result.Confirmed : Result.StageContentNotObserved;
        // A subtractive phase must remove its authored scenery and preserve the common layers.
        return profile.Outgoing.Any(layer => layer.ModelRoots.Any(oldLayers[layer.Id].ActiveModelRoots.Contains) ||
            layer.StageContent.Any(oldLayers[layer.Id].ActiveStageContent.Contains))
            ? Result.Confirmed : Result.IncompleteBaseline;
    }

    private static Result CompareOriginal(string resource, uint filter, IEnumerable<Layer> layers,
        Capture after, Capture origin)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(resource, origin.Resource) ||
            !StringComparer.OrdinalIgnoreCase.Equals(resource, after.Resource)) return Result.WrongResource;
        if (origin.Filter != filter || after.Filter != filter) return Result.WrongFilter;
        var originalLayers = origin.Layers.ToDictionary(layer => layer.Id);
        var restoredLayers = after.Layers.ToDictionary(layer => layer.Id);
        foreach (var layer in layers)
        {
            if (!originalLayers.TryGetValue(layer.Id, out var original)) return Result.IncompleteBaseline;
            if (!restoredLayers.TryGetValue(layer.Id, out var restored)) return Result.TargetLayerMissing;
            if (!CollidersMatch(original, restored)) return Result.CollisionChanged;
            if (layer.ModelRoots.Any(original.ActiveModelRoots.Contains) &&
                !layer.ModelRoots.Any(root => original.ActiveModelRoots.Contains(root) && restored.ActiveModelRoots.Contains(root)))
                return Result.OriginModelLost;
            if (layer.StageContent.Any(original.ActiveStageContent.Contains) &&
                !layer.StageContent.Any(root => original.ActiveStageContent.Contains(root) && restored.ActiveStageContent.Contains(root)))
                return Result.StageContentNotObserved;
        }
        return Result.Confirmed;
    }

    private static bool CollidersMatch(LoadedLayer original, LoadedLayer current) =>
        original.Colliders.All(pair => current.Colliders.TryGetValue(pair.Key, out var state) && state == pair.Value);
}
