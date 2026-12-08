#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Brio.Core;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Services.Timeline;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed class WorldModelAssembly : WorldObject
{
    private sealed record Member(WorldObject Object, SceneModelPart Part, SceneObjectPart Binding)
    {
        internal IReadOnlyDictionary<string, SceneObjectFrame>? PendingChildren;
        internal bool HasAnimatedChildren;
    }

    private readonly List<Member> parts = [];
    private readonly List<Member> sharedGroups = [];
    private readonly List<WorldObject> pendingResources = [];
    private readonly Dictionary<nint, WorldObject> byAddress = [];
    private readonly Dictionary<string, WorldObjectKeyframe> offsets = new(StringComparer.Ordinal);
    private readonly SceneModelPart[] models;
    private readonly SceneObjectPart[] bindings;
    private IReadOnlyDictionary<string, SceneObjectFrame>? framesDuringCreation;
    private bool visible;
    private bool lostPart;
    private bool disposed;
    public override WorldObjectType ObjectType => WorldObjectType.BgObject;
    public override nint Address => IsValid && parts.Count != 0 ? parts[0].Object.Address : 0;
    public override bool IsValid => !disposed && !lostPart && models.Length != 0;
    internal bool IsComplete => parts.Count == models.Length;
    private bool IsReady => IsComplete && pendingResources.Count == 0;
    internal int CreatedParts => parts.Count;
    internal int TotalParts => models.Length;
    internal int ReadyParts => CreatedParts - pendingResources.Count;
    internal string? FailedResource { get; private set; }

    internal WorldModelAssembly(string path, SceneModelPart[] models, Transform root)
    {
        Path = path;
        Transform = OriginalTransform = root;
        this.models = models.ToArray();
        bindings = models.Select((model, index) => SceneObjectPart.Layout(index, model.Path, model.Position)).ToArray();
    }

    internal void CreateBatch(ref int remainingParts, ref long remainingTicks,
        Func<SceneModelPart, Transform, WorldObject> createPart, Action<nint> observe)
    {
        if (!IsValid || IsComplete || remainingParts <= 0 || remainingTicks <= 0) return;
        long start = Stopwatch.GetTimestamp();
        try
        {
            do
            {
                remainingParts--;
                CreateNext(createPart, observe);
            }
            while (IsValid && !IsComplete && remainingParts > 0 && Stopwatch.GetTimestamp() - start < remainingTicks);
        }
        finally { remainingTicks -= Stopwatch.GetTimestamp() - start; }
    }

    private void CreateNext(Func<SceneModelPart, Transform, WorldObject> createPart, Action<nint> observe)
    {
        int index = parts.Count;
        var model = models[index];
        var placed = Compose(Transform, model);
        var world = createPart(model, placed);
        var member = new Member(world, model, bindings[index]);
        parts.Add(member);
        if (model.IsSharedGroup) sharedGroups.Add(member);
        if (!world.IsValid) throw new InvalidOperationException($"Could not create model part {model.Path}.");
        if (world is BGOObject or FurnitureObject) pendingResources.Add(world);
        byAddress.Add(world.Address, world);
        observe(world.Address);
        if (world.IsVisible) world.IsVisible = false;
        if (!model.IsSharedGroup) world.SetTransform(placed);

        if (!IsComplete || !IsValid) return;
        if (framesDuringCreation is { } frames)
        {
            framesDuringCreation = null;
            ApplyParts(frames);
        }
        if (visible && IsReady) SetPartsVisible(true);
    }

    internal IReadOnlyList<SceneObjectPart> GetParts()
    {
        if (!IsComplete || sharedGroups.Count == 0) return bindings;
        var available = new List<SceneObjectPart>();
        foreach (var (world, _, binding) in parts)
        {
            available.Add(binding);
            if (world is FurnitureObject prefab)
                available.AddRange(prefab.GetModelParts().Select(part => part.Under(binding)));
        }
        return available;
    }

    internal IReadOnlyList<ScenePartPlacement> GetPartPlacements(string? partId)
    {
        if (!IsReady || !IsValid || !IsVisible) return [];
        var result = new List<ScenePartPlacement>();
        foreach (var (world, model, binding) in parts)
        {
            if (!world.IsValid || !world.IsVisible) continue;
            if (partId == null || partId == binding.Id)
            {
                var authored = new Transform { Position = model.Position, Rotation = model.Rotation, Scale = model.Scale };
                result.Add(new(binding, Transform, authored, world.GetTransform()));
                if (partId != null) break;
            }
            if (world is not FurnitureObject furniture) continue;
            string prefix = SceneObjectPart.NestedPrefix(binding);
            if (partId != null && !partId.StartsWith(prefix, StringComparison.Ordinal)) continue;
            foreach (var child in furniture.GetPartPlacements(partId?[prefix.Length..]))
                result.Add(child with { Part = child.Part.Under(binding) });
        }
        return result;
    }

    internal bool ForgetPart(nint address)
    {
        if (!byAddress.Remove(address, out var world)) return false;
        if (world is FurnitureObject prefab) prefab.ForgetNative();
        else if (world is BGOObject model) model.ForgetNative();
        lostPart = true;
        return true;
    }

    public override bool IsVisible
    {
        get => IsValid && visible;
        set
        {
            if (visible == value) return;
            visible = value;
            if (IsValid && IsReady) SetPartsVisible(value);
        }
    }

    private void SetPartsVisible(bool value)
    {
        foreach (var (world, _, _) in parts) world.IsVisible = value;
    }

    public override Transform GetTransform() => Transform;
    public override void SetTransform(Transform root)
    {
        Transform = root;
        foreach (var (world, model, binding) in parts)
            if (world.IsValid)
                world.SetTransform(Compose(root, offsets.TryGetValue(binding.Id, out var offset) ? Offset(model, offset) : model));
    }

    internal void ApplyParts(IReadOnlyDictionary<string, SceneObjectFrame> frames)
    {
        if (!IsComplete)
        {
            framesDuringCreation = frames;
            return;
        }
        if (frames.Count == 0 && offsets.Count == 0 && !sharedGroups.Any(member => member.HasAnimatedChildren)) return;
        foreach (var (world, model, binding) in parts)
        {
            if (!world.IsValid) continue;
            if (frames.TryGetValue(binding.Id, out var frame))
            {
                if (offsets.TryGetValue(binding.Id, out var last) && last.Equals(frame.Value)) continue;
                offsets[binding.Id] = frame.Value;
                world.SetTransform(Compose(Transform, Offset(model, frame.Value)));
            }
            else if (offsets.Remove(binding.Id))
                world.SetTransform(Compose(Transform, model));
        }
        foreach (var member in sharedGroups)
        {
            var pathPrefix = SceneObjectPart.NestedPrefix(member.Binding);
            var children = frames.Where(pair => pair.Key.StartsWith(pathPrefix, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key[pathPrefix.Length..], pair => pair.Value, StringComparer.Ordinal);
            if (children.Count != 0 || member.HasAnimatedChildren)
            {
                member.HasAnimatedChildren = children.Count != 0;
                member.PendingChildren = ((FurnitureObject)member.Object).ApplyModelParts(children) ? null : children;
            }
        }
    }

    internal void Update()
    {
        bool wasLoading = pendingResources.Count != 0;
        for (int i = pendingResources.Count - 1; i >= 0; i--)
        {
            var part = pendingResources[i];
            if (SceneResource(part) is >= 9 and <= 13)
            {
                FailedResource = part.Path;
                return;
            }
            if (part is BGOObject model)
            {
                model.FinishPendingPlacement();
                if (!model.IsModelReady) continue;
            }
            else if (part is FurnitureObject group && !group.IsReady()) continue;
            pendingResources.RemoveAt(i);
        }
        foreach (var member in sharedGroups)
        {
            var group = (FurnitureObject)member.Object;
            group.PrepareSceneProp();
            if (member.PendingChildren is { } frames && group.ApplyModelParts(frames))
                member.PendingChildren = null;
        }
        if (wasLoading && IsReady && visible) SetPartsVisible(true);
    }

    internal static byte? SceneResource(IWorldObject? item) => item switch
    {
        BGOObject model => model.ResourceLoadState,
        FurnitureObject group => group.ResourceLoadState,
        _ => null
    };

    internal static SceneModelPart Offset(SceneModelPart part, WorldObjectKeyframe offset) => part with
    {
        Position = part.Position + offset.Position,
        Rotation = Quaternion.Normalize(part.Rotation * offset.Rotation),
        Scale = part.Scale * offset.Scale,
    };

    internal static Transform Compose(Transform root, SceneModelPart part) =>
        ScenePartPlacement.Compose(root, new() { Position = part.Position, Rotation = part.Rotation, Scale = part.Scale });

    public override void Destroy()
    {
        if (disposed) return;
        disposed = true;
        byAddress.Clear();
        foreach (var (world, _, _) in parts)
        {
            try { world.Dispose(); }
            catch (Exception error) { SceneObjectLog.Log?.Warning(error, "Failed to release a model assembly part {Path}", world.Path); }
        }
        parts.Clear();
        sharedGroups.Clear();
        pendingResources.Clear();
        offsets.Clear();
        framesDuringCreation = null;
    }
    public override void Dispose() => Destroy();
}
