#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;

namespace TimelineRecorder.Game;

internal static class LoadedMapLayers
{
    internal readonly record struct Scene(uint Territory, uint Map, bool GPose);
    internal sealed record Identity(nint Layout, nint Resource, byte[] Name, ulong? NativeKey = null)
    {
        internal bool Matches(Identity other) => Layout == other.Layout && Name.AsSpan().SequenceEqual(other.Name) &&
            (NativeKey.HasValue && other.NativeKey.HasValue ? NativeKey == other.NativeKey : Resource == other.Resource);
    }
    internal readonly record struct Instance(uint Key, uint InstanceId, uint SubId, byte Type, bool Active)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public InstanceResources Resources { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool HasVisiblePrefabModel => Type == (byte)InstanceType.SharedGroup && Resources.VisibleModel;
    }
    internal readonly record struct InstanceResources(bool VisibleModel, bool SceneObjectReady, int Colliders, int ActiveColliders);
    internal unsafe delegate InstanceResources InstanceProbe(ILayoutInstance* instance, LayoutManager* layout, LayerManager* layer);
    internal sealed record Layer(ushort Key, ushort Group, ushort Festival, ushort Phase, IReadOnlyList<Instance> Entries)
    {
        public int Instances => Entries.Count;
        public int Active { get; init; }
    }
    internal readonly record struct Festival(ushort Id, ushort Phase);
    internal sealed record FestivalSlots(IReadOnlyList<Festival> Active, IReadOnlyList<Festival> Pending);
    internal sealed record Snapshot(long Generation, Scene Scene, string Resource, uint Filter, uint Content,
        IReadOnlyList<string> LayerResources, DateTimeOffset CapturedAt, IReadOnlyList<Layer> Layers,
        FestivalSlots LayoutFestivals, FestivalSlots? GameFestivals)
    {
        public bool LayerResourcesFromPathTable { get; init; }
        public uint? EffectiveFilterKey { get; init; }
        public uint NativeLayoutTerritory { get; init; }
    }
    internal sealed record LayerState(ushort Group, ushort Festival, ushort Phase, int Loaded, int Active);
    internal sealed record LayerChange(ushort Key, LayerState? Before, LayerState? After, IReadOnlyList<Instance> Added,
        IReadOnlyList<Instance> Removed, IReadOnlyList<Instance> ActivityChanged);
    internal sealed record Difference(string Resource, long Generation, DateTimeOffset Before, DateTimeOffset After,
        uint PreviousFilter, uint CurrentFilter, uint PreviousContent, uint CurrentContent,
        IReadOnlyList<string> AddedResources, IReadOnlyList<string> RemovedResources, IReadOnlyList<LayerChange> Layers,
        FestivalSlots PreviousLayoutFestivals, FestivalSlots CurrentLayoutFestivals,
        FestivalSlots? PreviousGameFestivals, FestivalSlots? CurrentGameFestivals);
    internal sealed record StageObservation(uint BeforeFilter, uint AfterFilter,
        IReadOnlyList<ushort> BeforeOnly, IReadOnlyList<ushort> AfterOnly, int StableActiveLayers);

    internal static unsafe bool IsCurrent(Identity identity) => IsCurrent(World(), identity);

    internal static unsafe bool IsCurrent(LayoutWorld* world, Identity identity)
    {
        var layout = CurrentLayout(world);
        if (layout == null || (nint)layout != identity.Layout) return false;
        if (identity.NativeKey is { } key && FindActiveKey(world, layout) != key) return false;
        var resource = layout->LvbResourceHandle;
        return resource == null ? identity.NativeKey.HasValue :
            (identity.NativeKey.HasValue || (nint)resource == identity.Resource) &&
            resource->FileName.AsSpan().SequenceEqual(identity.Name);
    }

    internal static unsafe Snapshot? Read(Scene scene, long generation, out Identity? identity, string? validatedCandidate = null,
        InstanceProbe? probe = null) =>
        Read(World(), scene, generation, out identity, validatedCandidate, probe);

    internal static unsafe Snapshot? Read(LayoutWorld* world, Scene scene, long generation, out Identity? identity,
        string? validatedCandidate = null, InstanceProbe? probe = null)
    {
        identity = null;
        if (ReadIdentity(world, out var layoutIdentity, validatedCandidate) is not { } path || layoutIdentity == null) return null;
        var layout = (LayoutManager*)layoutIdentity.Layout;
        var checkedKey = layoutIdentity.NativeKey;

        var layers = new List<Layer>();
        var resources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int resourceEntries = 0;
        foreach (var handle in layout->LayerGroupResourceHandles)
        {
            if (++resourceEntries > 1024) return null;
            if (handle.Value != null && ResourcePath(handle.Value->FileName.AsSpan(), ".lgb") is { } lgb)
                resources.Add(lgb);
        }
        bool useRegisteredGroups = resources.Count == 0 && checkedKey.HasValue && HasBoundedPathTable(layout);
        if (useRegisteredGroups)
        {
            foreach (var entry in layout->ResourcePaths.Strings)
                if (entry.Value != null && ResourcePath(RegisteredName(entry.Value), ".lgb") is { } lgb)
                    resources.Add(lgb);
        }
        int total = 0;
        foreach (var entry in layout->Layers)
        {
            var layer = entry.Item2.Value;
            if (layers.Count >= 4096 || layer == null) return null;
            var instances = new List<Instance>();
            int active = 0;
            foreach (var candidate in layer->Instances)
            {
                var instance = candidate.Item2.Value;
                if (++total > 250_000 || instance == null || instance->Layer != layer || instance->Layout != layout)
                    return null;
                bool enabled = instance->IsActive;
                if (enabled) active++;
                instances.Add(new Instance(candidate.Item1, instance->Id.InstanceKey, instance->SubId, (byte)instance->Id.Type, enabled)
                {
                    Resources = enabled && probe != null ? probe(instance, layout, layer) : default
                });
            }
            layers.Add(new(entry.Item1, layer->LayerGroupId, layer->FestivalId, layer->FestivalSubId, instances.ToArray()) { Active = active });
        }
        var effectiveFilter = ReadEffectiveFilter(layout);
        uint nativeLayoutTerritory = layout->TerritoryTypeId;
        if (!IsCurrent(world, layoutIdentity)) return null;
        var layoutFestivals = new FestivalSlots(ReadFestivalSlots(layout->ActiveFestivals), ReadFestivalSlots(layout->NewFestivals));
        var game = GameMain.Addresses.Instance.Value == 0 ? null : GameMain.Instance();
        var gameFestivals = game == null ? null :
            new FestivalSlots(ReadFestivalSlots(game->ActiveFestivals), ReadFestivalSlots(game->QueuedFestivals));
        identity = layoutIdentity;
        return new(generation, scene, path, layout->LayerFilterKey, layout->CfcId, resources.ToArray(), DateTimeOffset.UtcNow,
            layers.ToArray(), layoutFestivals, gameFestivals)
        {
            LayerResourcesFromPathTable = useRegisteredGroups,
            EffectiveFilterKey = effectiveFilter,
            NativeLayoutTerritory = nativeLayoutTerritory
        };
    }

    private static unsafe uint? ReadEffectiveFilter(LayoutManager* layout)
    {
        var count = layout->Filters.LongCount;
        if (count is < 1 or > 1024 || layout->Filters.WithOps.Tree.Head == null) return null;
        uint territory = layout->TerritoryTypeId;
        uint content = layout->CfcId;
        uint key = layout->LayerFilterKey;
        if (territory == 0 && key == 0) return null;

        uint? territoryMatch = null;
        int visited = 0;
        foreach (var entry in layout->Filters)
        {
            var filter = entry.Item2.Value;
            if (++visited > count || filter == null) return null;
            if (territory == 0)
            {
                if (entry.Item1 == key) return filter->Key;
            }
            else
            {
                if (content != 0 && filter->CfcId == content) return filter->Key;
                if (filter->TerritoryTypeId == territory) territoryMatch ??= filter->Key;
            }
        }
        return visited == count ? territoryMatch : null;
    }

    internal static unsafe string? ActiveResource(string? candidate, out Identity? identity) =>
        ReadIdentity(World(), out identity, candidate);

    private static unsafe string? ReadIdentity(LayoutWorld* world, out Identity? identity, string? candidate)
    {
        identity = null;
        var layout = CurrentLayout(world);
        if (layout == null) return null;
        var resource = layout->LvbResourceHandle;
        var key = FindActiveKey(world, layout);
        var name = resource == null ? RegisteredLvbName(layout, key) : resource->FileName.AsSpan();
        var path = ResourcePath(name, ".lvb");
        if (path == null && resource == null && key is { } registeredKey && candidate is { Length: > 0 and <= 2048 })
        {
            // A sheet name is only a candidate until the current native table
            // independently confirms its CRC and the active layout pointer.
            byte[] fallback = Encoding.UTF8.GetBytes(candidate);
            if (PathCrc32(fallback) == (uint)(registeredKey >> 32))
            {
                name = fallback;
                path = ResourcePath(name, ".lvb");
            }
        }
        if (path == null) return null;
        ulong? checkedKey = key is { } layoutKey && PathCrc32(name) == (uint)(layoutKey >> 32) ? layoutKey : null;
        identity = new Identity((nint)layout, (nint)resource, name.ToArray(), checkedKey);

        return path;
    }

    private static Festival[] ReadFestivalSlots(ReadOnlySpan<GameMain.Festival> slots)
    {
        var copy = new Festival[slots.Length];
        for (int i = 0; i < slots.Length; i++) copy[i] = new(slots[i].Id, slots[i].Phase);
        return copy;
    }

    private static unsafe LayoutWorld* World() =>
        LayoutWorld.Addresses.Instance.Value == 0 ? null : LayoutWorld.Instance();

    private static unsafe LayoutManager* CurrentLayout(LayoutWorld* world)
    {
        var layout = world != null ? world->ActiveLayout : null;
        return layout != null && layout != world->PrefetchLayout && layout->InitState == 7 &&
            !layout->InsideFestivalTransitionLayerUpdate ? layout : null;
    }

    // An initialized native layout can release the LVB handle while keeping the real paths and layout key.
    private static unsafe ReadOnlySpan<byte> RegisteredLvbName(LayoutManager* layout, ulong? key)
    {
        if (!key.HasValue || !HasBoundedPathTable(layout)) return default;
        ReadOnlySpan<byte> match = default;
        foreach (var entry in layout->ResourcePaths.Strings)
        {
            if (entry.Value == null) continue;
            var name = RegisteredName(entry.Value);
            if (!name.EndsWith(".lvb"u8) || PathCrc32(name) != (uint)(key.Value >> 32)) continue;
            if (!match.IsEmpty && !match.SequenceEqual(name)) return default;
            match = name;
        }
        return match;
    }

    private static unsafe bool HasBoundedPathTable(LayoutManager* layout) =>
        layout->ResourcePaths.Strings.LongCount is > 0 and <= 1024;

    private static unsafe ReadOnlySpan<byte> RegisteredName(RefCountedString* entry)
    {
        var data = entry->Data;
        int terminator = data.IndexOf((byte)0);
        return terminator > 0 ? data[..terminator] : default;
    }

    internal static uint PathCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
        }
        return ~crc;
    }

    internal static unsafe ulong? FindActiveKey(LayoutWorld* world, LayoutManager* layout)
    {
        long count = world->LoadedLayouts.LongCount;
        if (count is < 1 or > 64 || world->LoadedLayouts.WithOps.Tree.Head == null) return null;
        ulong? found = null;
        int visited = 0;
        foreach (var pair in world->LoadedLayouts)
        {
            if (++visited > count) return null;
            if (pair.Item2.Value != layout) continue;
            ulong key = pair.Item1;
            if (found.HasValue || key >> 32 == 0 || (uint)key != layout->TerritoryTypeId)
                return null;
            found = key;
        }
        return visited == count ? found : null;
    }

    private static string? ResourcePath(ReadOnlySpan<byte> name, string extension)
    {
        if (name.Length is < 7 or > 2048 || name.Contains((byte)0)) return null;
        var path = Encoding.UTF8.GetString(name).Replace('\\', '/');
        return path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    internal static Difference? Compare(Snapshot before, Snapshot after)
    {
        if (before.Generation != after.Generation || before.Scene != after.Scene ||
            !StringComparer.OrdinalIgnoreCase.Equals(before.Resource, after.Resource)) return null;
        var beforeLayers = before.Layers.ToDictionary(layer => layer.Key);
        var afterLayers = after.Layers.ToDictionary(layer => layer.Key);
        var changes = new List<LayerChange>();
        foreach (ushort key in beforeLayers.Keys.Union(afterLayers.Keys).Order())
        {
            var oldLayer = beforeLayers.GetValueOrDefault(key);
            var newLayer = afterLayers.GetValueOrDefault(key);
            var previous = State(oldLayer);
            var current = State(newLayer);
            var oldEntries = (oldLayer?.Entries ?? []).ToDictionary(IdentityOf);
            var added = new List<Instance>();
            var activity = new List<Instance>();
            foreach (var item in newLayer?.Entries ?? [])
            {
                if (!oldEntries.Remove(IdentityOf(item), out var oldItem)) added.Add(item);
                else if (item.Active != oldItem.Active) activity.Add(item);
            }
            if (previous != current || added.Count != 0 || oldEntries.Count != 0 || activity.Count != 0)
                changes.Add(new(key, previous, current, added, oldEntries.Values.ToArray(), activity));
        }
        return new(after.Resource, after.Generation, before.CapturedAt, after.CapturedAt, before.Filter, after.Filter,
            before.Content, after.Content, after.LayerResources.Except(before.LayerResources, StringComparer.OrdinalIgnoreCase).ToArray(),
            before.LayerResources.Except(after.LayerResources, StringComparer.OrdinalIgnoreCase).ToArray(), changes,
            before.LayoutFestivals, after.LayoutFestivals, before.GameFestivals, after.GameFestivals);

        static (uint Key, uint Id, uint SubId, byte Type) IdentityOf(Instance item) => (item.Key, item.InstanceId, item.SubId, item.Type);
        static LayerState? State(Layer? layer) => layer == null ? null :
            new(layer.Group, layer.Festival, layer.Phase, layer.Instances, layer.Active);
    }

    internal static StageObservation? FindStageObservation(Snapshot layout, Difference? difference)
    {
        if (difference == null || difference.Generation != layout.Generation || difference.After != layout.CapturedAt ||
            !StringComparer.OrdinalIgnoreCase.Equals(difference.Resource, layout.Resource) ||
            difference.CurrentFilter != layout.Filter || difference.CurrentContent != layout.Content ||
            difference.PreviousFilter == difference.CurrentFilter || difference.PreviousContent != difference.CurrentContent ||
            difference.AddedResources.Count != 0 || difference.RemovedResources.Count != 0 ||
            !SameFestivals(difference.PreviousLayoutFestivals, difference.CurrentLayoutFestivals) ||
            !SameFestivals(difference.PreviousGameFestivals, difference.CurrentGameFestivals)) return null;

        var beforeOnly = new List<ushort>();
        var afterOnly = new List<ushort>();
        foreach (var change in difference.Layers)
        {
            if (change.Before is not { Festival: 0, Loaded: > 0 } before ||
                change.After is not { Festival: 0, Loaded: > 0 } after ||
                before.Group != after.Group || before.Loaded != after.Loaded ||
                change.Added.Count != 0 || change.Removed.Count != 0 ||
                change.ActivityChanged.Count != before.Loaded) return null;
            if (before.Active == before.Loaded && after.Active == 0) beforeOnly.Add(change.Key);
            else if (before.Active == 0 && after.Active == after.Loaded) afterOnly.Add(change.Key);
            else return null;
        }
        if (beforeOnly.Count == 0 || afterOnly.Count == 0) return null;
        var changedKeys = difference.Layers.Select(change => change.Key).ToHashSet();
        int stableActive = layout.Layers.Count(layer => layer.Active > 0 && !changedKeys.Contains(layer.Key));
        return new(difference.PreviousFilter, difference.CurrentFilter, beforeOnly.ToArray(), afterOnly.ToArray(), stableActive);

        static bool SameFestivals(FestivalSlots? first, FestivalSlots? second) =>
            first == null || second == null ? first == second :
                first.Active.SequenceEqual(second.Active) && first.Pending.SequenceEqual(second.Pending);
    }
}
