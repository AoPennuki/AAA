// SPDX-License-Identifier: AGPL-3.0-only
// Layout traversal follows the checked active-layout and shared-group traversal used by NativeDutyWorldVfx.
#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Aaa.MapStageP1;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal readonly record struct NativeSceneModelKey(ushort Layer, uint Instance, uint Part);
internal sealed record NativeSceneModel(NativeSceneModelKey Key, string Path, Vector3 Position,
    Quaternion Rotation, Vector3 Scale, bool Visible)
{
    internal bool IsValid => Key.Instance != 0 && Path != null &&
        (Path.StartsWith("bg/", StringComparison.Ordinal) || Path.StartsWith("bgcommon/", StringComparison.Ordinal)) &&
        AaaSharedScene.ValidResource(Path, ".mdl") && AaaMirrorPayloads.Finite(Position, 100000) &&
        AaaMirrorPayloads.Finite(Scale, 1000) && Rotation.LengthSquared() is > .98f and < 1.02f;

    internal SceneObjectFrame Frame(float time) => new()
    {
        Time = time,
        Visible = Visible,
        Interpolation = KeyframeInterpolationMode.Cut,
        Value = new() { Position = Position, Rotation = Rotation, Scale = Scale, Color = Vector4.One },
    };
}

internal sealed record NativeSceneModelFrame(nint Layout, IReadOnlySet<NativeSceneModelKey> Present,
    Dictionary<NativeSceneModelKey, NativeSceneModel> Models, IReadOnlySet<(ushort Layer, uint Instance)> IncompleteGroups)
{
    internal bool MayContain(NativeSceneModelKey key) => Present.Contains(key) ||
        key.Part != 0 && IncompleteGroups.Contains((key.Layer, key.Instance));
}

internal sealed unsafe class NativeSceneModels(Func<IReadOnlySet<nint>>? ownedGroups = null)
{
    private const int TraversalBudget = 32768;
    private (nint Address, Guid Visit, uint Filter) scope;
    private long nextRead;
    private NativeSceneModelFrame? read;
    private readonly Dictionary<nint, (uint Crc, string? Path)> modelPaths = [];

    internal NativeSceneModelFrame? Read(Guid visit)
    {
        if (LayoutWorld.Addresses.Instance.Value == 0) return null;
        var world = LayoutWorld.Instance();
        nint address = world == null ? 0 : (nint)world->ActiveLayout;
        var layout = NativeDutyEffects.ReadActiveLayout(address);
        if (layout == null || layout->FestivalStatus is not (0 or 5))
        {
            scope = default;
            read = null;
            return null;
        }
        var current = (address, visit, layout->LayerFilterKey);
        long now = Environment.TickCount64;
        if (scope == current && now < nextRead) return read;
        if (scope != current || modelPaths.Count > TraversalBudget) modelPaths.Clear();
        scope = current;
        nextRead = now + 100;
        return read = ReadLayout(layout);
    }

    private NativeSceneModelFrame? ReadLayout(LayoutManager* layout)
    {
        if (layout->InstancesByType.LongCount is < 0 or > 256 ||
            layout->InstancesByType.WithOps.Tree.Head == null) return null;
        var owned = ownedGroups?.Invoke();
        var present = new HashSet<NativeSceneModelKey>();
        var models = new Dictionary<NativeSceneModelKey, NativeSceneModel>();
        var incomplete = new HashSet<(ushort, uint)>();
        int budget = TraversalBudget;
        bool unique = true;
        if (layout->InstancesByType.TryGetValuePointer(InstanceType.BgPart, out var parts) && parts->Value != null)
        {
            long count = parts->Value->LongCount;
            if (count < 0 || count > budget || parts->Value->WithOps.Tree.Head == null) return null;
            foreach (var row in *parts->Value)
            {
                var node = row.Item2.Value;
                if (--count < 0 || --budget < 0 || node == null || node->Layout != layout ||
                    node->Id.Type != InstanceType.BgPart) return null;
                if (node->SubId == 0) Add(node, node, true);
            }
            if (count != 0) return null;
        }
        if (layout->InstancesByType.TryGetValuePointer(InstanceType.SharedGroup, out var groups) && groups->Value != null)
        {
            long count = groups->Value->LongCount;
            if (count < 0 || count > budget || groups->Value->WithOps.Tree.Head == null) return null;
            foreach (var row in *groups->Value)
            {
                var root = row.Item2.Value;
                if (--count < 0 || --budget < 0 || root == null || root->Layout != layout ||
                    root->Id.Type != InstanceType.SharedGroup) return null;
                if (root->SubId != 0 || root->Layer == null || owned?.Contains((nint)root) == true) continue;
                bool complete = StageSharedGroupTree.Visit(root, layout, root->Layer, ref budget, child =>
                {
                    if (child->Id.Type == InstanceType.BgPart && child->SubId != 0) Add(root, child, root->IsActive);
                    return true;
                }, allowReadyPrefabState2: true);
                if (!complete) incomplete.Add((root->Id.LayerKey, root->Id.InstanceKey));
                if (budget <= 0) return null;
            }
            if (count != 0) return null;
        }
        return unique ? new((nint)layout, present, models, incomplete) : null;

        void Add(ILayoutInstance* root, ILayoutInstance* node, bool parentActive)
        {
            var key = new NativeSceneModelKey(root->Id.LayerKey, root->Id.InstanceKey, node->SubId);
            if (key.Instance == 0) return;
            if (!present.Add(key)) { unique = false; return; }
            if (ReadModel(node, key, parentActive) is { IsValid: true } sample) models.Add(key, sample);
        }
    }

    private NativeSceneModel? ReadModel(ILayoutInstance* node, NativeSceneModelKey key, bool parentActive)
    {
        var graphics = ((BgPartsLayoutInstance*)node)->GraphicsObject;
        var handle = graphics != null ? graphics->ModelResourceHandle : null;
        if (handle == null || (byte)handle->LoadState != 7 || handle->FileName.LongCount is <= 0 or > 512)
            return null;
        var resource = handle->FileName.AsSpan();
        uint crc = LoadedMapLayers.PathCrc32(resource);
        if (!modelPaths.TryGetValue((nint)handle, out var cached) || cached.Crc != crc)
        {
            string path = Encoding.UTF8.GetString(resource);
            modelPaths[(nint)handle] = cached = (crc, AaaSharedScene.ValidResource(path, ".mdl") ? path : null);
        }
        if (cached.Path == null) return null;
        var transform = graphics->DrawObject.Object;
        Quaternion rotation = transform.Rotation;
        if (!AaaMirrorPayloads.Finite(transform.Position, 100000) || !AaaMirrorPayloads.Finite(transform.Scale, 1000) ||
            rotation.LengthSquared() is not (> .00001f and < 100f)) return null;
        return new(key, cached.Path, transform.Position, Quaternion.Normalize(rotation), transform.Scale,
            parentActive && node->IsActive && graphics->DrawObject.IsVisible);
    }
}
