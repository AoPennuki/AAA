#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using Aaa.MapAdditionalContent;

namespace Aaa.MapStageRebuild;

internal static class SolutionNineAftermath
{
    internal const string Lvb = "bg/ex5/01_xkt_x6/twn/x6t1/level/x6t1.lvb";
    internal const string Lgb = "bg/ex5/01_xkt_x6/twn/x6t1/level/bg.lgb";
    internal const ushort CityTerritory = 1186;
    internal const ushort BattleTerritory = 1213;
    internal const uint CityFilter = 276487;
    internal const uint BattleFilter = 280670;
    internal const uint LayerId = 280968;
    internal const ushort LayerKey = 18824;
    internal const uint GroupId = 256;
    internal const uint RootId = 10399297;
    internal const string Prefab = "bg/ex5/01_xkt_x6/shared/for_bg/sgbg_x6t1_q1_qic00.sgb";
    private const string RootHash = "E354C6568EF75699D49451F716BBAE6476376EE780676824CABD6C0DE9CA7175";

    internal sealed record Part(string Resource, Matrix4x4 WorldTransform);
    internal sealed record Dressing(Part[] Models, int NonzeroVisibilityFields, int Effects, int Decals, int Sounds,
        int CollisionRecords, SceneAsset.Placement RootPlacement);

    internal static Dressing Read(Func<string, byte[]> readFile)
    {
        var scene = new SceneAsset(readFile(Lvb));
        var filters = scene.Filters();
        if (!scene.GroupPaths().Contains(Lgb, StringComparer.Ordinal) ||
            !filters.Any(filter => filter is { Key: CityFilter, Territory: CityTerritory, Content: 0 }) ||
            !filters.Any(filter => filter is { Key: BattleFilter, Territory: BattleTerritory, Content: 0 }))
            throw new InvalidDataException("Unexpected Solution Nine layout filters.");

        var layer = new SceneAsset(readFile(Lgb)).GroupLayers().Single(item =>
            item is { FileId: LayerId, Key: LayerKey, Group: GroupId, Name: "x6t1_battle_zoneshared" });
        if (!layer.Includes(CityFilter) || layer.Includes(BattleFilter))
            throw new InvalidDataException("The aftermath group is outside the inspected city filter.");
        var root = layer.Instances.Single(item => item.Type == 6 && item.Key == ReadOriginalRootId() && item.Prefab == Prefab);

        var models = new List<Part>(903);
        var prefabs = new Dictionary<string, SceneAsset.Layer[]>(StringComparer.OrdinalIgnoreCase);
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int effects = 0, decals = 0, sounds = 0, nonzeroVisibility = 0, collision = 0, budget = 5000;
        Walk(Prefab, HmsDressingTransforms.Compose(root.Transform));
        if (models.Count != 903 || effects != 93 || decals != 79 || sounds != 4 || collision != 256 ||
            prefabs.Count != 29)
            throw new InvalidDataException("The original aftermath object inventory changed.");
        return new(models.ToArray(), nonzeroVisibility, effects, decals, sounds, collision, root.Transform);

        void Walk(string path, Matrix4x4 parent)
        {
            if (ancestors.Count >= 4 || !ancestors.Add(path) ||
                !path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) || path.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid authored shared-group hierarchy.");
            if (!prefabs.TryGetValue(path, out var layers))
            {
                byte[] bytes = readFile(path);
                if (path == Prefab && Convert.ToHexString(SHA256.HashData(bytes)) != RootHash)
                    throw new InvalidDataException("The inspected Solution Nine aftermath SGB changed.");
                layers = new SceneAsset(bytes, readRenderPlacements: true).PrefabLayers();
                prefabs.Add(path, layers);
            }

            foreach (var instance in layers.SelectMany(item => item.Instances))
            {
                if (--budget < 0) throw new InvalidDataException("The aftermath group exceeded its instance budget.");
                if (instance.Prefab is { } nested)
                {
                    Walk(nested, HmsDressingTransforms.Compose(instance.Transform) * parent);
                    continue;
                }

                switch (instance.Type)
                {
                    case 1:
                        if (instance.HasModelCollision) collision++;
                        if (instance.AuthoredModelVisible) nonzeroVisibility++;
                        // The client has displayed this group with the authored bytes at zero.
                        // Record candidates without treating this field as the final visibility mask.
                        if (instance.RenderPath is not { } resource ||
                            !(resource.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) || resource.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)) ||
                            !resource.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
                            resource.Contains("..", StringComparison.Ordinal))
                            throw new InvalidDataException($"Invalid original background model path in {path} instance {instance.Key}: [{instance.RenderPath}].");
                        var world = HmsDressingTransforms.Compose(instance.Transform) * parent;
                        models.Add(new(resource, world));
                        break;
                    case 4: effects++; break;
                    case 7: sounds++; break;
                    case 83: decals++; break;
                    default: throw new InvalidDataException($"Unexpected aftermath leaf type {instance.Type}.");
                }
            }
            ancestors.Remove(path);
        }
    }

    private static uint ReadOriginalRootId()
    {
        using var input = typeof(SolutionNineAftermath).Assembly.GetManifestResourceStream("HMSync.x6t1.debris-hide.txt") ??
            throw new InvalidDataException("The original HMapSync aftermath list is missing.");
        using var reader = new StreamReader(input);
        uint? found = null;
        while (reader.ReadLine() is { } line)
        {
            var text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            if (found != null || !uint.TryParse(text, out uint instance))
                throw new InvalidDataException("Unexpected content in the HMapSync aftermath list.");
            found = instance;
        }
        return found == RootId ? RootId : throw new InvalidDataException("Unexpected HMapSync aftermath root.");
    }
}
