#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Aaa.MapStageP1;
using Aaa.MapStageRebuild;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using TimelineRecorder.Game;

namespace Aaa.MapAdditionalContent;

internal sealed unsafe class Cn758AdditionalContentAttachment(IFramework framework, IPluginLog log) : IAdditiveScene
{
#if MAP_ADDITIONAL_CONTENT_QA || AAA_HMAPSYNC_AFTERMATH_QA
    internal static bool EnabledInBuild => true;
#else
    internal static bool EnabledInBuild => false;
#endif
    private const int CreateEntry = 0x7987C0;
    private const int DestroyEntry = 0x7989E0;
    private const int SharedGroupTable = 0x217FFA0;
    private static readonly byte[] CreatePrologue = Convert.FromHexString("48895C240848896C24104889742418574154415541564157");
    private static readonly byte[] DestroyPrologue = Convert.FromHexString("48895C24084889742410574883EC20488B19488BF9488BF2");
    private static readonly byte[] CityPrefabPath = Encoding.UTF8.GetBytes(SolutionNineAftermath.Prefab);

    private readonly Dictionary<InstanceKey, nint> owned = [];
    private LoadedMapLayers.Identity? identity;
    private LoadedScene? scene;
    private PlacementEntry? cityOverlay;
    private nint module;
    private nint globalOwner;
    private bool ownerLost;
    private bool quarantined;
    private bool sessionDisabled;

    LoadedScene? IAdditiveScene.Current => scene;
    internal int OwnedCount => owned.Count;
    internal bool OwnershipUnresolved => quarantined || ownerLost;
    internal bool SessionDisabled => sessionDisabled;

    internal bool CheckAbi()
    {
        if (!EnabledInBuild || sessionDisabled || !framework.IsInFrameworkUpdateThread ||
            sizeof(Transform) != 0x30 || sizeof(SharedGroupLayoutInstance) != 0x1A0 ||
            LayoutWorld.Addresses.Instance.Value == 0) return false;
        if (module != 0) return true;

        if (MapLayoutAbi.ResolveCurrent() is not { } abi) return false;
        var candidate = abi.Image;
        if (!MapLayoutAbi.Match(candidate + CreateEntry, CreatePrologue) ||
            !MapLayoutAbi.Match(candidate + DestroyEntry, DestroyPrologue)) return false;
        var table = (nint*)(candidate + SharedGroupTable);
        if (table[2] != candidate + 0x6FCC90 || table[63] != candidate + 0x7032B0) return false;
        module = candidate;
        return true;
    }

    internal bool Bind(LoadedScene value, LoadedMapLayers.Identity layout, PlacementEntry? overlay = null)
    {
        if (!framework.IsInFrameworkUpdateThread || sessionDisabled || module == 0 || OwnershipUnresolved ||
            owned.Count > 0 || !LoadedMapLayers.IsCurrent(layout)) return false;
        if (overlay != null &&
            (value.Resource != SolutionNineAftermath.Lvb || value.NativeFilter != SolutionNineAftermath.CityFilter ||
             overlay.Prefab != SolutionNineAftermath.Prefab ||
             overlay.Key != new InstanceKey(SolutionNineAftermath.Lgb, SolutionNineAftermath.GroupId,
                 SolutionNineAftermath.LayerId, SolutionNineAftermath.RootId))) return false;
        var owner = GetGlobalOwner();
        if (owner == null || (nint)owner == layout.Layout ||
            (overlay != null && !CityOverlayAbsentFromGlobal(owner))) return false;
        globalOwner = (nint)owner;
        identity = layout;
        scene = value;
        cityOverlay = overlay;
        return CheckActiveLayout();
    }

    internal void InvalidateScene() { scene = null; identity = null; }

    private bool CityOverlayAbsentFromGlobal(LayoutManager* owner)
    {
        if (owner->Layers.LongCount is < 0 or > 4096) return false;
        int count = 0;
        foreach (var entry in owner->Layers)
        {
            var layer = entry.Item2.Value;
            if (layer == null) return false;
            foreach (var part in layer->Instances)
            {
                var instance = part.Item2.Value;
                if (++count > 32_768 || instance == null || instance->Layout != owner || instance->Layer != layer) return false;
                if (instance->Id.InstanceKey == SolutionNineAftermath.RootId) return false;
                if (instance->Id.Type != InstanceType.SharedGroup) continue;
                if (*(nint*)instance != module + SharedGroupTable) return false;
                var handle = ((SharedGroupLayoutInstance*)instance)->ResourceHandle;
                if (handle == null || handle->FileName.AsSpan().SequenceEqual(CityPrefabPath)) return false;
            }
        }
        return true;
    }

    internal bool CheckActiveLayout()
    {
        if (!framework.IsInFrameworkUpdateThread || OwnershipUnresolved || sessionDisabled ||
            identity == null || scene == null || module == 0 ||
            !LoadedMapLayers.IsCurrent(identity)) return false;
        var owner = GetGlobalOwner();
        if (owner == null || (nint)owner != globalOwner)
        {
            if (owned.Count > 0) ownerLost = true;
            return false;
        }

        var active = (LayoutManager*)identity.Layout;
        if (active->Layers.LongCount is < 1 or > 4096 || !TryGetEffectiveFilter(active, out var key) ||
            key != (cityOverlay == null ? X6f3AdditionalContent.NativeFilter : SolutionNineAftermath.CityFilter))
            return false;
        if (cityOverlay != null && (active->CfcId != 0 ||
            (active->TerritoryTypeId != 0 && active->TerritoryTypeId != SolutionNineAftermath.CityTerritory))) return false;
        foreach (var entry in active->Layers)
        {
            if (cityOverlay == null)
            {
                if (entry.Item1 == X6f3AdditionalContent.LayerKey) return false;
                continue;
            }
            if (entry.Item1 != SolutionNineAftermath.LayerKey) continue;
            var layer = entry.Item2.Value;
            if (layer == null || layer->LayerGroupId != SolutionNineAftermath.GroupId ||
                layer->Instances.LongCount is < 0 or > 4096) return false;
            foreach (var part in layer->Instances)
            {
                var instance = part.Item2.Value;
                if (instance == null || instance->Layout != active || instance->Layer != layer ||
                    instance->Id.InstanceKey == SolutionNineAftermath.RootId) return false;
            }
        }
        return true;
    }

    internal static bool TryGetEffectiveFilter(LayoutManager* layout, out uint key)
    {
        key = 0;
        var filters = layout->Filters;
        if (filters.LongCount is <= 0 or > 1024) return false;
        uint territoryKey = 0;
        foreach (var item in filters)
        {
            var filter = item.Item2.Value;
            if (filter == null) return false;
            if (layout->TerritoryTypeId == 0)
            {
                if (layout->LayerFilterKey != 0 && item.Item1 == layout->LayerFilterKey)
                {
                    key = filter->Key;
                    return key != 0;
                }
                continue;
            }
            if (layout->CfcId != 0 && filter->CfcId == layout->CfcId)
            {
                key = filter->Key;
                return key != 0;
            }
            if (territoryKey == 0 && filter->TerritoryTypeId == layout->TerritoryTypeId)
                territoryKey = filter->Key;
        }
        key = territoryKey;
        return key != 0;
    }

    public AssetState Observe(LoadedScene expected, InstanceKey key) =>
        scene == expected && ValidKey(key) && !owned.ContainsKey(key) && CheckActiveLayout()
            ? AssetState.Missing : AssetState.Unknown;

    public bool TryPrepareHidden(LoadedScene expected, PlacementEntry entry)
    {
        if (scene != expected || !ValidKey(entry.Key) ||
            (cityOverlay != null ? entry != cityOverlay : entry.Prefab != X6f3AdditionalContent.Prefab) ||
            entry.Transform.Rotation != Vector3.Zero || entry.Transform.Scale != Vector3.One ||
            owned.Count >= (cityOverlay == null ? 20 : 1) || owned.ContainsKey(entry.Key) || !CheckActiveLayout()) return false;
        var transform = new Transform
        {
            Translation = entry.Transform.Position,
            Rotation = Quaternion.Identity,
            Scale = Vector3.One
        };
        var create = (delegate* unmanaged<short, uint, Transform*, byte*, byte*, byte, uint, int, nint, nint,
            SharedGroupLayoutInstance*>)(module + CreateEntry);
        SharedGroupLayoutInstance* instance;
        var encodedPath = Encoding.UTF8.GetBytes(entry.Prefab + "\0");
        fixed (byte* path = encodedPath)
            instance = create(-1, 0, &transform, path, null, 0, (uint)(owned.Count + 1), 0xC, 0, 0);
        if (instance == null) return false;
        if (!IsOwnedGroup(instance) || owned.ContainsValue((nint)instance))
        {
            quarantined = true;
            log.Error("AAA additional map factory returned an unexpected or non-distinct owner. Native release is blocked.");
            return false;
        }
        if (((ILayoutInstance*)instance)->IsActive)
        {
            if (!Release(instance)) quarantined = true;
            sessionDisabled = true;
            log.Error("AAA additional map factory did not honor inactive creation. This test session is disabled.");
            return false;
        }
        owned.Add(entry.Key, (nint)instance);
        return true;
    }

    public LoadState PreparedState(LoadedScene expected, InstanceKey key)
    {
        if (scene != expected || !owned.TryGetValue(key, out nint pointer))
            return LoadState.Failed;
        var instance = (SharedGroupLayoutInstance*)pointer;
        if (!IsOwnedGroup(instance) || ((ILayoutInstance*)instance)->IsActive)
            return LoadState.Failed;
        return ChildState(instance);
    }

    private LoadState ChildState(SharedGroupLayoutInstance* group)
    {
        uint status = group->PrefabFlags1 & 0xf;
        if (status >= 4) return LoadState.Failed;
        if (group->ResourceHandle == null || (byte)group->ResourceHandle->LoadState != 7 || status < 2)
            return LoadState.Waiting;

        var root = (ILayoutInstance*)group;
        int budget = cityOverlay == null ? 16 : 5000;
        int lights = 0, vfx = 0, sounds = 0, models = 0, decals = 0;
        bool valid = StageSharedGroupTree.Visit(root, root->Layout, root->Layer, ref budget, child =>
        {
            switch (child->Id.Type)
            {
                case InstanceType.Light: lights++; return true;
                case InstanceType.Vfx: vfx++; return true;
                case InstanceType.Sound: sounds++; return true;
                case InstanceType.BgPart when cityOverlay != null: models++; return true;
                case InstanceType.Decal when cityOverlay != null: decals++; return true;
                default: return false;
            }
        }, allowReadyPrefabState2: true, expectedGroupTable: module + SharedGroupTable);
        bool matches = cityOverlay == null ? lights == 1 && vfx == 2 && sounds == 5 :
            lights == 0 && vfx == 93 && sounds == 4 && models == 903 && decals == 79;
        return valid && matches ? LoadState.Ready :
            status == 2 ? LoadState.Waiting : LoadState.Failed;
    }

    public bool TryPublish(LoadedScene expected, IReadOnlyList<InstanceKey> prepared, IReadOnlyList<InstanceKey> reveal)
    {
        if (reveal.Count != 0 || prepared.Count != (cityOverlay == null ? 20 : 1) ||
            scene != expected || !CheckActiveLayout()) return false;
        foreach (var key in prepared)
            if (PreparedState(expected, key) != LoadState.Ready) return false;
        foreach (var key in prepared)
            ((SharedGroupLayoutInstance*)owned[key])->SetActive(true);
        foreach (var key in prepared)
        {
            if (((ILayoutInstance*)owned[key])->IsActive) continue;
            foreach (var rollback in prepared)
                ((SharedGroupLayoutInstance*)owned[rollback])->SetActive(false);
            return false;
        }
        log.Information("AAA additional map QA activated {Count} groups in {Resource}. Rendering awaits visual verification.",
            prepared.Count, expected.Resource);
        return true;
    }

    internal bool HasVisibleCityModel()
    {
        if (cityOverlay == null || !CheckActiveLayout() || !owned.TryGetValue(cityOverlay.Key, out var pointer)) return false;
        var instance = (SharedGroupLayoutInstance*)pointer;
        if (!IsOwnedGroup(instance)) return false;
        var root = (ILayoutInstance*)instance;
        int remaining = 5000;
        return root->IsActive && MapLayoutAbi.ResolveCurrent() is { } abi &&
            ColdStageLayoutCapture.HasVisiblePrefabModel(root, root->Layout, root->Layer, abi, ref remaining);
    }

    public bool TryRestore(LoadedScene expected, IReadOnlyList<InstanceKey> keys, IReadOnlyList<InstanceKey> revealed)
    {
        if (!framework.IsInFrameworkUpdateThread || revealed.Count != 0 || OwnershipUnresolved) return false;
        if (owned.Count == 0) return true;
        if ((nint)GetGlobalOwner() != globalOwner)
        {
            ownerLost = true;
            log.Warning("AAA additional map global owner changed. Native cleanup was suspended.");
            return false;
        }
        for (int index = keys.Count - 1; index >= 0; index--)
        {
            var key = keys[index];
            if (!owned.TryGetValue(key, out nint pointer)) continue;
            var instance = (SharedGroupLayoutInstance*)pointer;
            if (!IsOwnedGroup(instance))
            {
                quarantined = true;
                return false;
            }
            if (!Release(instance))
            {
                quarantined = true;
                return false;
            }
            owned.Remove(key);
        }
        if (owned.Count == 0)
            log.Information("AAA additional map QA released its owned groups.");
        return !quarantined && owned.Count == 0;
    }

    private bool Release(SharedGroupLayoutInstance* instance)
    {
        var destroy = (delegate* unmanaged<SharedGroupLayoutInstance**, nint, void>)(module + DestroyEntry);
        // This factory's paired destroy already invokes Deinit before freeing its own group.
        destroy(&instance, 0);
        return instance == null;
    }

    private bool IsOwnedGroup(SharedGroupLayoutInstance* instance)
    {
        var root = (ILayoutInstance*)instance;
        return instance != null && *(nint*)instance == module + SharedGroupTable &&
            (nint)root->Layout == globalOwner && root->Layer != null &&
            root->Id.Type == InstanceType.SharedGroup && (root->Flags1 & 0x0f) == 0x0c;
    }

    private bool ValidKey(InstanceKey key) => cityOverlay != null ? cityOverlay.Key == key :
        key.Lgb == X6f3AdditionalContent.GroupResource && key.Group == X6f3AdditionalContent.LayerGroup &&
        key.Layer == X6f3AdditionalContent.LayerFileId && key.Instance != 0;

    private static LayoutManager* GetGlobalOwner()
    {
        var world = LayoutWorld.Instance();
        if (world == null || world->GlobalLayout == world->ActiveLayout || world->GlobalLayout == world->PrefetchLayout)
            return null;
        return world->GlobalLayout;
    }
}

