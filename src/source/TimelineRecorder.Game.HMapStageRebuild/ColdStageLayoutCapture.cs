#nullable enable
using System.Collections.Generic;
using System.Linq;
using Aaa.MapStageP1;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using TimelineRecorder.Game;

namespace Aaa.MapStageRebuild;

internal static class ColdStageLayoutCapture
{
    private const int BgPartTable = 0x2181C00;
    private const int SharedGroupTable = 0x217FFA0;
    private const int BgGraphicsTable = 0x216B798;
    private const int LightTable = 0x2182350;
    private const int LightGraphicsTable = 0x216A0C0;
    private const int VfxTable = 0x2182830;
    private const int VfxGraphicsTable = 0x216BC80;
    private const int DecalTable = 0x21825C0;
    private const int DecalGraphicsTable = 0x216B608;
    private const int CollisionBoxTable = 0x2183E60;
    internal const int RequiredModuleSize = CollisionBoxTable + 8;

    internal static ColdStageLayoutProof.Capture FromSnapshot(LoadedMapLayers.Snapshot snapshot, uint filter) =>
        new(snapshot.Resource, snapshot.Generation, filter, snapshot.Layers.Where(layer => layer.Festival == 0)
            .Select(layer => new ColdStageLayoutProof.LoadedLayer(new(layer.Group, layer.Key),
                layer.Entries.Where(entry => entry.Active && entry.Resources.VisibleModel)
                    .Select(entry => new ColdStageLayoutProof.ModelRoot(entry.Type, entry.InstanceId)).ToHashSet())
            {
                ActiveStageContent = layer.Entries.Where(entry => entry.Active && entry.Resources.SceneObjectReady &&
                        ColdStageLayoutProof.StageRoot.IsStageContent(entry.Type))
                    .Select(entry => new ColdStageLayoutProof.StageRoot(entry.Type, entry.InstanceId)).ToHashSet(),
                Colliders = layer.Entries.Where(entry => entry.Resources.Colliders > 0).ToDictionary(
                    entry => (entry.Key, entry.Type, entry.InstanceId, entry.SubId),
                    entry => (entry.Resources.Colliders, entry.Resources.ActiveColliders))
            }).ToArray());

    internal static unsafe LoadedMapLayers.Snapshot? Read(LoadedMapLayers.Scene scene, long generation,
        out LoadedMapLayers.Identity? identity, string? candidate, nint verifiedImage, IReadOnlySet<uint>? groupRoots = null)
    {
        int remaining = 32_768;
        return LoadedMapLayers.Read(scene, generation, out identity, candidate,
            verifiedImage == 0 ? null : Inspect);

        LoadedMapLayers.InstanceResources Inspect(ILayoutInstance* root, LayoutManager* layout, LayerManager* layer)
        {
            if (root->Id.Type != InstanceType.SharedGroup) return InspectLeaf(root, verifiedImage);
            if (groupRoots != null && !groupRoots.Contains(root->Id.InstanceKey)) return default;
            return InspectGroup(root, layout, layer, verifiedImage, ref remaining);
        }
    }

    internal static unsafe bool HasVisiblePrefabModel(ILayoutInstance* root, LayoutManager* layout, LayerManager* layer,
        nint verifiedImage, ref int remaining)
        => InspectGroup(root, layout, layer, verifiedImage, ref remaining).VisibleModel;

    private static unsafe LoadedMapLayers.InstanceResources InspectGroup(ILayoutInstance* root, LayoutManager* layout,
        LayerManager* layer, nint image, ref int remaining)
    {
        if (remaining <= 0) return default;
        bool model = false, sceneObject = false;
        int total = 0, active = 0;
        bool complete = StageSharedGroupTree.Visit(root, layout, layer, ref remaining, leaf =>
        {
            if (!leaf->IsActive) return true;
            var resource = InspectLeaf(leaf, image);
            model |= resource.VisibleModel;
            sceneObject |= resource.SceneObjectReady;
            total += resource.Colliders;
            active += resource.ActiveColliders;
            return true;
        }, allowReadyPrefabState2: true, expectedGroupTable: image + SharedGroupTable);
        return complete ? new(model, sceneObject, total, active) : default;
    }

    private static unsafe LoadedMapLayers.InstanceResources InspectLeaf(ILayoutInstance* leaf, nint image)
    {
        nint table = *(nint*)leaf;
        Collider* collider = null;
        bool model = false, sceneObject = false;
        switch (leaf->Id.Type)
        {
            case InstanceType.BgPart when table == image + BgPartTable:
                var bg = (BgPartsLayoutInstance*)leaf;
                var graphics = bg->GraphicsObject;
                model = graphics != null && *(nint*)graphics == image + BgGraphicsTable && graphics->IsVisible &&
                    graphics->ModelResourceHandle != null && (byte)graphics->ModelResourceHandle->ResourceHandle.LoadState == 7;
                collider = bg->Collider;
                sceneObject = model;
                break;
            case InstanceType.CollisionBox when table == image + CollisionBoxTable:
                collider = ((CollisionBoxLayoutInstance*)leaf)->Collider;
                break;
            case InstanceType.Light when table == image + LightTable:
                var light = ((LightLayoutInstance*)leaf)->GraphicsObject;
                sceneObject = light != null && *(nint*)light == image + LightGraphicsTable;
                break;
            case InstanceType.Vfx when table == image + VfxTable:
                var vfx = (DrawObject*)((VfxLayoutInstance*)leaf)->GraphicsObject;
                sceneObject = vfx != null && *(nint*)vfx == image + VfxGraphicsTable && vfx->IsVisible;
                break;
            case InstanceType.Decal when table == image + DecalTable:
                var decal = ((DecalLayoutInstance*)leaf)->GraphicsObject;
                sceneObject = decal != null && *(nint*)decal == image + DecalGraphicsTable && decal->TextureResourceHandle != null;
                break;
        }
        // The CN 7.58 collider getter reads bit 0 of VisibilityFlags. Observe it without invoking a native method.
        return new(model, sceneObject, collider == null ? 0 : 1,
            collider != null && ((byte)collider->VisibilityFlags & 1) != 0 ? 1 : 0);
    }
}
