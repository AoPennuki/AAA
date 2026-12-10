#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources.Extra;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using TimelineRecorder.Timeline;
using LayoutTransform = Lumina.Data.Parsing.Common.Transformation;

namespace TimelineRecorder.Game;

internal sealed partial class WorldModelMapCatalog
{
    private const uint ArkRailLayer = 128974, ArkRailPlacement = 6613747;
    private const string ArkRailGroup = "bg/ex1/05_zon_z2/shared/for_bg/sgbg_z2r3_i2_gmc03.sgb";
    private const int ArkRailModelCount = 96;

    private async Task<LayoutGroup?> CompleteArkAirshipAsync(LayerCommon.Layer[] layers, LayerCommon.Layer hullLayer,
        LayoutGroup hull, CancellationToken cancellation)
    {
        var layer = layers.SingleOrDefault(layer => layer.LayerId == ArkRailLayer);
        if (layer.InstanceObjects == null) return null;
        var rail = layer.InstanceObjects.SingleOrDefault(item => item.InstanceId == ArkRailPlacement);
        if (rail.Object is not LayerCommon.SharedGroupInstanceObject { AssetPath: ArkRailGroup }) return null;

        // The six breakable stretches of railing live in an encounter shared group.
        // Extract their authored static geometry without spawning encounter colliders, VFX or controllers.
        var rails = new List<SceneModelPart>(ArkRailModelCount);
        var groups = new Dictionary<string, SgbFile>(StringComparer.OrdinalIgnoreCase);
        var origin = hullLayer.InstanceObjects.Where(item => item.Object is LayerCommon.BGInstanceObject)
            .Aggregate(Vector3.Zero, (position, part) => position + Position(part.Transform)) / hull.Parts.Length;
        if (!await ReadRailsAsync(ArkRailGroup, Matrix(rail.Transform), 0).ConfigureAwait(false) ||
            rails.Count != ArkRailModelCount || rails.Select(part => part.Path).Distinct().Any(path => !data.FileExists(path)))
            return null;

        return hull with
        {
            Name = WorldModelNames.ArkAirshipFullName,
            Source = $"{hull.Source} + {layer.Name} · {ArkRailPlacement}",
            Parts = [.. hull.Parts, .. rails],
            PreferOnLoad = true,
        };

        async Task<bool> ReadRailsAsync(string path, Matrix4x4 transform, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > 3) return false;
            if (!groups.TryGetValue(path, out var file))
            {
                try
                {
                    if (await data.GetFileAsync<SgbFile>(path, cancellation).ConfigureAwait(false) is not { } group)
                        return false;
                    groups.Add(path, file = group);
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    SceneObjectLog.Debug($"Could not read Dun Scaith railing {path}: {error.Message}");
                    return false;
                }
            }
            foreach (var sublayer in file.LayerGroups.SelectMany(group => group.Layers))
            foreach (var child in sublayer.InstanceObjects)
            {
                var placement = Matrix(child.Transform) * transform;
                switch (child.Object)
                {
                    case LayerCommon.SharedGroupInstanceObject { AssetPath: { } nested }:
                        if (!await ReadRailsAsync(PathData.Normalize(nested), placement, depth + 1).ConfigureAwait(false))
                            return false;
                        break;
                    case LayerCommon.BGInstanceObject { AssetPath: { } model }:
                        if (!Matrix4x4.Decompose(placement, out var scale, out var rotation, out var position))
                            return false;
                        rails.Add(new(PathData.Normalize(model), position - origin, rotation, scale));
                        break;
                }
            }
            return true;
        }
    }

    private static Matrix4x4 Matrix(LayoutTransform transform) =>
        Matrix4x4.CreateScale(Scale(transform)) * Matrix4x4.CreateFromQuaternion(Rotation(transform)) *
        Matrix4x4.CreateTranslation(Position(transform));
}
