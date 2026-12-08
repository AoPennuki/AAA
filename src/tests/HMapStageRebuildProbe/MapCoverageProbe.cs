using System.Text.Json;
using Aaa.MapAdditionalContent;
using Aaa.MapStageRebuild;
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;

internal static class MapCoverageProbe
{
    private sealed record EquivalentPair(uint First, uint Second);
    private sealed record Selection(uint Territory, string Name, uint Original, uint[] Choices, EquivalentPair[] EquivalentChoices);
    private sealed record Map(string Resource, int Filters, Selection[] Selections, string? Detail = null);

    private sealed record DutyMap(uint Territory, uint Cfc, string Resource, SceneAsset.Filter[] Selectors,
        uint[] Confirmable, bool HasDistinctScenery, string? Detail = null);

    internal static void RunDuty(string sqpack, string output)
    {
        using var game = new GameData(sqpack,
            new LuminaOptions { CacheFileResources = false, DefaultExcelLanguage = Language.ChineseSimplified });
        var maps = new List<DutyMap>();
        byte[] Read(string path) => game.GetFile(path)?.Data ?? throw new FileNotFoundException(path);

        foreach (var territory in game.Excel.GetSheet<TerritoryType>())
        {
            if (territory.ContentFinderCondition.ValueNullable is not { } duty || duty.Content.RowId == 0) continue;
            var row = territory.RowId;
            string background = territory.Bg.ToString();
            if (!background.Contains("/level/", StringComparison.Ordinal)) continue;
            string path = $"bg/{background}.lvb";
            SceneAsset.Filter[] selectors = [];
            try
            {
                selectors = new SceneAsset(Read(path)).Filters().Where(item => item.Key != 0).ToArray();
                var evidenced = DutyLayerEvidence.Candidates(selectors, row, duty.RowId);
                bool distinct = false;
                if (evidenced.Length > 1)
                {
                    var catalog = ColdStageLayoutProof.ReadCatalog(path, Read);
                    distinct = new DutyLayerEvidence(catalog, evidenced).HasVariants;
                }
                maps.Add(new(row, duty.RowId, path, selectors, evidenced, distinct));
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException or ArgumentException
                or OverflowException or IndexOutOfRangeException)
            {
                maps.Add(new(row, duty.RowId, path, selectors, [], false, failure.Message));
            }
        }
        var report = new
        {
            Scope = "Installed duty TerritoryType and CFC; unique compatible LVB LCF1 selectors, distinct LGB scenery.",
            Duties = maps.Count,
            ReadFailures = maps.Count(map => map.Detail != null),
            MultipleSelectors = maps.Count(map => map.Selectors.Select(row => row.Key).Distinct().Count() > 1),
            MultipleCompatibleSelectors = maps.Count(map => map.Confirmable.Length > 1),
            DistinctCompatibleScenery = maps.Count(map => map.HasDistinctScenery),
            Maps = maps
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Read {report.Duties} duty territories; {report.MultipleSelectors} with multiple selectors; " +
            $"{report.MultipleCompatibleSelectors} with compatible distinct keys; " +
            $"{report.DistinctCompatibleScenery} with different scenery; {report.ReadFailures} resource errors.");
    }

    internal static void Run(string sqpack, string output)
    {
        using var game = new GameData(sqpack,
            new LuminaOptions { CacheFileResources = false, DefaultExcelLanguage = Language.ChineseSimplified });
        var territories = game.Excel.GetSheet<TerritoryType>().Select(row =>
            (row.RowId, Background: row.Bg.ToString(), Name: row.PlaceName.ValueNullable?.Name.ToString() ?? ""));
        var resources = territories.Where(row => row.Background.Contains("/level/", StringComparison.Ordinal))
            .GroupBy(row => $"bg/{row.Background}.lvb", StringComparer.OrdinalIgnoreCase);
        var maps = new List<Map>();
        foreach (var group in resources.OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            int filters = 0;
            try
            {
                var layout = new SceneAsset(Read(group.Key));
                filters = layout.Filters().Where(filter => filter.Key != 0).Select(filter => filter.Key).Distinct().Count();
                if (filters < 2)
                {
                    maps.Add(new(group.Key, filters, []));
                    continue;
                }
                var catalog = ColdStageLayoutProof.ReadCatalog(group.Key, Read);
                var selections = group.SelectMany(row => catalog.Stages
                    .Where(stage => stage.Territory == row.RowId && stage.Content == 0)
                    .Select(stage =>
                    {
                        var choices = catalog.Choices(stage.Key, row.RowId, 0);
                        var equivalents = choices.SelectMany((key, index) => choices.Skip(index + 1)
                            .Where(other => catalog.Between(key, other) == null)
                            .Select(other => new EquivalentPair(key, other))).ToArray();
                        return new Selection(row.RowId, row.Name, stage.Key, choices, equivalents);
                    }))
                    .Where(selection => selection.Choices.Length > 1).ToArray();
                maps.Add(new(group.Key, filters, selections));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                or OverflowException or IndexOutOfRangeException)
            {
                maps.Add(new(group.Key, filters, [], exception.Message));
            }
        }
        var report = new
        {
            Scope = "Installed LVB/LGB metadata and ordinary territory-origin filters (content 0). Runtime not tested.",
            Resources = maps.Count,
            MultipleFilters = maps.Count(map => map.Filters > 1),
            ReadFailures = maps.Count(map => map.Detail != null),
            ResourcesWithChoices = maps.Count(map => map.Selections.Length != 0),
            ResourcesWithEquivalentChoices = maps.Count(map => map.Selections.Any(selection => selection.EquivalentChoices.Length != 0)),
            Maps = maps
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Read {report.Resources} installed territory resource names; " +
            $"{report.MultipleFilters} with multiple filter keys; {report.ResourcesWithChoices} with ordinary stage choices; " +
            $"{report.ReadFailures} with a read or catalog error.");

        byte[] Read(string path) => game.GetFile(path)?.Data ?? throw new FileNotFoundException(path);
    }
}
