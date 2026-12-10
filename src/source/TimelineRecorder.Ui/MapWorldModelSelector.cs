#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;

namespace TimelineRecorder.Ui;

internal sealed class MapWorldModelSelector(string id) : WorldObjectSelector(id)
{
    private sealed record Selection(WorldModelMapCatalog.Map Map, WorldModelMapCatalog.References? References = null);

    private static readonly StringComparer MapOrder = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), false);

    private readonly Dictionary<string, Task<WorldModelMapCatalog.References>> mapReads = new(StringComparer.Ordinal);
    private readonly HashSet<string> extraPaths = new(StringComparer.OrdinalIgnoreCase);
    private volatile WorldModelMapCatalog? catalog;
    private volatile bool catalogReadFailed;
    private volatile Selection? selection;
    private string? assemblySearchPath;
    private CancellationTokenSource? assemblySearchCancellation;
    private Task<(WorldModelMapCatalog.NativeGroup[] Groups, WorldModelMapCatalog.LayoutGroup[] Layouts)>? assemblySearch;
    private bool refreshedAssemblyDirectory;
    private bool mapSelectionChanged;
    private string mapSearch = "";
    private readonly WorldModelHoverPreview preview = new();
    private GamePathEntry? airshipAssembly;
    private const string AirshipFavoriteKey = "assembly:dun-scaith-airship";

    protected override SelectorFlags Flags => base.Flags & ~SelectorFlags.AdaptiveSizing;
    protected override string SearchHint => UiText.T("搜索物体、地图或资源路径", "Search objects, maps, or paths", "物体・マップ・パスを検索");
    protected override string MetadataOnlyLabel => UiText.T("只显示有名称的物体", "Only show named objects");
    protected override bool FavoriteNamesEnabled => true;
    protected override string FavoriteKey(GamePathEntry item) =>
        IsAirshipAssembly(item) ? AirshipFavoriteKey : item.Info.Path;
    protected override bool ActivateOnSingleClick(GamePathEntry item) => IsAirshipAssembly(item);

    internal bool IsAirshipAssembly(GamePathEntry item) => ReferenceEquals(item, airshipAssembly);
    internal string AirshipDisplayName =>
        SceneObjectPickerPreferences.FavoriteName(AirshipFavoriteKey) ?? WorldModelNames.ArkAirshipFullName;
    protected override bool HasMetadata(GamePathEntry item) =>
        SceneObjectPickerPreferences.FavoriteName(FavoriteKey(item)) != null ||
        Describe(item.Info, selection, item.Metadata?.Name) != null;

    protected override void PopulateList()
    {
        try
        {
            catalog = GameDataProvider.Instance.WorldCatalog;
        }
        catch (Exception error)
        {
            catalogReadFailed = true;
            SceneObjectLog.Debug($"World model map catalog: {error.Message}");
        }
        base.PopulateList();
        if (catalog?.Owner(WorldModelNames.ArkAirshipDeck) is { Code: "z2r3" } &&
            GameDataProvider.Instance.FileExists(WorldModelNames.ArkAirshipDeck))
        {
            airshipAssembly = new(PathIndex.ParsePath(WorldModelNames.ArkAirshipDeck) with { DisplayName = WorldModelNames.ArkAirshipFullName });
            AddItem(airshipAssembly);
        }
    }

    protected override bool IsItemSelected(GamePathEntry item) => false;

    protected override bool Filter(GamePathEntry item, string search)
    {
        var owner = catalog?.Owner(item.Info.Path);
        var filter = selection;
        if (filter != null && IsAirshipAssembly(item) && filter.Map.Code != "z2r3") return false;
        if (filter != null && filter.Map != owner &&
            filter.References?.Paths.Contains(item.Info.Path) != true)
            return false;
        if (!base.Filter(item, "")) return false;
        if (string.IsNullOrWhiteSpace(search)) return true;
        var title = Describe(item.Info, filter, item.Metadata?.Name);
        var favoriteName = SceneObjectPickerPreferences.FavoriteName(FavoriteKey(item));
        var verified = WorldModelNames.FindVerified(item.Info.Path);
        var context = MapContext(item.Info.Path, filter);
        var query = search.AsSpan().Trim();
        foreach (var range in query.Split(' '))
        {
            var term = query[range];
            if (term.IsEmpty || Contains(favoriteName, term) || Contains(title, term) || Contains(item.Info.Path, term) ||
                Contains(item.DisplayLabel, term) || owner?.Matches(term) == true || filter?.Map.Matches(term) == true ||
                Contains(verified?.SearchTerms, term) || Contains(verified?.Map, term) ||
                MatchesLayout(context, term) || MatchesAssembly(filter?.References, item.Info.Path, term) ||
                (filter == null && MatchesAssemblyDirectory(item.Info.Path, term)) ||
                (owner == null && Contains(GroupLabel(item), term))) continue;
            return false;
        }
        return true;
    }

    protected override int Compare(GamePathEntry left, GamePathEntry right)
    {
        var leftMap = catalog?.Owner(left.Info.Path);
        var rightMap = catalog?.Owner(right.Info.Path);
        if (leftMap == null && rightMap != null) return 1;
        if (leftMap != null && rightMap == null) return -1;
        int group = MapOrder.Compare(leftMap?.Label, rightMap?.Label);
        if (group != 0) return group;
        if (leftMap == null && rightMap == null)
        {
            int shared = WorldModelMapCatalog.IsShared(right.Info.Path).CompareTo(WorldModelMapCatalog.IsShared(left.Info.Path));
            if (shared != 0) return shared;
        }
        return base.Compare(left, right);
    }

    protected override int CompareForSearch(GamePathEntry left, GamePathEntry right, string search)
    {
        int assembly = IsAirshipAssembly(right).CompareTo(IsAirshipAssembly(left));
        if (assembly != 0) return assembly;
        var query = search.AsSpan().Trim();
        if (!query.IsEmpty)
        {
            int verified = MatchesVerifiedName(right, query).CompareTo(MatchesVerifiedName(left, query));
            if (verified != 0) return verified;
        }
        return Compare(left, right);
    }

    private static bool MatchesVerifiedName(GamePathEntry item, ReadOnlySpan<char> search)
    {
        if (WorldModelNames.FindVerified(item.Info.Path) is not { } verified) return false;
        foreach (var range in search.Split(' '))
        {
            var term = search[range];
            if (!term.IsEmpty && (Contains(verified.Name, term) || Contains(verified.SearchTerms, term))) return true;
        }
        return false;
    }

    protected override void DrawItem(GamePathEntry item, bool selected)
    {
        if (IsAirshipAssembly(item))
        {
            ImGui.TextUnformatted(AirshipDisplayName);
            ImGui.TextDisabled(UiText.T("场景组合 · 单击加载", "Scene assembly · Click to load", "シーンセット · クリックで読み込む"));
            return;
        }
        string name = ShortName(item.Info.Path, catalog?.Owner(item.Info.Path)?.Code);
        string title = SceneObjectPickerPreferences.FavoriteName(FavoriteKey(item)) ?? Describe(item.Info, selection, item.Metadata?.Name) ?? UiText.T("场景模型", "Scenery model");
        ImGui.TextUnformatted($"{title} · {name}");
        string label = GroupLabel(item);
        string path = item.Info.Path;
        var references = selection?.References;
        int groups = (references?.GroupsByModel.GetValueOrDefault(item.Info.Path)?.Length ?? 0) +
            (references?.LayersByModel?.GetValueOrDefault(item.Info.Path)?.Length ?? 0);
        if (selection == null && string.Equals(assemblySearchPath, path, StringComparison.OrdinalIgnoreCase) &&
            assemblySearch is { IsCompletedSuccessfully: true } search)
            groups = search.Result.Groups.Length + search.Result.Layouts.Length;
        int sourceMaps = selection == null ? catalog?.AssemblyMaps(path).Count ?? 0 : 0;
        string detail = groups > 0 ? UiText.T($"{label} · 组合 {groups}", $"{label} · {groups} groups") :
            sourceMaps > 0 ? UiText.T($"{label} · {sourceMaps} 张地图有组合", $"{label} · groups in {sourceMaps} maps") : label;
        if (selected && (groups > 0 || sourceMaps > 0)) ImGui.TextUnformatted(detail);
        else ImGui.TextDisabled(detail);
    }

    internal string? NamedModel(string path)
    {
        if (SceneObjectPickerPreferences.FavoriteName(path) is { } favorite) return favorite;
        if (WorldModelNames.FindVerified(path) is { } verified) return verified.Name;
        var current = selection;
        var item = SoftSelected;
        var name = item?.Info.Path == path ? item.Metadata?.Name : null;
        string title = Describe(PathIndex.ParsePath(path), current, name) ?? UiText.T("场景模型", "Scenery model");
        return $"{title} · {ShortName(path, current?.Map.Code ?? catalog?.Owner(path)?.Code)}";
    }

    protected override void DrawTooltip(GamePathEntry item)
    {
        string path = item.Info.Path;
        ImGui.BeginTooltip();
        if (IsAirshipAssembly(item))
        {
            if (ReadAirshipAssembly(out _) is { } ship)
                preview.Draw(ship.Source, token => WorldModelThumbnail.ReadAssemblyAsync(
                    GameDataProvider.Instance, ship.Parts, cancellation: token), AirshipDisplayName);
            ImGui.EndTooltip();
            return;
        }
        if (Describe(item.Info, selection, item.Metadata?.Name) is { } title)
            ImGui.TextUnformatted(title);
        ImGui.TextUnformatted(path);
        if (WorldModelNames.FindVerified(path) is { } verified)
            ImGui.TextDisabled(UiText.T($"原版出处 · {verified.Map} · {verified.Source}", $"Source · {verified.Map} · {verified.Source}"));
        if (MapContext(path, selection) is { LayoutNames.Length: > 0 } context)
            ImGui.TextDisabled(UiText.T($"原版图层 · {string.Join("、", context.LayoutNames.Take(3))}",
                $"Source layers · {string.Join(", ", context.LayoutNames.Take(3))}"));
        var assemblies = VerifiedAssemblyNames(path, selection).Take(4).ToArray();
        if (assemblies.Length > 0)
            ImGui.TextWrapped(UiText.T($"已核对的组合 · {string.Join("、", assemblies)}",
                $"Verified assemblies · {string.Join(", ", assemblies)}"));
        var layouts = selection is { } selected
            ? selected.References?.LayersByModel?.GetValueOrDefault(path)
            : string.Equals(assemblySearchPath, path, StringComparison.OrdinalIgnoreCase) &&
                assemblySearch is { IsCompletedSuccessfully: true } search ? search.Result.Layouts : null;
        if (layouts?.FirstOrDefault(layout => layout.IsVerified && !layout.IsWholeMap) is { } original)
            preview.Draw(original.Source, token => WorldModelThumbnail.ReadAssemblyAsync(
                GameDataProvider.Instance, original.Parts, cancellation: token),
                UiText.T($"组合网格预览 · {original.Name}", $"Assembly mesh preview · {original.Name}"));
        else preview.Draw(path, token => WorldModelThumbnail.ReadAsync(GameDataProvider.Instance, path, token),
            UiText.T("单件网格预览", "Single model mesh preview"));
        ImGui.EndTooltip();
    }

    protected override void DrawOptions()
    {
        if (catalog is { } available)
        {
            DrawMapChoice(available);
            if (selection == null) WarmAssemblyDirectory(available);
            if (selection is { References: null } selected && ReadMap(available, selected.Map) is { } loaded)
            {
                selection = selected with { References = loaded };
                QueueDiscoveredModels(loaded.Paths);
                UpdateList();
            }
            if (selection is { References: null })
                ImGui.TextDisabled(UiText.T("正在读取地图组合…", "Reading map groups…"));
            if (selection?.References is { UnreadableFiles.Length: > 0 } references)
            {
                int count = references.UnreadableFiles.Length;
                ImGui.TextDisabled(UiText.T($"有 {count} 个布局资源未读到", $"{count} layout files could not be read"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join("\n", references.UnreadableFiles.Take(8)));
            }
        }
        base.DrawOptions();
    }

    private void DrawMapChoice(WorldModelMapCatalog available)
    {
        ImGui.SetNextItemWidth(-1);
        var current = selection?.Map;
        string allMaps = UiText.T("全部地图", "All maps", "すべてのマップ");
        if (!ImGui.BeginCombo("##world_model_map", current?.Label ?? allMaps, ImGuiComboFlags.HeightLarge)) return;
        try
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##world_model_map_search", UiText.T("搜索地图名称或代码", "Find a map by name or code"), ref mapSearch, 128);
            if (ImGui.Selectable(allMaps, current == null)) SelectMap(null);
            foreach (var map in available.Maps)
            {
                if (!string.IsNullOrWhiteSpace(mapSearch) && !map.Matches(mapSearch.Trim())) continue;
                if (ImGui.Selectable($"{map.Label}##{map.Root}", current == map)) SelectMap(map);
            }
        }
        finally
        {
            ImGui.EndCombo();
        }
    }

    private void SelectMap(WorldModelMapCatalog.Map? map)
    {
        if (selection?.Map == map) return;
        CancelAssemblyQueries();
        selection = map == null ? null : new Selection(map);
        Select(null, shouldScroll: false, shouldUpdate: false);
        mapSelectionChanged = true;
        UpdateList(shouldClear: true);
    }

    internal bool ConsumeMapSelectionChange()
    {
        bool changed = mapSelectionChanged;
        mapSelectionChanged = false;
        return changed;
    }

    private WorldModelMapCatalog.References? ReadMap(WorldModelMapCatalog available, WorldModelMapCatalog.Map map)
    {
        if (!mapReads.TryGetValue(map.Root, out var task))
        {
            var token = GameDataProvider.Instance.WorldIndexToken;
            mapReads.Add(map.Root, task = Task.Run(() => available.ReadReferencesAsync(map, token), token));
        }
        if (task.IsCompletedSuccessfully) return task.Result;
        if (task.IsFaulted)
        {
            SceneObjectLog.Debug($"World model catalog for {map.Code}: {task.Exception?.GetBaseException().Message}");
            var failed = new WorldModelMapCatalog.References([], new(StringComparer.OrdinalIgnoreCase), map.Layouts);
            mapReads[map.Root] = Task.FromResult(failed);
            return failed;
        }
        return null;
    }

    internal WorldModelMapCatalog.LayoutGroup? ReadAirshipAssembly(out bool loading)
    {
        loading = false;
        if (catalog is not { } available ||
            available.Owner(WorldModelNames.ArkAirshipDeck) is not { Code: "z2r3" } map) return null;
        var references = selection is { Map.Code: "z2r3", References: { } selected } ? selected : ReadMap(available, map);
        loading = references == null;
        return references?.LayersByModel?.GetValueOrDefault(WorldModelNames.ArkAirshipDeck)
            ?.FirstOrDefault(layout => layout.PreferOnLoad);
    }

    internal (WorldModelMapCatalog.NativeGroup[] Groups, WorldModelMapCatalog.LayoutGroup[] Layers, bool Loading) ModelGroups(string modelPath)
    {
        if (!string.Equals(assemblySearchPath, modelPath, StringComparison.OrdinalIgnoreCase)) ResetAssemblySearch();
        if (string.IsNullOrWhiteSpace(modelPath)) return ([], [], false);
        if (catalog is not { } available) return ([], [], !catalogReadFailed);
        if (selection is { } selected)
        {
            var references = selected.References ?? ReadMap(available, selected.Map);
            if (references == null) return ([], [], true);
            return (references.GroupsByModel.GetValueOrDefault(modelPath) ?? [],
                references.LayersByModel?.GetValueOrDefault(modelPath) ?? [], false);
        }
        if (!modelPath.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) &&
            !modelPath.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)) return ([], [], false);
        if (assemblySearch == null)
        {
            assemblySearchPath = modelPath;
            assemblySearchCancellation = CancellationTokenSource.CreateLinkedTokenSource(GameDataProvider.Instance.WorldIndexToken);
            var token = assemblySearchCancellation.Token;
            assemblySearch = Task.Run(() => available.FindAssembliesAsync(modelPath, token), token);
        }
        if (assemblySearch.IsCompletedSuccessfully) return (assemblySearch.Result.Groups, assemblySearch.Result.Layouts, false);
        if (assemblySearch.IsFaulted)
        {
            SceneObjectLog.Debug($"World model group search for {modelPath}: {assemblySearch.Exception?.GetBaseException().Message}");
            assemblySearch = Task.FromResult<(WorldModelMapCatalog.NativeGroup[], WorldModelMapCatalog.LayoutGroup[])>(([], []));
            return ([], [], false);
        }
        return ([], [], !assemblySearch.IsCanceled);
    }

    private void WarmAssemblyDirectory(WorldModelMapCatalog available)
    {
        if (available.AssemblyDirectoryReady)
        {
            if (refreshedAssemblyDirectory) return;
            refreshedAssemblyDirectory = true;
            QueueDiscoveredModels(available.AssemblyModelPaths);
            UpdateList();
            return;
        }
        if (GameDataProvider.Instance.WorldIndexTask?.IsFaulted == true)
        {
            ImGui.TextDisabled(UiText.T("地图组合索引未完成，选择部件后会重试", "Pick a model to retry the map group index"));
        }
        else ImGui.TextDisabled(UiText.T($"正在索引地图组合 {available.IndexedMaps}/{available.Maps.Count}",
            $"Indexing map groups {available.IndexedMaps}/{available.Maps.Count}"));
    }

    private void QueueDiscoveredModels(IEnumerable<string> paths)
    {
        var indexed = GameDataProvider.Instance.PathDatabase.Models;
        var extra = paths.Where(path => !indexed.ContainsPath(path) && extraPaths.Add(path))
            .Select(path => new GamePathEntry(PathIndex.ParsePath(path))).ToArray();
        QueueItems(extra);
    }

    internal void CancelAssemblyQueries()
    {
        ResetAssemblySearch();
    }

    private bool MatchesAssemblyDirectory(string path, ReadOnlySpan<char> term)
    {
        if (catalog is not { AssemblyDirectoryReady: true } available) return false;
        foreach (string name in available.VerifiedAssemblyNames(path))
            if (Contains(name, term)) return true;
        foreach (var map in available.AssemblyMaps(path))
            if (map.Matches(term)) return true;
        return false;
    }

    private void ResetAssemblySearch()
    {
        assemblySearchCancellation?.Cancel();
        assemblySearchCancellation?.Dispose();
        if (assemblySearch is { IsFaulted: true }) _ = assemblySearch.Exception;
        assemblySearchCancellation = null;
        assemblySearch = null;
        assemblySearchPath = null;
    }

    internal static string ShortName(string path, string? mapCode)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return mapCode != null && name.Length > mapCode.Length + 1 && name[mapCode.Length] == '_' &&
            name.StartsWith(mapCode, StringComparison.OrdinalIgnoreCase) ? name[(mapCode.Length + 1)..] : name;
    }

    private string GroupLabel(GamePathEntry item) =>
        catalog?.Owner(item.Info.Path)?.Label ?? WorldModelNames.FindVerified(item.Info.Path)?.Map ??
        (selection is { References: { } references } current && references.Paths.Contains(item.Info.Path) ? current.Map.Label :
            WorldModelMapCatalog.IsShared(item.Info.Path) ? UiText.T("共享资源", "Shared assets") : UiText.T("未标注地图", "Unlabelled map"));

    private string? Describe(GamePathInfo info, Selection? selected, string? metadataName)
    {
        if (WorldModelNames.FindVerified(info.Path) is { } verified) return verified.Name;
        if (!string.IsNullOrWhiteSpace(metadataName)) return metadataName;
        if (WorldModelNames.Classify(info) is { } title) return title;
        if (SingleVerifiedAssemblyName(info.Path, selected) is { } assembly)
            return UiText.T($"{assembly}的部件", $"Part of {assembly}");
        var context = MapContext(info.Path, selected);
        if (context?.GroupName is { } group)
            return UiText.T($"{group}组合部件", $"Part of {group}");
        if (context?.LayerCategory is { } layer)
            return UiText.T($"{layer}图层部件", $"Part of {layer} layer");
        return null;
    }

    private string? SingleVerifiedAssemblyName(string path, Selection? selected)
    {
        if (selected == null)
            return catalog?.VerifiedAssemblyNames(path) is { Count: 1 } names ? names[0] : null;
        if (selected.References?.LayersByModel?.GetValueOrDefault(path) is not { } layouts) return null;
        string? name = null;
        foreach (var layout in layouts)
        {
            if (!layout.IsVerified) continue;
            if (name != null && name != layout.Name) return null;
            name = layout.Name;
        }
        return name;
    }

    private IEnumerable<string> VerifiedAssemblyNames(string path, Selection? selected) =>
        selected == null ? catalog?.VerifiedAssemblyNames(path) ?? []
            : selected.References?.LayersByModel?.GetValueOrDefault(path)
                ?.Where(layout => layout.IsVerified).Select(layout => layout.Name).Distinct(StringComparer.Ordinal) ?? [];

    private static WorldModelMapCatalog.ModelContext? MapContext(string path, Selection? selected) =>
        selected?.References?.ContextByModel?.GetValueOrDefault(path);

    private static bool MatchesLayout(WorldModelMapCatalog.ModelContext? context, ReadOnlySpan<char> term)
    {
        if (context == null) return false;
        foreach (string layer in context.LayoutNames)
            if (Contains(layer, term)) return true;
        return false;
    }

    private static bool MatchesAssembly(WorldModelMapCatalog.References? references, string path, ReadOnlySpan<char> term)
    {
        if (references?.GroupsByModel.GetValueOrDefault(path) is { } groups)
            foreach (var group in groups)
                if (Contains(group.Name, term) || Contains(group.Path, term)) return true;
        if (references?.LayersByModel?.GetValueOrDefault(path) is { } layers)
            foreach (var layer in layers)
                if (Contains(layer.Name, term) || Contains(layer.Source, term)) return true;
        return false;
    }

    private static bool Contains(string? value, ReadOnlySpan<char> search) =>
        value.AsSpan().Contains(search, StringComparison.OrdinalIgnoreCase);
}
