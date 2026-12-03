#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;
using Brio.Resources.Extra;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using TimelineRecorder.Timeline;
using LayoutTransform = Lumina.Data.Parsing.Common.Transformation;

namespace TimelineRecorder.Game;

internal sealed partial class WorldModelMapCatalog
{
    private const float PlacementDistanceSquared = 0.000001f;
    private const float PlacementRotationDot = 0.999999f;
    private const int CompletedQueryLimit = 32;
    private const int CompletedPlacementLimit = 65_536;
    internal sealed record Map(string Root, string Code, string Name, string[] Aliases, string[] Layouts)
    {
        internal string Label { get; } = $"{Name} [{Code}]";

        internal bool Matches(ReadOnlySpan<char> search)
        {
            if (Root.AsSpan().Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string alias in Aliases)
                if (alias.AsSpan().Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    internal sealed record NativeGroup(string Path, int DistinctModels)
    {
        internal string Name => WorldModelNames.SharedGroupName(Path);
        internal string[] SourceMaps { get; init; } = [];
    }
    internal sealed record LayoutGroup(string Name, string Source, SceneModelPart[] Parts, bool IsPlacement = false,
        bool IsVerified = false)
    {
        internal bool HasExplicitDoorState { get; } = Parts.Any(part => part.InitialDoorState != SceneModelDoorState.Automatic);
        internal string? SourceMap { get; init; }
    }
    private readonly record struct PlacedAsset(LayerCommon.InstanceObject Instance, string Path);
    private sealed record MixedPlacement(string Layer, string Source, PlacedAsset SharedGroup, PlacedAsset[] Models);
    private sealed record AssemblyDirectory(FrozenDictionary<string, Map[]> MapsByModel,
        FrozenDictionary<string, string[]> VerifiedNamesByModel);
    private sealed record CompletedQuery(string Path, NativeGroup[] Groups, LayoutGroup[] Layouts, long Placements);
    internal sealed record ModelContext(string? GroupName, string? LayerCategory, string[] LayoutNames);
    internal sealed record References(HashSet<string> Paths,
        Dictionary<string, NativeGroup[]> GroupsByModel, string[] UnreadableFiles,
        Dictionary<string, LayoutGroup[]>? LayersByModel = null,
        Dictionary<string, ModelContext>? ContextByModel = null);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Map?> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Map> mapRoots;
    private readonly GameDataProvider data;
    private readonly SemaphoreSlim assemblyDirectoryGate = new(1, 1);
    private readonly Dictionary<string, LinkedListNode<CompletedQuery>> completedQueries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CompletedQuery> completedQueryOrder = new();
    private long completedPlacements;
    private Dictionary<string, List<Map>>? pendingAssemblySources = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HashSet<string>>? pendingAssemblyNames = new(StringComparer.OrdinalIgnoreCase);
    private volatile AssemblyDirectory? assemblyDirectory;
    private int indexedMaps;

    internal WorldModelMapCatalog(GameDataProvider data)
    {
        this.data = data;
        Maps = data.GetExcelSheet<TerritoryType>()
            .Select(row => (Row: row, Background: row.Bg.ExtractText()))
            .Where(item => item.Background.Contains("/level/", StringComparison.Ordinal))
            .GroupBy(item => "bg/" + item.Background[..item.Background.LastIndexOf("/level/", StringComparison.Ordinal)], StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var aliases = group.SelectMany(item => new[]
                    {
                        item.Row.PlaceName.ValueNullable?.Name.ExtractText(),
                        item.Row.PlaceNameZone.ValueNullable?.Name.ExtractText(),
                        item.Row.PlaceNameRegion.ValueNullable?.Name.ExtractText(),
                        item.Row.Name.ExtractText(),
                    })
                    .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();
                var code = group.Key[(group.Key.LastIndexOf('/') + 1)..];
                var name = group.Select(item => item.Row.PlaceName.ValueNullable?.Name.ExtractText())
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? code;
                var layouts = group.Select(item => $"bg/{item.Background}.lvb").Distinct().ToArray();
                return new Map(group.Key, code, name, aliases, layouts);
            })
            .OrderBy(map => map.Name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), false))
            .ThenBy(map => map.Root, StringComparer.Ordinal)
            .ToArray();

        mapRoots = Maps.ToDictionary(map => map.Root, StringComparer.OrdinalIgnoreCase);
    }

    internal IReadOnlyList<Map> Maps { get; }
    internal Map? Owner(string path) => owners.GetOrAdd(path, static (key, roots) => FindOwner(key, roots), mapRoots);
    internal bool AssemblyDirectoryReady => assemblyDirectory != null;
    internal int IndexedMaps => Volatile.Read(ref indexedMaps);
    internal IReadOnlyList<Map> AssemblyMaps(string path) => assemblyDirectory?.MapsByModel.GetValueOrDefault(path) ?? [];
    internal IReadOnlyList<string> VerifiedAssemblyNames(string path) =>
        assemblyDirectory?.VerifiedNamesByModel.GetValueOrDefault(path) ?? [];
    internal IEnumerable<string> AssemblyModelPaths => assemblyDirectory is { } ready ? ready.MapsByModel.Keys : [];

    internal async Task BuildAssemblyDirectoryAsync(CancellationToken cancellation)
    {
        if (AssemblyDirectoryReady) return;
        await assemblyDirectoryGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (assemblyDirectory != null) return;
            var cache = CacheIdentity();
            if (indexedMaps == 0 && ReadCachedDirectory(cache, cancellation)) return;
            var directory = pendingAssemblySources!;
            var namesByModel = pendingAssemblyNames!;
            for (int i = indexedMaps; i < Maps.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var map = Maps[i];
                var references = await ReadMapReferencesAsync(map, null, cancellation, includeContext: false).ConfigureAwait(false);
                if (references.UnreadableFiles.Any(data.FileExists)) canSaveDirectory = false;
                var modelPaths = references.GroupsByModel.Keys.Concat(references.LayersByModel?.Keys.AsEnumerable() ?? []);
                foreach (string path in modelPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!directory.TryGetValue(path, out var sources)) directory.Add(path, sources = []);
                    sources.Add(map);
                    if (references.LayersByModel?.GetValueOrDefault(path) is not { } groups) continue;
                    foreach (var group in groups)
                    {
                        if (!group.IsVerified) continue;
                        if (!namesByModel.TryGetValue(path, out var names)) namesByModel.Add(path, names = new(StringComparer.Ordinal));
                        names.Add(group.Name);
                    }
                }
                Volatile.Write(ref indexedMaps, i + 1);
            }
            assemblyDirectory = new(
                directory.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
                namesByModel.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.Order(StringComparer.Ordinal).ToArray(),
                    StringComparer.OrdinalIgnoreCase));
            pendingAssemblySources = null;
            pendingAssemblyNames = null;
            if (canSaveDirectory) WriteCachedDirectory(cache, cancellation);
        }
        finally { assemblyDirectoryGate.Release(); }
    }

    internal async Task<(NativeGroup[] Groups, LayoutGroup[] Layouts)> FindAssembliesAsync(string path, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) return ([], []);
        // A catalog belongs to one game data instance. Completed lookups can be reused across picker selections.
        lock (completedQueries)
        {
            if (completedQueries.TryGetValue(path, out var cached))
            {
                completedQueryOrder.Remove(cached);
                completedQueryOrder.AddLast(cached);
                return (cached.Value.Groups, cached.Value.Layouts);
            }
        }
        if (!data.FileExists(path)) return ([], []);
        await BuildAssemblyDirectoryAsync(cancellation).ConfigureAwait(false);
        var modelOwner = Owner(path);
        var sourceName = WorldModelNames.FindVerified(path)?.Map;
        var candidates = AssemblyMaps(path).OrderByDescending(map => map == modelOwner)
            .ThenByDescending(map => map.Name == sourceName);

        var groups = new Dictionary<string, NativeGroup>(StringComparer.OrdinalIgnoreCase);
        var layouts = new Dictionary<string, LayoutGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            var references = await ReadMapReferencesAsync(map, path, cancellation, includeContext: false).ConfigureAwait(false);
            if (references.GroupsByModel.TryGetValue(path, out var native))
                foreach (var group in native)
                    groups[group.Path] = groups.TryGetValue(group.Path, out var previous)
                        ? previous with { SourceMaps = [.. previous.SourceMaps, map.Label] } : group;
            if (references.LayersByModel?.GetValueOrDefault(path) is { } original)
                foreach (var layout in original) layouts.TryAdd(layout.Source, layout);
        }
        cancellation.ThrowIfCancellationRequested();
        var result = new CompletedQuery(path, groups.Values.ToArray(), layouts.Values.ToArray(),
            layouts.Values.Sum(layout => (long)layout.Parts.Length));
        RetainCompletedQuery(result);
        return (result.Groups, result.Layouts);
    }

    private void RetainCompletedQuery(CompletedQuery result)
    {
        if (result.Placements > CompletedPlacementLimit) return;
        lock (completedQueries)
        {
            if (completedQueries.ContainsKey(result.Path)) return;
            while (completedQueries.Count >= CompletedQueryLimit ||
                completedPlacements + result.Placements > CompletedPlacementLimit)
            {
                var oldest = completedQueryOrder.First!;
                completedQueryOrder.RemoveFirst();
                completedQueries.Remove(oldest.Value.Path);
                completedPlacements -= oldest.Value.Placements;
            }
            completedQueries.Add(result.Path, completedQueryOrder.AddLast(result));
            completedPlacements += result.Placements;
        }
    }

    private static Map? FindOwner(string path, Dictionary<string, Map> roots)
    {
        for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            if (roots.TryGetValue(path[..slash], out var map))
                return map;
        return null;
    }

    internal static bool IsShared(string path) =>
        path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/common/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/shared/", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bbg(?:common)?/[a-z0-9_./-]+\.lgb\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LayerPath();

    [GeneratedRegex(@"(?:^|_)dst[0-9]*(?:_|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DistantSceneryLayer();

    internal Task<References> ReadReferencesAsync(Map map, CancellationToken cancellation = default) =>
        ReadMapReferencesAsync(map, null, cancellation);

    private async Task<References> ReadMapReferencesAsync(Map map, string? target, CancellationToken cancellation,
        bool includeContext = true)
    {
        var queued = new HashSet<string>(map.Layouts, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(map.Layouts);
        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var membersByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var membersAtOrigin = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var mixedPlacements = new Dictionary<string, List<MixedPlacement>>(StringComparer.OrdinalIgnoreCase);
        var layoutsByModel = new Dictionary<string, List<LayoutGroup>>(StringComparer.OrdinalIgnoreCase);
        var namesByModel = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<string>();

        void Enqueue(string path)
        {
            if (queued.Add(path)) queue.Enqueue(path);
        }

        void IndexLayout(LayoutGroup assembly)
        {
            assembly = assembly with { SourceMap = map.Label };
            foreach (string asset in assembly.Parts.Select(part => part.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!layoutsByModel.TryGetValue(asset, out var layouts)) layoutsByModel.Add(asset, layouts = []);
                layouts.Add(assembly);
            }
        }

        void ReadInstances(LayerCommon.Layer layer, HashSet<string>? groupMembers = null, HashSet<string>? atOrigin = null)
        {
            foreach (var item in layer.InstanceObjects)
            {
                switch (item.Object)
                {
                    case LayerCommon.BGInstanceObject { AssetPath: { } path } when path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase):
                        var model = PathData.Normalize(path);
                        models.Add(model);
                        groupMembers?.Add(model);
                        if (atOrigin != null && IsLocalOrigin(item.Transform)) atOrigin.Add(model);
                        if (includeContext && !string.IsNullOrWhiteSpace(layer.Name))
                        {
                            if (!namesByModel.TryGetValue(model, out var names)) namesByModel.Add(model, names = []);
                            names.Add(layer.Name);
                        }
                        break;
                    case LayerCommon.SharedGroupInstanceObject { AssetPath: { } path } when path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase):
                        var group = PathData.Normalize(path);
                        groupMembers?.Add(group);
                        if (atOrigin != null && IsLocalOrigin(item.Transform)) atOrigin.Add(group);
                        Enqueue(group);
                        break;
                }
            }
        }

        while (queue.TryDequeue(out var path))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".lvb":
                        if (await data.GetFileAsync<FileResource>(path, cancellation).ConfigureAwait(false) is not { } layout)
                        {
                            unreadable.Add(path);
                            break;
                        }
                        foreach (Match match in LayerPath().Matches(Encoding.ASCII.GetString(layout.Data)))
                            Enqueue(PathData.Normalize(match.Value));
                        break;
                    case ".lgb":
                        if (await data.GetFileAsync<LgbFile>(path, cancellation).ConfigureAwait(false) is not { } layerFile)
                        {
                            unreadable.Add(path);
                            break;
                        }
                        foreach (var assembly in CreateGroupsFromLayers(layerFile.Layers, path)) IndexLayout(assembly);
                        foreach (var layer in layerFile.Layers)
                        {
                            ReadInstances(layer);
                            foreach (var mixed in ReadMixedPlacements(layer, path))
                            {
                                if (!mixedPlacements.TryGetValue(mixed.SharedGroup.Path, out var placements))
                                    mixedPlacements.Add(mixed.SharedGroup.Path, placements = []);
                                placements.Add(mixed);
                            }
                            if (target != null && WorldModelNames.VerifiedLayouts(path, layer.LayerId).Length == 0 &&
                                !layer.InstanceObjects.Any(item => item.Object is LayerCommon.BGInstanceObject bg &&
                                    string.Equals(bg.AssetPath, target, StringComparison.OrdinalIgnoreCase))) continue;
                            foreach (var assembly in CreateLayoutGroups(map, layer, path)) IndexLayout(assembly);
                        }
                        break;
                    case ".sgb":
                        if (await data.GetFileAsync<SgbFile>(path, cancellation).ConfigureAwait(false) is not { } groupFile)
                        {
                            unreadable.Add(path);
                            break;
                        }
                        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var atOrigin = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var group in groupFile.LayerGroups)
                            foreach (var layer in group.Layers)
                                ReadInstances(layer, members, atOrigin);
                        membersByGroup.Add(path, members);
                        membersAtOrigin.Add(path, atOrigin);
                        break;
                }
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested)
            {
                unreadable.Add(path);
                SceneObjectLog.Debug($"World model layout {path}: {error.Message}");
            }
        }

        var groupsByModel = new Dictionary<string, List<NativeGroup>>(StringComparer.OrdinalIgnoreCase);
        if (target != null && !models.Contains(target))
            return new References(models, new(StringComparer.OrdinalIgnoreCase), unreadable.ToArray());
        models.RemoveWhere(path => !data.FileExists(path));
        foreach (var root in membersByGroup.Keys)
        {
            cancellation.ThrowIfCancellationRequested();
            var assembled = ResolveModels(root, membersByGroup, models);
            if (mixedPlacements.TryGetValue(root, out var placements))
            {
                var atOrigin = ResolveModels(root, membersAtOrigin, models);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var placement in placements)
                {
                    var loose = placement.Models.Where(model => !atOrigin.Contains(model.Path)).ToArray();
                    if (loose.Length == 0 || (target != null && !assembled.Contains(target) &&
                        !loose.Any(model => string.Equals(model.Path, target, StringComparison.OrdinalIgnoreCase)))) continue;
                    var rootInstance = placement.SharedGroup.Instance;
                    var doorState = ReadDoorState(rootInstance);
                    string signature = $"{doorState}\n{string.Join('\n', loose.Select(model => model.Path).Order(StringComparer.OrdinalIgnoreCase))}";
                    if (seen.Contains(signature)) continue;
                    string name = WorldModelNames.MixedPlacementName(map.Code, placement.Layer, root) ??
                        $"{map.Name} · {WorldModelNames.SharedGroupName(root)}（{placement.Layer}）";
                    name += doorState switch
                    {
                        SceneModelDoorState.Open => "（门已开启）",
                        SceneModelDoorState.Closed => "（门已关闭）",
                        _ => "",
                    };
                    var parts = loose.Select(model => model.Instance).Prepend(rootInstance).ToArray();
                    if (BuildLayout(parts, name, $"{placement.Source} · {placement.Layer} · 模型与共享组 · {rootInstance.InstanceId}",
                        Position(rootInstance.Transform), requireOneFamily: false) is not { } mixed) continue;
                    seen.Add(signature);
                    IndexLayout(mixed with { IsPlacement = true });
                }
            }
            var group = new NativeGroup(root, assembled.Count) { SourceMaps = [map.Label] };
            foreach (var model in assembled)
            {
                if (target != null && !string.Equals(model, target, StringComparison.OrdinalIgnoreCase)) continue;
                if (!groupsByModel.TryGetValue(model, out var groups)) groupsByModel.Add(model, groups = []);
                groups.Add(group);
            }
        }
        var contexts = new Dictionary<string, ModelContext>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in target == null ? models : [target])
        {
            if (groupsByModel.TryGetValue(model, out var groups))
                foreach (var group in groups)
                {
                    if (!layoutsByModel.TryGetValue(group.Path, out var assemblies)) continue;
                    if (!layoutsByModel.TryGetValue(model, out var layouts)) layoutsByModel.Add(model, layouts = []);
                    foreach (var assembly in assemblies)
                        if (!layouts.Contains(assembly)) layouts.Add(assembly);
                }
            if (!includeContext) continue;
            var groupCategory = UnambiguousCategory(groupsByModel.GetValueOrDefault(model)?
                .Select(group => WorldModelNames.ClassifySharedGroup(group.Path)));
            string[] layers = namesByModel.TryGetValue(model, out var names) ? names.Order(StringComparer.Ordinal).ToArray() : [];
            contexts.Add(model, new(groupCategory, UnambiguousCategory(layers.Select(WorldModelNames.ClassifyLayer)), layers));
        }
        return new References(models, groupsByModel.ToDictionary(pair => pair.Key,
            pair => pair.Value.OrderBy(group => group.Path != WorldModelNames.GrationWithEffects)
                .ThenBy(group => group.DistinctModels).ThenBy(group => group.Path, StringComparer.Ordinal).ToArray(),
            StringComparer.OrdinalIgnoreCase), unreadable.ToArray(),
            layoutsByModel.ToDictionary(pair => pair.Key, pair => pair.Value.OrderByDescending(layout => layout.IsVerified)
                .ThenByDescending(layout => layout.Parts.Any(part => part.IsSharedGroup))
                .ThenByDescending(layout => layout.IsPlacement).ToArray(),
                StringComparer.OrdinalIgnoreCase),
            contexts);
    }

    private static string? UnambiguousCategory(IEnumerable<string?>? categories) =>
        categories?.OfType<string>().Distinct().Take(2).ToArray() is [var name] ? name : null;

    private static HashSet<string> ResolveModels(string root, Dictionary<string, HashSet<string>> groups, HashSet<string> models)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var member))
        {
            if (!visited.Add(member)) continue;
            if (models.Contains(member)) result.Add(member);
            else if (groups.TryGetValue(member, out var children))
                foreach (var child in children) pending.Push(child);
        }
        return result;
    }

    private static IEnumerable<MixedPlacement> ReadMixedPlacements(LayerCommon.Layer layer, string source)
    {
        // Detached scene objects keep the original door state. A bound movement path still belongs to its source map.
        var groups = layer.InstanceObjects.Where(item => item.Object is LayerCommon.SharedGroupInstanceObject group &&
            group.InitialDoorState is DoorState.Auto or DoorState.Open or DoorState.Closed && group.BoundCLientPathInstanceId == 0 &&
            group.AssetPath?.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) == true).ToArray();
        if (groups.Length == 0) yield break;

        var models = layer.InstanceObjects.Where(item => item.Object is LayerCommon.BGInstanceObject bg &&
            bg.AssetPath?.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) == true)
            .Select(item => new PlacedAsset(item, PathData.Normalize(((LayerCommon.BGInstanceObject)item.Object).AssetPath)))
            .ToLookup(model => SharedPlacementStem(model.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var item in groups)
        {
            string path = PathData.Normalize(((LayerCommon.SharedGroupInstanceObject)item.Object).AssetPath);
            string stem = SharedPlacementStem(path);
            if (stem.Length == 0) continue;
            var coincident = models[stem].Where(model => SamePlacement(item.Transform, model.Instance.Transform)).ToArray();
            if (coincident.Length != 0) yield return new(layer.Name, source, new(item, path), coincident);
        }
    }

    private static string SharedPlacementStem(string path)
    {
        string file = System.IO.Path.GetFileNameWithoutExtension(path);
        if (path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase))
        {
            if (!file.StartsWith("sgbg_", StringComparison.OrdinalIgnoreCase)) return "";
            file = file[5..];
        }
        if (file.Length > 2 && char.IsAsciiLetter(file[^1]) && char.IsAsciiDigit(file[^2])) return file[..^1];
        return file;
    }

    private static Vector3 Position(LayoutTransform t) => new(t.Translation.X, t.Translation.Y, t.Translation.Z);

    private static Quaternion Rotation(LayoutTransform t) =>
        Quaternion.CreateFromYawPitchRoll(t.Rotation.Y, t.Rotation.X, t.Rotation.Z);

    private static Vector3 Scale(LayoutTransform t) => new(t.Scale.X, t.Scale.Y, t.Scale.Z);

    private static SceneModelDoorState ReadDoorState(LayerCommon.InstanceObject instance) =>
        instance.Object is LayerCommon.SharedGroupInstanceObject group ? group.InitialDoorState switch
        {
            DoorState.Open => SceneModelDoorState.Open,
            DoorState.Closed => SceneModelDoorState.Closed,
            _ => SceneModelDoorState.Automatic,
        } : SceneModelDoorState.Automatic;

    private static bool IsLocalOrigin(LayoutTransform t) => Position(t).LengthSquared() <= PlacementDistanceSquared &&
        Vector3.DistanceSquared(Vector3.One, Scale(t)) <= PlacementDistanceSquared && MathF.Abs(Rotation(t).W) >= PlacementRotationDot;

    private static bool SamePlacement(LayoutTransform left, LayoutTransform right) =>
        Vector3.DistanceSquared(Position(left), Position(right)) <= PlacementDistanceSquared &&
        Vector3.DistanceSquared(Scale(left), Scale(right)) <= PlacementDistanceSquared &&
        MathF.Abs(Quaternion.Dot(Rotation(left), Rotation(right))) >= PlacementRotationDot;

    private IEnumerable<LayoutGroup> CreateGroupsFromLayers(LayerCommon.Layer[] layers, string source)
    {
        foreach (var layout in WorldModelNames.VerifiedLayerAssemblies(source))
        {
            var members = new List<LayerCommon.InstanceObject>();
            var names = new List<string>();
            foreach (var slice in layout.Layers)
            {
                var layer = layers.SingleOrDefault(layer => layer.LayerId == slice.LayerId);
                if (layer.InstanceObjects == null) break;
                var parts = layer.InstanceObjects.Where(item =>
                    item.Object is LayerCommon.BGInstanceObject or LayerCommon.SharedGroupInstanceObject &&
                    (slice.Members == null || slice.Members.Contains(item.InstanceId))).ToArray();
                if (parts.Length != slice.Placements) break;
                names.Add(layer.Name);
                members.AddRange(parts);
            }
            if (names.Count != layout.Layers.Length) continue;
            var anchor = members.SingleOrDefault(item => item.InstanceId == layout.Anchor);
            if (anchor.InstanceId != layout.Anchor) continue;
            var translation = anchor.Transform.Translation;
            if (BuildLayout(members.ToArray(), layout.Name, $"{source} · {string.Join(" + ", names)} · {layout.Anchor}",
                new(translation.X, translation.Y, translation.Z), requireOneFamily: false, allowRepeatedAsset: true) is { } assembly)
                yield return assembly with { IsVerified = true };
        }
    }

    private IEnumerable<LayoutGroup> CreateLayoutGroups(Map map, LayerCommon.Layer layer, string source)
    {
        if (string.IsNullOrWhiteSpace(layer.Name) || layer.InstanceObjects.Length < 2) yield break;
        string originalSource = $"{source} · {layer.Name}";
        var instances = layer.InstanceObjects.Where(item => item.Object is LayerCommon.BGInstanceObject).ToArray();
        var verified = WorldModelNames.VerifiedLayouts(source, layer.LayerId);
        var verifiedMembers = new HashSet<uint>();
        if (verified.Length != 0)
        {
            foreach (var layout in verified)
            {
                var subset = instances;
                Vector3? origin = null;
                if (layout.Anchor != 0)
                {
                    var anchor = instances.SingleOrDefault(item => item.InstanceId == layout.Anchor);
                    if (anchor.InstanceId != layout.Anchor) continue;
                    var translation = anchor.Transform.Translation;
                    var center = new Vector2(translation.X, translation.Z);
                    float radiusSquared = layout.Radius * layout.Radius;
                    subset = layout.Members is { } members
                        ? layer.InstanceObjects.Where(item => members.Contains(item.InstanceId)).ToArray()
                        : instances.Where(item => Vector2.DistanceSquared(center,
                            new(item.Transform.Translation.X, item.Transform.Translation.Z)) <= radiusSquared).ToArray();
                    origin = new Vector3(translation.X, translation.Y, translation.Z);
                }
                if (subset.Length == layout.Placements &&
                    BuildLayout(subset, layout.Name, $"{originalSource} · {layout.Anchor}", origin,
                        requireOneFamily: false, allowRepeatedAsset: true) is { } group)
                {
                    verifiedMembers.UnionWith(subset.Select(item => item.InstanceId));
                    yield return group with { IsVerified = true };
                }
            }
        }

        string name = WorldModelNames.ClassifyLayer(layer.Name) is { } category
            ? $"{map.Name} · {category}（{layer.Name}）" : layer.Name;
        var remaining = verified.Length == 0 ? instances : instances.Where(item => !verifiedMembers.Contains(item.InstanceId)).ToArray();
        foreach (var placement in ReadPlacements(map, layer.Name, originalSource, remaining, allowWholeLayer: verified.Length != 0))
            yield return placement;
        // Distant scenery layers can contain unrelated objects with the same resource prefix.
        if (verified.Length == 0 && !DistantSceneryLayer().IsMatch(layer.Name) &&
            BuildLayout(instances, name, originalSource, null, requireOneFamily: true) is { } authored)
            yield return authored;
    }

    private IEnumerable<LayoutGroup> ReadPlacements(Map map, string layer, string source, LayerCommon.InstanceObject[] instances,
        bool allowWholeLayer)
    {
        var assets = instances.Select(item => (Item: item, Path: ((LayerCommon.BGInstanceObject)item.Object).AssetPath))
            .Where(item => item.Path?.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) == true).ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verticalRoots = new Dictionary<uint, uint>();
        // Parts of one authored model can share a horizontal anchor at several floors.
        // Require the same numbered asset stem and preserve every authored elevation.
        foreach (var stack in assets.GroupBy(part =>
        {
            var t = part.Item.Transform;
            return (Family: NumberedStem(part.Path), X: Snap(t.Translation.X), Z: Snap(t.Translation.Z),
                Scale: new Vector3(Snap(t.Scale.X), Snap(t.Scale.Y), Snap(t.Scale.Z)));
        }))
        {
            if (stack.Key.Family.Length == 0) continue;
            var members = stack.ToArray();
            if (members.Length < 2 || members.All(part => Snap(part.Item.Transform.Translation.Y) == Snap(members[0].Item.Transform.Translation.Y)) ||
                members.Select(part => part.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2) continue;
            foreach (var part in members) verticalRoots[part.Item.InstanceId] = members[0].Item.InstanceId;
            if (BuildPlacement(members, System.IO.Path.GetFileName(stack.Key.Family), "竖向布局", members[0].Item.InstanceId) is { } group)
                yield return group;
        }

        // A shared full transform gives a separate placement inside a mixed layer.
        // At the scene origin unrelated models often overlap, so require the same numbered asset stem.
        foreach (var stack in assets.GroupBy(part =>
        {
            var t = part.Item.Transform;
            var position = new Vector3(Snap(t.Translation.X), Snap(t.Translation.Y), Snap(t.Translation.Z));
            return (Family: position == Vector3.Zero ? NumberedStem(part.Path) : AssetFamily(part.Path), Position: position,
                Scale: new Vector3(Snap(t.Scale.X), Snap(t.Scale.Y), Snap(t.Scale.Z)));
        }))
        {
            if (stack.Key.Family.Length == 0) continue;
            bool atSceneOrigin = stack.Key.Position == Vector3.Zero;
            var rotations = stack.GroupBy(part => new Vector3(Snap(part.Item.Transform.Rotation.X),
                Snap(part.Item.Transform.Rotation.Y), Snap(part.Item.Transform.Rotation.Z)));
            foreach (var rotation in rotations)
            {
                var paths = rotation.Select(part => part.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (paths.Count < 2) continue;
                // A repeated mesh at this same pivot can be installed at another angle.
                // Unrelated assets at other rotations need their own placement evidence.
                var members = atSceneOrigin ? rotation.ToArray() : stack.Where(part => paths.Contains(part.Path)).ToArray();
                if (!allowWholeLayer && members.Length == instances.Length) continue;
                if (verticalRoots.TryGetValue(members[0].Item.InstanceId, out uint root) &&
                    members.All(part => verticalRoots.GetValueOrDefault(part.Item.InstanceId) == root)) continue;
                var stems = paths.Select(NumberedStem).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string label = stems is [var unique] && unique.Length > 0 ? System.IO.Path.GetFileName(unique) : layer;
                if (BuildPlacement(members, label, "同原点布局", rotation.First().Item.InstanceId) is { } group) yield return group;
            }
        }

        LayoutGroup? BuildPlacement((LayerCommon.InstanceObject Item, string Path)[] members, string key, string category, uint anchor)
        {
            var pivot = members[0].Item.Transform.Translation;
            var origin = new Vector3(pivot.X, pivot.Y, pivot.Z);
            var signature = string.Join("\n", members.Select(part =>
            {
                var t = part.Item.Transform;
                return FormattableString.Invariant($"{part.Path}|{Snap(t.Translation.Y - origin.Y):R}|{Snap(t.Rotation.X):R}|{Snap(t.Rotation.Y):R}|{Snap(t.Rotation.Z):R}|{Snap(t.Scale.X):R}|{Snap(t.Scale.Y):R}|{Snap(t.Scale.Z):R}");
            }).Order(StringComparer.Ordinal));
            if (!seen.Add(signature)) return null;
            string? verifiedName = WorldModelNames.PlacementName(map.Code, anchor);
            string name = verifiedName ?? $"{map.Name} · {category} {key}";
            return BuildLayout(members.Select(part => part.Item).ToArray(), name,
                $"{source} · {category} · {anchor}", origin, requireOneFamily: false) is { } group
                ? group with { IsPlacement = true, IsVerified = verifiedName != null } : null;
        }
    }

    private static float Snap(float value) => MathF.Round(value, 3);

    [GeneratedRegex(@"^(.*_[a-z]{2,}\d+)[a-z]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedPartName();

    private static string NumberedStem(string path)
    {
        var match = NumberedPartName().Match(path[..^4]);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string AssetFamily(string path)
    {
        int start = path.LastIndexOf('/') + 1;
        int first = path.IndexOf('_', start);
        int second = first >= 0 ? path.IndexOf('_', first + 1) : -1;
        return second < 0 ? "" : path[..second];
    }

    private LayoutGroup? BuildLayout(LayerCommon.InstanceObject[] instances, string name, string source,
        Vector3? authoredOrigin, bool requireOneFamily, bool allowRepeatedAsset = false)
    {
        if (instances.Length < 2) return null;
        var parts = instances.Select(item =>
            {
                string path = item.Object switch
                {
                    LayerCommon.BGInstanceObject bg => bg.AssetPath,
                    LayerCommon.SharedGroupInstanceObject group => group.AssetPath,
                    _ => "",
                };
                var t = item.Transform;
                return new SceneModelPart(PathData.Normalize(path), Position(t), Rotation(t), Scale(t)) { InitialDoorState = ReadDoorState(item) };
            }).ToArray();
        var assets = parts.Select(part => part.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (assets.Length == 1 && (!allowRepeatedAsset ||
            parts.All(part => (part.Position, part.Rotation, part.Scale) == (parts[0].Position, parts[0].Rotation, parts[0].Scale))))
            return null;
        if (assets.Any(path => !SceneModelPart.Supports(path) || !data.FileExists(path))) return null;
        // An unverified layer must belong to a single model family.
        string family = System.IO.Path.GetFileName(AssetFamily(assets[0]));
        if (requireOneFamily && (family.Length == 0 || assets.Any(path => System.IO.Path.GetFileName(AssetFamily(path)) != family))) return null;
        var origin = authoredOrigin ?? parts.Aggregate(Vector3.Zero, (position, part) => position + part.Position) / parts.Length;
        return new(name, source,
            parts.Select(part => part with { Position = part.Position - origin }).ToArray());
    }
}
