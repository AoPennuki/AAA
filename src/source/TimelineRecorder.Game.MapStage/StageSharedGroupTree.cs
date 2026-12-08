#nullable enable
using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;

namespace Aaa.MapStageP1;

internal static unsafe class StageSharedGroupTree
{
    private const int MaxDepth = 4;

    internal delegate bool VisitLeaf(ILayoutInstance* instance);

    internal static bool Visit(ILayoutInstance* root, LayoutManager* layout, LayerManager* layer,
        ref int budget, VisitLeaf visitor, bool allowReadyPrefabState2 = false, nint expectedGroupTable = 0)
    {
        if (root == null || root->Layer != layer) return false;
        return Walk(root, layout, layer, new HashSet<nint>(), 0, ref budget, visitor, allowReadyPrefabState2, expectedGroupTable);
    }

    private static bool Walk(ILayoutInstance* instance, LayoutManager* layout, LayerManager* layer,
        HashSet<nint> visited, int depth, ref int budget, VisitLeaf visitor, bool allowReadyPrefabState2, nint expectedGroupTable)
    {
        if (instance == null || depth > MaxDepth || --budget < 0 || instance->Layout != layout ||
            (instance->Layer != null && instance->Layer != layer) || !visited.Add((nint)instance)) return false;
        if (instance->Id.Type != InstanceType.SharedGroup) return visitor(instance);
        if (expectedGroupTable != 0 && *(nint*)instance != expectedGroupTable) return false;

        var group = (SharedGroupLayoutInstance*)instance;
        var container = &group->Instances;
        uint status = group->PrefabFlags1 & 7;
        bool ready = status == 3 || (allowReadyPrefabState2 && status == 2 &&
            group->ResourceHandle != null && (byte)group->ResourceHandle->LoadState == 7);
        if (group->ResourceHandle == null || !ready || container->Owner != group ||
            container->Instances.First == null || container->Instances.First >= container->Instances.Last ||
            container->Instances.Last > container->Instances.End || container->Instances.Last - container->Instances.First > budget)
            return false;

        bool valid = true;
        foreach (var child in container->Instances)
        {
            if (budget <= 0) return false;
            valid &= child.Value != null && Walk(child.Value->Instance, layout, layer, visited, depth + 1, ref budget,
                visitor, allowReadyPrefabState2, expectedGroupTable);
        }
        return valid;
    }
}
