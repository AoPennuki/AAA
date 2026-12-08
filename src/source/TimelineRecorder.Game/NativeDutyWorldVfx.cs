// SPDX-License-Identifier: AGPL-3.0-only
// Active-layout instance traversal adapted from HMapSync LightsOutService at f62459344c41597ffbf7a7abc8124e595ad4bc84.
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Aaa.MapStageP1;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using TimelineRecorder.Mirror.Aaa;
using NativeResource = Brio.Game.VFX.Intertop.VfxResourceInstance;
using SdkResource = FFXIVClientStructs.FFXIV.Client.Graphics.Vfx.VfxResourceInstance;

namespace TimelineRecorder.Game;

internal sealed unsafe class NativeDutyWorldVfx
{
    internal const int LocalCapacity = 512;
    private static readonly int? TriggerBitsOffset = ReadTriggerBitsOffset();
    private readonly Dictionary<ulong, (ulong Job, string Asset, uint Generation)> jobs = [];
    private (nint Address, Guid Visit, uint Filter) scope;
    private AaaDutyVfx[]? previous;
    private uint generation;
    private long nextRead;
    internal IReadOnlySet<nint>? LayoutGraphics { get; private set; }

    internal AaaDutyVfx[]? Read(nint address, Guid visit, int capacity)
    {
        var layout = NativeDutyEffects.ReadActiveLayout(address);
        if (layout == null || layout->FestivalStatus is not (0 or 5))
        {
            LayoutGraphics = null;
            nextRead = 0;
            return null;
        }
        var current = (address, visit, layout->LayerFilterKey);
        long now = Environment.TickCount64;
        if (current == scope && now < nextRead) return previous;
        if (current != scope)
        {
            jobs.Clear();
            scope = current;
        }
        nextRead = now + 100;
        previous = ReadLayout(layout, capacity);
        return previous;
    }

    private AaaDutyVfx[]? ReadLayout(LayoutManager* layout, int capacity)
    {
        var seen = new HashSet<ulong>();
        var visible = new List<AaaDutyVfx>();
        bool unique = true;
        var layoutGraphics = new HashSet<nint>();
        LayoutGraphics = null;
        void Remember(ILayoutInstance* node, ulong key, bool parentActive)
        {
            var graphics = ((VfxLayoutInstance*)node)->GraphicsObject;
            if (graphics != null) layoutGraphics.Add((nint)graphics);
        }

        void Add(ILayoutInstance* node, ulong key, bool parentActive)
        {
            Remember(node, key, parentActive);
            if (!parentActive || ReadInstance(node, key, out ulong job) is not { } item) return;
            if (!seen.Add(key)) { unique = false; return; }
            if (!jobs.TryGetValue(key, out var prior) || prior.Job != job || prior.Asset != item.Asset)
                jobs[key] = prior = (job, item.Asset, ++generation);
            visible.Add(item with { Generation = prior.Generation });
        }
        if (!Walk(layout, Add) || !unique || visible.Count > LocalCapacity) return null;
        // The graphics world also contains VFX from the global layout. Keep these out of the
        // independently observed scene stream, including inactive placements that may resume later.
        var world = LayoutWorld.Instance();
        if (world != null && (world->GlobalLayout == null || world->GlobalLayout == layout ||
            Walk(world->GlobalLayout, Remember))) LayoutGraphics = layoutGraphics;
        foreach (ulong key in jobs.Keys.Where(key => !seen.Contains(key)).ToArray()) jobs.Remove(key);
        // New scheduler jobs take precedence when the actor stream cannot fit every ambient placement.
        return visible.OrderByDescending(item => item.Generation).Take(capacity).OrderBy(item => item.Instance).ToArray();
    }

    private delegate void VisitVfx(ILayoutInstance* instance, ulong key, bool parentActive);

    private static bool Walk(LayoutManager* layout, VisitVfx visit)
    {
        int budget = 32768;
        if (layout->InstancesByType.LongCount is < 0 or > 256 ||
            layout->InstancesByType.WithOps.Tree.Head == null) return false;
        if (layout->InstancesByType.TryGetValuePointer(InstanceType.Vfx, out var direct) && direct->Value != null)
        {
            var table = direct->Value;
            long count = table->LongCount;
            if (!ValidCount(count, budget) || table->WithOps.Tree.Head == null) return false;
            foreach (var row in *table)
            {
                var node = row.Item2.Value;
                if (--count < 0 || --budget < 0 || node == null || node->Layout != layout ||
                    node->Id.Type != InstanceType.Vfx) return false;
                // Prefab children are handled through their owning root below.
                if (node->SubId == 0) visit(node, (ulong)node->Id.InstanceKey << 32, true);
            }
            if (count != 0) return false;
        }
        if (layout->InstancesByType.TryGetValuePointer(InstanceType.SharedGroup, out var groups) && groups->Value != null)
        {
            var table = groups->Value;
            long count = table->LongCount;
            if (!ValidCount(count, budget) || table->WithOps.Tree.Head == null) return false;
            foreach (var row in *table)
            {
                var root = row.Item2.Value;
                if (--count < 0 || --budget < 0 || root == null || root->Layout != layout ||
                    root->Id.Type != InstanceType.SharedGroup) return false;
                if (root->SubId != 0 || root->Layer == null) continue;
                ulong rootKey = (ulong)root->Id.InstanceKey << 32;
                StageSharedGroupTree.Visit(root, layout, root->Layer, ref budget, leaf =>
                {
                    if (leaf->Id.Type == InstanceType.Vfx && leaf->SubId != 0)
                        visit(leaf, rootKey | leaf->SubId, root->IsActive);
                    return true;
                }, allowReadyPrefabState2: true);
                if (budget <= 0) return false;
            }
            if (count != 0) return false;
        }
        return true;
    }

    private static bool ValidCount(long count, int budget) => count >= 0 && count <= budget;

    internal static AaaDutyVfx? ReadInstance(ILayoutInstance* instance, ulong key, out ulong job)
    {
        job = 0;
        if (instance == null || !instance->IsActive || instance->Id.Type != InstanceType.Vfx) return null;
        return ReadGraphics(((VfxLayoutInstance*)instance)->GraphicsObject, key, out job);
    }

    internal static AaaDutyVfx? ReadGraphics(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject* graphics,
        ulong key, out ulong job)
    {
        job = 0;
        if (graphics == null || !graphics->DrawObject.IsVisible || graphics->VfxResourceInstance == null) return null;
        var resource = graphics->VfxResourceInstance;
        var native = (NativeResource*)resource;
        var handle = resource->VfxResourceObject == null ? null : resource->VfxResourceObject->ApricotResourceHandle;
        if (handle == null || (byte)handle->LoadState != 7 || native->JobHandle == 0 ||
            native->IsPendingStop || TriggerBitsOffset is int triggers && *(uint*)((byte*)resource + triggers) != 0)
            return null;
        if (handle->FileName.LongCount is <= 0 or > AaaDutyVfx.MaxPathLength) return null;
        var path = handle->FileName.AsSpan();
        var placement = graphics->DrawObject.Object;
        Quaternion rotation = placement.Rotation;
        if (rotation.LengthSquared() is not (> .00001f and < 100f)) return null;
        var item = new AaaDutyVfx(key, 1, Encoding.UTF8.GetString(path), placement.Position,
            Quaternion.Normalize(rotation), placement.Scale, native->Speed, graphics->Color);
        if (!item.IsValid) return null;
        job = native->JobHandle;
        return item;
    }

    private static int? ReadTriggerBitsOffset()
    {
        // The field is documented in newer SDKs. Older SDKs expose only the default AVFX playback data.
        var field = typeof(SdkResource).GetField("EnabledTriggerBits");
        return field?.FieldType == typeof(uint) &&
            field.GetCustomAttribute<FieldOffsetAttribute>()?.Value is int offset &&
            offset >= 0 && offset <= sizeof(SdkResource) - sizeof(uint) ? offset : null;
    }
}
