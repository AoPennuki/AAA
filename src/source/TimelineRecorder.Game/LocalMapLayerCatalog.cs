#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game;

internal static class LocalMapLayerCatalog
{
    internal enum Status { NoTerritory, NoBackground, NoKnownResources, ReadFailed, Ready }

    internal sealed record Layer(uint Id, string Name, int InstanceCount,
        ushort FestivalId, ushort FestivalPhase, string LayerSetLabel);
    internal sealed record Resource(string Path, IReadOnlyList<Layer> Layers);
    internal sealed record Snapshot(uint Territory, string Background, Status State, IReadOnlyList<Resource> Resources);
    internal enum FestivalStatus { AssetOnly, Loaded, Pending, Active }
    internal sealed record FestivalAsset(string Resource, Layer Layer);
    internal sealed record FestivalStyle(LoadedMapLayers.Festival Festival, FestivalStatus Status,
        IReadOnlyList<FestivalAsset> Assets, int Loaded, int Active);

    internal static FestivalStyle[] FindFestivalStyles(LoadedMapLayers.Snapshot layout, Snapshot? catalog)
    {
        var sameLayout = catalog != null && catalog.Territory == layout.Scene.Territory &&
            StringComparer.OrdinalIgnoreCase.Equals(catalog.Background, layout.Resource);
        var resources = layout.LayerResources.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assets = (sameLayout ? catalog!.Resources : []).Where(resource => resources.Contains(resource.Path))
            .SelectMany(resource => resource.Layers.Where(layer => layer.FestivalId != 0)
                .Select(layer => new FestivalAsset(resource.Path, layer)))
            .ToLookup(asset => new LoadedMapLayers.Festival(asset.Layer.FestivalId, asset.Layer.FestivalPhase));
        var loaded = layout.Layers.Where(layer => layer.Festival != 0)
            .ToLookup(layer => new LoadedMapLayers.Festival(layer.Festival, layer.Phase));

        return assets.Select(items => items.Key).Union(loaded.Select(items => items.Key))
            .OrderBy(key => key.Id).ThenBy(key => key.Phase).Select(key =>
            {
                var status = layout.LayoutFestivals.Active.Contains(key) ? FestivalStatus.Active :
                    layout.LayoutFestivals.Pending.Contains(key) ? FestivalStatus.Pending :
                    loaded.Contains(key) ? FestivalStatus.Loaded : FestivalStatus.AssetOnly;
                return new FestivalStyle(key, status, assets[key].ToArray(),
                    loaded[key].Sum(layer => layer.Instances), loaded[key].Sum(layer => layer.Active));
            }).ToArray();
    }

    internal static async Task<Snapshot> ReadAsync(GameDataProvider data, uint territory, CancellationToken cancellation)
    {
        if (territory == 0) return new(territory, "", Status.NoTerritory, []);
        string background = "";
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!data.GetExcelSheet<TerritoryType>().TryGetRow(territory, out var row))
                return new(territory, "", Status.NoBackground, []);
            background = row.Bg.ToString();
            int slash = background.LastIndexOf('/');
            if (slash <= 0 || !background.Contains("/level/", StringComparison.Ordinal) ||
                background.Contains("..", StringComparison.Ordinal) || background.Contains('\\'))
                return new(territory, background, Status.NoBackground, []);

            string directory = "bg/" + background[..(slash + 1)];
            return await ReadResourcesAsync(data, territory, background,
                new[] { directory + "bg.lgb", directory + "planmap.lgb" }, cancellation).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            return new(territory, background, Status.ReadFailed, []);
        }
    }

    internal static Task<Snapshot> ReadLoadedAsync(GameDataProvider data, LoadedMapLayers.Snapshot layout, CancellationToken cancellation) =>
        ReadResourcesAsync(data, layout.Scene.Territory, layout.Resource, layout.LayerResources, cancellation);

    private static async Task<Snapshot> ReadResourcesAsync(GameDataProvider data, uint territory, string background,
        IReadOnlyList<string> paths, CancellationToken cancellation)
    {
        var resources = new List<Resource>();
        bool failed = false;
        foreach (string path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!data.FileExists(path)) continue;
                var resource = await data.GetFileAsync<LgbFile>(path, cancellation).ConfigureAwait(false);
                if (resource?.Layers == null) { failed = true; continue; }
                var layers = new List<Layer>(resource.Layers.Length);
                foreach (var layer in resource.Layers)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var ids = layer.LayerSetReferences?.Select(item => item.LayerSetId) ?? [];
                    layers.Add(new(layer.LayerId, layer.Name ?? "", layer.InstanceObjectCount,
                        layer.FestivalID, layer.FestivalPhaseID, string.Join(", ", ids)));
                }
                if (layers.Count > 0) resources.Add(new(path, layers.AsReadOnly()));
            }
            catch (Exception) when (!cancellation.IsCancellationRequested) { failed = true; }
        }

        cancellation.ThrowIfCancellationRequested();
        return new(territory, background, failed ? Status.ReadFailed :
            resources.Count == 0 ? Status.NoKnownResources : Status.Ready, resources.AsReadOnly());
    }
}
