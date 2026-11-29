// SPDX-License-Identifier: AGPL-3.0-only
// Adapted from HMapSync, World/LayoutInstanceVisibility.cs at f62459344c41597ffbf7a7abc8124e595ad4bc84.
// Modified 2026-11-27 for CN 7.58, active layout only, exact restore and independent leaf collision.

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using TimelineRecorder.Game;

namespace Aaa.MapStageP1;

internal sealed unsafe class Cn758StageInstanceEngine(
    Func<bool> onFrameworkThread, Func<LoadedMapLayers.Scene?> currentScene,
    Func<string?> resourceCandidate) : IStageInstanceEngine
{
    private const int BgPartTable = 0x2181C00;
    private const int LightTable = 0x2182350;
    private const int VfxTable = 0x2182830;
    private const int SharedGroupTable = 0x217FFA0;
    private const int CollisionBoxTable = 0x2183E60;
    private const int DecalTable = 0x21825C0;
    private const int BgGraphicsTable = 0x216B798;
    private const int VfxGraphicsTable = 0x216BC80;
    private const int LightGraphicsTable = 0x216A0C0;
    private const int DecalGraphicsTable = 0x216B608;
    private nint image;
    private LoadedMapLayers.Identity? currentLayout;
    private long generation;

    internal bool CheckClientAbi()
    {
        image = onFrameworkThread()
            ? Cn758ClientAbi.CheckClientModule(CollisionBoxTable + 64 * sizeof(nint)) : 0;
        return image != 0;
    }

    public StageInstanceFrame? Read()
    {
        if (image == 0 || !onFrameworkThread() || currentScene() is not { } scene) return null;
        var candidateResource = resourceCandidate();
        if (LoadedMapLayers.ActiveResource(candidateResource, out var identity) is not { } resource || identity == null) return null;

        if (currentLayout == null || !currentLayout.Matches(identity)) generation++;
        currentLayout = identity;
        var stage = BuiltInStage.Find(resource, ((LayoutManager*)identity.Layout)->TerritoryTypeId);
        var frameIdentity = new SceneIdentity(generation, resource, scene.GPose);
        var targets = new Dictionary<StageInstanceKey, StageInstance>();
        if (stage == null) return new(frameIdentity, null, false, false, [], targets);
        if (LoadedMapLayers.Read(scene, generation, out var snapshotIdentity, candidateResource) is not { } snapshot ||
            snapshotIdentity == null || !identity.Matches(snapshotIdentity)) return null;

        bool complete = true;
        bool collisionReady = true;
        int remaining = 250_000;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unselectedGraphics = new HashSet<nint>();
        var layout = (LayoutManager*)identity.Layout;
        foreach (var entry in layout->Layers)
        {
            var layer = entry.Item2.Value;
            foreach (var candidate in layer->Instances)
            {
                var instance = candidate.Item2.Value;
                if (--remaining < 0 || instance == null || instance->Layer != layer || instance->Layout != layout)
                    return null;

                var asset = AssetName(instance);
                int hideState = asset == null || layer->FestivalId != 0 ||
                    (stage.RequiredRoot.HasValue && stage.RequiredRoot != instance->Id.InstanceKey)
                    ? -1 : stage.Match(asset);
                if (hideState >= 0 && instance->IsActive) found.Add(asset!);
                var key = new StageInstanceKey(entry.Item1, layer->LayerGroupId, candidate.Item1, instance->SubId,
                    instance->Id.InstanceKey, instance->SubId, (byte)instance->Id.Type);

                if (instance->Id.Type == InstanceType.SharedGroup)
                {
                    if (!instance->IsActive)
                    {
                        if (hideState >= 0) complete = false;
                        continue;
                    }
                    // The shared group setter fans out to descendants. Apply only individual
                    // verified leaf setters so each descendant's original collider state survives.
                    bool visited = StageSharedGroupTree.Visit(instance, layout, layer, ref remaining, leaf =>
                        Collect(leaf, key with
                        {
                            Instance = leaf->Id.InstanceKey,
                            SubId = leaf->SubId,
                            Type = (byte)leaf->Id.Type
                        }, asset, hideState), allowReadyPrefabState2: true);
                    if (!visited && hideState >= 0) complete = false;
                }
                else if (!Collect(instance, key, asset, hideState)) complete = false;
            }
        }

        complete &= stage.Choices.SelectMany(choice => choice.Assets).All(found.Contains) &&
            stage.Choices.Select((_, index) => index).All(index => targets.Values.Any(part => part.HideState == index && part.Graphics != 0));
        if (targets.Values.Where(part => part.Graphics != 0).GroupBy(part => part.Graphics)
            .Any(parts => parts.Count() > 1 || unselectedGraphics.Contains(parts.Key))) complete = false;
        if (!LoadedMapLayers.IsCurrent(identity)) return null;

        collisionReady &= targets.Values.Any(part => part.Collider != 0);
        return new(frameIdentity, stage, complete, collisionReady, snapshot.LayerResources, targets);

        bool Collect(ILayoutInstance* instance, StageInstanceKey key, string? ownerAsset, int state)
        {
            if (state < 0)
            {
                var graphics = Graphics(instance);
                if (graphics != null) unselectedGraphics.Add((nint)graphics);
                return true;
            }

            if (!instance->IsActive || instance->Id.Type == InstanceType.Sound) return true;
            if (instance->Id.Type == InstanceType.Vfx && CheckTable(instance, VfxTable) && Graphics(instance) == null)
                return true; // A dormant effect has no graphics yet. The next bounded poll can pick it up.
            if (instance->Id.Type is not (InstanceType.BgPart or InstanceType.Vfx or InstanceType.Light or InstanceType.Decal or InstanceType.CollisionBox))
            {
                // Unknown descendants may have a collider. Never call their virtuals.
                collisionReady = false;
                return false;
            }
            if (!TryReadInstance(instance, key, ownerAsset!, state, out var part)) return false;
            if (instance->Id.Type is InstanceType.BgPart or InstanceType.CollisionBox && !part.Value.Collision.HasValue)
                collisionReady = false;
            return targets.TryAdd(key, part);
        }
    }

    public bool TryApply(StageInstanceFrame expected, IReadOnlyList<StageInstanceWrite> changes, out bool rolledBack)
    {
        rolledBack = true;
        if (Read() is not { } checkedFrame || checkedFrame.Identity != expected.Identity ||
            currentLayout == null || !LoadedMapLayers.IsCurrent(currentLayout) ||
            changes.Select(change => change.Expected.Key).Distinct().Count() != changes.Count ||
            changes.Any(change => !checkedFrame.Instances.TryGetValue(change.Expected.Key, out var live) || live != change.Expected))
            return false;

        for (int i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            if (Write(change.Expected, change.Value)) continue;

            for (int j = i; j >= 0; j--)
                rolledBack &= Write(changes[j].Expected, changes[j].Expected.Value);
            return false;
        }
        return true;
    }

    private bool Write(StageInstance expected, StageInstanceValue desired)
    {
        var instance = Resolve(expected.Key);
        if (instance == null || (nint)instance != expected.Instance ||
            !TryReadInstance(instance, expected.Key, expected.Asset, expected.HideState, out var live) ||
            !live.SameObject(expected)) return false;

        if (live.Value.Collision != desired.Collision)
        {
            if (!live.Value.Collision.HasValue || desired.Collision is not { } enable) return false;
            instance->SetColliderActive(enable);
        }
        if (live.Value.Color != desired.Color && desired.Color is { } color) instance->SetColor(&color);
        if (live.Value.Visible != desired.Visible && expected.Graphics != 0)
            ((DrawObject*)expected.Graphics)->IsVisible = desired.Visible;

        return Resolve(expected.Key) == instance &&
            TryReadInstance(instance, expected.Key, expected.Asset, expected.HideState, out var result) &&
            result.SameObject(expected) && result.Value == desired;
    }

    private ILayoutInstance* Resolve(StageInstanceKey key)
    {
        if (currentLayout == null || !LoadedMapLayers.IsCurrent(currentLayout)) return null;
        var layout = (LayoutManager*)currentLayout.Layout;
        if (!layout->Layers.TryGetValuePointer(key.Layer, out var layerEntry) || layerEntry == null) return null;
        var layer = layerEntry->Value;
        if (layer == null || layer->LayerGroupId != key.Group ||
            !layer->Instances.TryGetValuePointer(key.Root, out var rootEntry) || rootEntry == null) return null;
        var root = rootEntry->Value;
        if (root == null || root->Layout != layout || root->Layer != layer || root->SubId != key.RootSubId) return null;
        if (root->Id.Type != InstanceType.SharedGroup) return root;
        int budget = 4096;
        nint result = 0;
        bool unique = true;
        bool visited = StageSharedGroupTree.Visit(root, layout, layer, ref budget, leaf =>
        {
            if (leaf->Id.InstanceKey != key.Instance || leaf->SubId != key.SubId || (byte)leaf->Id.Type != key.Type)
                return true;
            unique &= result == 0;
            result = (nint)leaf;
            return unique;
        }, allowReadyPrefabState2: true);
        return visited && unique ? (ILayoutInstance*)result : null;
    }

    private bool TryReadInstance(ILayoutInstance* instance, StageInstanceKey key, string asset, int state, out StageInstance part)
    {
        part = default;
        if (!instance->IsActive || instance->Id.InstanceKey != key.Instance || instance->SubId != key.SubId ||
            (byte)instance->Id.Type != key.Type) return false;

        var graphics = Graphics(instance);
        var collider = (nint)0;
        var resource = (nint)0;
        bool? collision = null;
        Vector4? color = null;
        switch (instance->Id.Type)
        {
            case InstanceType.BgPart:
            {
                if (graphics == null || *(nint*)graphics != image + BgGraphicsTable) return false;
                var bg = (BgPartsLayoutInstance*)instance;
                var model = bg->GraphicsObject->ModelResourceHandle;
                if (model == null || (byte)model->LoadState != 7) return false;
                resource = (nint)model;
                collider = (nint)bg->Collider;
                if (CheckCollision(instance, BgPartTable, 0x769FA0, 0x73EAF0,
                    [0x48, 0x8B, 0x41, 0x38, 0x48, 0x85, 0xC0, 0x74, 0x0A, 0x0F, 0xB6, 0x80, 0x84, 0, 0, 0, 0x24, 1, 0xC3],
                    [0x48, 0x8B, 0x49, 0x38, 0x48, 0x85, 0xC9, 0x0F, 0x85, 0x03, 0xB2, 0x92, 0x01, 0xC3]))
                    collision = instance->IsColliderActive();
                break;
            }
            case InstanceType.CollisionBox:
            {
                if (!CheckTable(instance, CollisionBoxTable)) return false;
                collider = (nint)((CollisionBoxLayoutInstance*)instance)->Collider;
                if (CheckCollision(instance, CollisionBoxTable, 0x7437A0, 0x7437C0,
                    [0x48, 0x8B, 0x41, 0x30, 0x48, 0x85, 0xC0, 0x74, 0x0A, 0x0F, 0xB6, 0x80, 0x84, 0, 0, 0, 0x24, 1, 0xC3],
                    [0x48, 0x89, 0x5C, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x0F, 0xB6, 0xFA]))
                    collision = instance->IsColliderActive();
                break;
            }
            case InstanceType.Light:
            {
                if (graphics == null || *(nint*)graphics != image + LightGraphicsTable || !CheckEntries(instance, LightTable, 45, 0x769760, 46, 0x76B760,
                    [0x0F, 0x10, 0x41, 0x3C, 0x48, 0x8B, 0xC2, 0x0F, 0x11, 0x02, 0xC3],
                    [0x48, 0x83, 0xEC, 0x38, 0x48, 0x8B, 0x41, 0x30, 0xF3, 0x0F, 0x10, 0x0A])) return false;
                Vector4 original;
                instance->GetColor(&original);
                if (!float.IsFinite(original.X) || !float.IsFinite(original.Y) ||
                    !float.IsFinite(original.Z) || !float.IsFinite(original.W)) return false;
                color = original;
                break;
            }
            case InstanceType.Decal:
                if (graphics == null || *(nint*)graphics != image + DecalGraphicsTable || !CheckTable(instance, DecalTable)) return false;
                resource = (nint)((Decal*)graphics)->TextureResourceHandle;
                break;
            case InstanceType.Vfx:
                if (graphics == null || *(nint*)graphics != image + VfxGraphicsTable || !CheckTable(instance, VfxTable)) return false;
                break;
            default:
                return false;
        }

        bool visible = graphics != null && (color.HasValue || graphics->IsVisible);
        part = new(key, asset, state, (nint)instance, (nint)graphics, resource, collider, new(visible, color, collision));
        return true;
    }

    private DrawObject* Graphics(ILayoutInstance* instance) => instance->Id.Type switch
    {
        InstanceType.BgPart when CheckTable(instance, BgPartTable) => (DrawObject*)((BgPartsLayoutInstance*)instance)->GraphicsObject,
        InstanceType.Vfx when CheckTable(instance, VfxTable) => (DrawObject*)((VfxLayoutInstance*)instance)->GraphicsObject,
        InstanceType.Decal when CheckTable(instance, DecalTable) => (DrawObject*)((DecalLayoutInstance*)instance)->GraphicsObject,
        InstanceType.Light when CheckTable(instance, LightTable) => (DrawObject*)((LightLayoutInstance*)instance)->GraphicsObject,
        _ => null,
    };

    private string? AssetName(ILayoutInstance* instance)
    {
        ResourceHandle* handle = instance->Id.Type switch
        {
            InstanceType.BgPart when CheckTable(instance, BgPartTable) => BgModel((BgPartsLayoutInstance*)instance),
            InstanceType.SharedGroup when CheckTable(instance, SharedGroupTable) => ((SharedGroupLayoutInstance*)instance)->ResourceHandle,
            _ => null,
        };
        if (handle == null) return null;
        var path = handle->FileName.AsSpan();
        if (path.Length is < 5 or > 1024) return null;
        var basename = path[(path.LastIndexOf((byte)'/') + 1)..];
        int extension = basename.LastIndexOf((byte)'.');
        return extension > 0 ? Encoding.UTF8.GetString(basename[..extension]) : null;
    }

    private static ResourceHandle* BgModel(BgPartsLayoutInstance* instance) =>
        instance->GraphicsObject == null || instance->GraphicsObject->ModelResourceHandle == null
            ? null : &instance->GraphicsObject->ModelResourceHandle->ResourceHandle;

    private bool CheckTable(ILayoutInstance* instance, int offset) => *(nint*)instance == image + offset;

    private bool CheckCollision(ILayoutInstance* instance, int table, int read, int write,
        ReadOnlySpan<byte> readCode, ReadOnlySpan<byte> writeCode) =>
        CheckEntries(instance, table, 36, read, 37, write, readCode, writeCode);

    private bool CheckEntries(ILayoutInstance* instance, int table, int readSlot, int read, int writeSlot, int write,
        ReadOnlySpan<byte> readCode, ReadOnlySpan<byte> writeCode) =>
        CheckTable(instance, table) && ((nint*)(image + table))[readSlot] == image + read &&
        ((nint*)(image + table))[writeSlot] == image + write &&
        Cn758ClientAbi.Matches(image + read, readCode) && Cn758ClientAbi.Matches(image + write, writeCode);
}

