#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;


namespace Aaa.MapAdditionalContent;

internal static class X6f3AdditionalContent
{
    internal const string Resource = "bg/ex5/01_xkt_x6/fld/x6f3/level/x6f3.lvb";
    internal const string GroupResource = "bg/ex5/01_xkt_x6/fld/x6f3/level/bg.lgb";
    internal const string Prefab = "bg/ex5/01_xkt_x6/shared/for_bg/sgbg_x6f3_b0_lig02.sgb";
    internal const uint NativeFilter = 278109;
    internal const uint AlternateFilter = 295696;
    internal const ushort Territory = 1192;
    internal const ushort LayerKey = 33522;
    internal const uint LayerGroup = 256;
    internal const uint LayerFileId = 295666;
    private const string PrefabHash = "BEC8CD2F2851C3CF45E04DEC555524B7C428FE22EE3ED841CD538096542797B8";

    internal static AdditionalPhase Read(Func<string, byte[]> readFile)
    {

        var lvb = new SceneAsset(readFile(Resource));
        var filters = lvb.Filters();
        if (!lvb.GroupPaths().Contains(GroupResource, StringComparer.Ordinal) ||
            !filters.Any(filter => filter is { Key: NativeFilter, Territory: Territory, Content: 0 }) ||
            !filters.Any(filter => filter is { Key: AlternateFilter, Territory: 0, Content: 0 }))
            throw new InvalidDataException("The installed x6f3 filter definitions changed.");

        var layer = new SceneAsset(readFile(GroupResource)).GroupLayers().Single(item =>
            item is { Group: LayerGroup, Key: LayerKey, FileId: LayerFileId, Name: "vfx_cut" });
        if (layer.Includes(NativeFilter) || !layer.Includes(AlternateFilter) || layer.Instances.Length != 20)
            throw new InvalidDataException("The installed x6f3 additional layer changed.");

        var prefabBytes = readFile(Prefab);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(prefabBytes)), PrefabHash, StringComparison.Ordinal))
            throw new InvalidDataException("The reviewed x6f3 shared group resource changed.");

        var entries = layer.Instances.Select(instance =>
        {
            // All reviewed roots are translation-only. Refuse new rotations or scales
            // until their native LGB-to-layout conversion has been verified separately.
            if (instance.Type != 6 || instance.Prefab != Prefab ||
                instance.Transform.Rotation != Vector3.Zero || instance.Transform.Scale != Vector3.One)
                throw new InvalidDataException("An unsupported x6f3 shared group placement was found.");
            return new PlacementEntry(new InstanceKey(GroupResource, LayerGroup, LayerFileId, instance.Key),
                Prefab, instance.Transform);
        }).ToArray();
        if (entries.Select(entry => entry.Key).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Duplicate x6f3 shared group placement IDs.");
        return new(Resource, NativeFilter, AlternateFilter, entries);
    }
}

