#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game.Hyperborea;

// Adapted from CGF.ClientAssets.NativeTerritories and TerritoryCatalog.
internal sealed class HyMapCatalog
{
    private sealed record Registry(HyMap[] Maps);
    private readonly FrozenDictionary<uint, HyMap> byId;
    private readonly HyMap[] maps;

    private HyMapCatalog(Registry registry)
    {
        maps = registry.Maps.Where(row => row.LayoutRead && row.Background.Length != 0 &&
            row.Id is > 0 and <= ushort.MaxValue && row.InstanceContent < 0x10000).ToArray();
        byId = maps.ToFrozenDictionary(row => row.Id);
    }

    internal static HyMapCatalog Load(IDataManager data) => Load(data.GetExcelSheet<TerritoryType>(),
        data.GetExcelSheet<PlaceName>(), data.GetExcelSheet<ContentFinderCondition>(), data.FileExists);

    internal static HyMapCatalog Load(IEnumerable<TerritoryType> territories, ExcelSheet<PlaceName> names,
        ExcelSheet<ContentFinderCondition> duties, Func<string, bool> fileExists)
    {
        using var resource = typeof(HyMapCatalog).Assembly.GetManifestResourceStream("AAA.Hyperborea.Maps")
            ?? throw new InvalidDataException("HY map catalog is absent.");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        var registry = JsonSerializer.Deserialize<Registry>(gzip, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("HY map catalog is invalid.");
        var maps = registry.Maps.Where(map => map.LayoutRead && fileExists(map.LayoutPath)).ToDictionary(map => map.Id);
        foreach (var row in territories)
        {
            string background = row.Bg.ExtractText();
            if (row.RowId is 0 or > ushort.MaxValue || background.Length == 0 || !fileExists($"bg/{background}.lvb"))
                continue;
            maps.TryGetValue(row.RowId, out var existing);
            if (existing?.Background != background) existing = null;
            uint content = duties.TryGetRow(row.ContentFinderCondition.RowId, out var duty) ? duty.Content.RowId : 0;
            string name = ReadName(row.PlaceName.RowId);
            if (string.IsNullOrWhiteSpace(name)) name = ReadName(row.PlaceNameZone.RowId);
            if (string.IsNullOrWhiteSpace(name)) name = existing?.Name ?? "";
            maps[row.RowId] = new(row.RowId, name, background, existing?.Category ?? (content == 0 ? "场景" : "副本"),
                true, content, existing?.Phases ?? [], existing?.Spawns ?? []);
        }
        return new(new Registry(maps.Values.OrderBy(map => map.Id).ToArray()));

        string ReadName(uint id) => names.TryGetRow(id, out var row) ? row.Name.ExtractText() : "";
    }

    internal HyMap? Find(uint id) => byId.GetValueOrDefault(id);

    internal IEnumerable<HyMap> Search(string query)
    {
        query = query.Trim();
        return maps.Where(row => query.Length == 0 || row.Id.ToString() == query ||
            row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Background.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.CategoryLabel.Contains(query, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed record HyMap(uint Id, string Name, string Background, string Category, bool LayoutRead,
    uint InstanceContent, HyMapPhase[] Phases, HyMapSpawn[] Spawns)
{
    internal string LayoutPath => $"bg/{Background}.lvb";
    internal bool IsHousing => Category is "HousingInstances" or "ResidentialArea" ||
        Background.Contains("/hou/", StringComparison.OrdinalIgnoreCase);
    internal Vector3 ExplorationSpawn => DefaultSpawn?.Position is { } point && HyWorldRuntime.ValidPosition(point)
        ? point : Vector3.Zero;
    internal string Label => $"{(Name.Length == 0 ? Background : Name)} · {CategoryLabel} [{Id}]";
    internal string CategoryLabel => Category switch
    {
        "CityArea" or "StartingArea" => "城镇",
        "OpenWorld" => "野外",
        "Inn" => "旅馆",
        "Dungeon" => "迷宫副本",
        "Trial" => "讨伐歼灭战",
        "Raid" or "Raid2" or "LargeScaleRaid" or "LargeScaleSavageRaid" => "大型任务",
        "AllianceRaid" => "团队任务",
        "DeepDungeon" => "深层迷宫",
        "VariantDungeon" => "多变迷宫",
        "CriterionDuty" or "CriterionSavageDuty" => "异闻迷宫",
        "QuestBattle" or "QuestBattle2" => "任务战斗",
        "QuestArea" or "QuestArea2" or "QuestArea3" or "QuestArea4" => "任务场景",
        "HousingInstances" or "ResidentialArea" => "住宅",
        "CrystallineConflict" or "CrystallineConflict2" => "水晶冲突",
        "Frontline" => "纷争前线",
        "RivalWings" => "烈羽争锋",
        "GoldSaucer" => "金碟游乐场",
        "SeasonalEvent" or "SeasonalEvent2" or "SeasonalEventDuty" => "季节活动",
        "副本" => "副本",
        _ => "场景",
    };
    internal HyMapSpawn? DefaultSpawn =>
        Spawns.FirstOrDefault(row => row.Source == "Warp") ??
        Spawns.FirstOrDefault(row => row.Position != Vector3.Zero);
}

internal sealed record HyMapSpawn(float X, float Y, float Z, string Source)
{
    internal Vector3 Position => new(X, Y, Z);
}

internal sealed record HyMapPhase(string Name, uint Weather, string[] MapEffects, string[] Festivals, ushort? Bgm);
