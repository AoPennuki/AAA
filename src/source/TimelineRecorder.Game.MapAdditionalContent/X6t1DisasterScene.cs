#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Aaa.MapAdditionalContent;

internal static class X6t1DisasterScene
{
    internal const string Resource = "bg/ex5/01_xkt_x6/twn/x6t1/level/x6t1.lvb";
    internal const uint CityFilter = 276487;
    internal const uint SceneFilter = 280670;
    internal const uint NativeAftermathRoot = 10399297;

    internal sealed record AuthoredPlacement(InstanceKey Key, int Type, string Resource, SceneAsset.Placement Transform);
    internal sealed record Layer(string Resource, uint Id, ushort Key, uint Group, string Name, int Roots,
        AuthoredPlacement[] Placements, IReadOnlyDictionary<int, int> OtherTypes);
    internal sealed record Manifest(Layer[] Additional, Layer[] CityOnly, Layer[] Shared, AuthoredPlacement AftermathOverlay);

    internal static Manifest Read(Func<string, byte[]> readFile)
    {
        var scene = new SceneAsset(readFile(Resource));
        var filters = scene.Filters();
        if (!filters.Any(filter => filter is { Key: CityFilter, Territory: 1186, Content: 0 }) ||
            !filters.Any(filter => filter is { Key: SceneFilter, Territory: 1213, Content: 0 }))
            throw new InvalidDataException("Installed Solution Nine filter records changed.");

        var groups = scene.GroupPaths().Where(path => path.EndsWith(".lgb", StringComparison.OrdinalIgnoreCase));
        var candidates = groups.SelectMany(path => new SceneAsset(readFile(path), readRenderPlacements: true)
                .GroupLayers().Select(layer => (Path: path, Layer: layer)))
            .Where(item => item.Layer.Instances.Length > 0 &&
                (item.Layer.Includes(CityFilter) || item.Layer.Includes(SceneFilter))).ToArray();

        var additional = candidates.Where(item => !item.Layer.Includes(CityFilter)).Select(Describe).ToArray();
        var cityOnly = candidates.Where(item => !item.Layer.Includes(SceneFilter)).Select(Describe).ToArray();
        var shared = candidates.Where(item => item.Layer.Includes(CityFilter) && item.Layer.Includes(SceneFilter))
            .Select(Describe).ToArray();
        if (additional.Length == 0 || cityOnly.Length == 0 || shared.Length == 0)
            throw new InvalidDataException("The native Solution Nine stages have no readable layer comparison.");

        var existing = cityOnly.Concat(shared).SelectMany(layer => layer.Placements).Single(entry =>
            entry.Key.Instance == NativeAftermathRoot && entry.Type == 6 &&
            entry.Resource.EndsWith("/sgbg_x6t1_q1_qic00.sgb", StringComparison.OrdinalIgnoreCase));
        if (!additional.SelectMany(layer => layer.Placements).Any(entry => entry.Type == 1) ||
            !additional.SelectMany(layer => layer.Placements).Any(entry => entry.Type == 4))
            throw new InvalidDataException("Missing the authored building or VFX data for the second Solution Nine filter.");

        return new(additional, cityOnly, shared, existing);
    }

    private static Layer Describe((string Path, SceneAsset.Layer Layer) source)
    {
        var (path, layer) = source;
        var authored = new List<AuthoredPlacement>();
        var other = new SortedDictionary<int, int>();
        foreach (var instance in layer.Instances)
        {
            string? resource = instance.RenderPath ?? instance.Prefab;
            string? extension = instance.Type switch { 1 => ".mdl", 4 => ".avfx", 6 => ".sgb", _ => null };
            if (extension == null || resource == null ||
                !resource.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
                resource.Contains("..", StringComparison.Ordinal))
            {
                other[instance.Type] = other.GetValueOrDefault(instance.Type) + 1;
                continue;
            }
            authored.Add(new(new(path, layer.Group, layer.FileId, instance.Key), instance.Type,
                resource, instance.Transform));
        }
        if (authored.Select(entry => entry.Key).Distinct().Count() != authored.Count)
            throw new InvalidDataException($"Duplicate placements in {layer.Name}.");
        return new(path, layer.FileId, layer.Key, layer.Group, layer.Name, layer.Instances.Length, authored.ToArray(), other);
    }
}

