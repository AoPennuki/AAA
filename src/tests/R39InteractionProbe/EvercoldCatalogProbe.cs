using TimelineRecorder.Game;

internal static class EvercoldCatalogProbe
{
    internal static void Verify(string? sqpack = null)
    {
        var counts = EvercoldCharacterCatalog.Counts();
        Require(counts.Hair == 54, $"Evercold hair registry expected 54 entries, found {counts.Hair}.");
        Require(counts.Equipment == 255, $"Evercold equipment registry expected 255 entries, found {counts.Equipment}.");
        Require(counts.Vfx == 106, $"Evercold VFX registry expected 106 entries, found {counts.Vfx}.");
        Require(counts.Skills == 49, $"Evercold skill registry expected 49 entries, found {counts.Skills}.");
        Require(counts.Monsters == 20, $"Evercold monster registry expected 20 entries, found {counts.Monsters}.");
        Console.WriteLine($"PASS Evercold EX6 registry: hair={counts.Hair}, equipment={counts.Equipment}, " +
            $"vfx={counts.Vfx}, skills={counts.Skills}, monsters={counts.Monsters}.");

        if (sqpack is null) return;
        using var game = new Lumina.GameData(sqpack, new Lumina.LuminaOptions { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
        var actions = game.Excel.GetSheet<Lumina.Excel.Sheets.Action>();
        var models = game.Excel.GetSheet<Lumina.Excel.Sheets.ModelChara>();
        int missingSkills = EvercoldCharacterCatalog.Skills().Count(skill => !actions.HasRow(skill.ActionId));
        int missingMonsters = EvercoldCharacterCatalog.Monsters()
            .Count(monster => monster.Model <= 0 || !models.HasRow((uint)monster.Model));
        Console.WriteLine($"Client rows: missing skills={missingSkills}, missing monsters={missingMonsters}.");

        Brio.Resources.GameDataProvider.Initialize(game);
        foreach (ushort path in new ushort[] { 0, 101, 201, 301, 401, 501, 601, 701, 801, 901, 1101 })
        {
            int count = EvercoldCharacterCatalog.HairFor(Brio.Resources.GameDataProvider.Instance, path).Count();
            if (path == 0 || count != 0)
                Console.WriteLine($"HairFor dataPath={path}: {count} entries");
        }
        Console.WriteLine($"Hair model 101/196 exists: {game.FileExists("chara/human/c0101/obj/hair/h0196/model/c0101h0196_hir.mdl")}");

        var hairSheet = game.Excel.GetSheet<Lumina.Excel.Sheets.CharaMakeCustomize>();
        foreach (ushort lalafell in new ushort[] { 901, 1001 })
        {
            var entries = EvercoldCharacterCatalog.HairFor(Brio.Resources.GameDataProvider.Instance, lalafell).ToArray();
            Console.WriteLine($"Lalafell dataPath={lalafell}: {entries.Length} entries " +
                string.Join(",", entries.Select(entry => $"h{entry.Id}")));
        }
        foreach (uint row in new uint[] { 879, 880, 881, 1014, 1015, 1016 })
        {
            if (hairSheet.TryGetRow(row, out var customizeRow))
                Console.WriteLine($"CharaMakeCustomize {row}: feature={customizeRow.FeatureID}");
            else
                Console.WriteLine($"CharaMakeCustomize {row}: missing");
        }
        Console.WriteLine($"Lalafell hair models: c0901h0196={game.FileExists("chara/human/c0901/obj/hair/h0196/model/c0901h0196_hir.mdl")}, " +
            $"c1001h0196={game.FileExists("chara/human/c1001/obj/hair/h0196/model/c1001h0196_hir.mdl")}");

        var catalog = Brio.Resources.GameDataProvider.Instance.ActorModelCatalog;
        Console.WriteLine($"Actor model catalog entries: {catalog.Entries.Count}");
        foreach (var group in catalog.Entries.GroupBy(entry => entry.Category).OrderByDescending(group => group.Count()).Take(6))
            Console.WriteLine($"  category {group.Key}: {group.Count()}");
        var hairModels = catalog.Entries.Where(entry =>
            (entry.Name + " " + entry.ModelCode + " " + entry.Aliases).Contains("h0196", StringComparison.OrdinalIgnoreCase)
            || (entry.Name + " " + entry.ModelCode + " " + entry.Aliases).Contains("h0197", StringComparison.OrdinalIgnoreCase)
            || (entry.Name + " " + entry.ModelCode + " " + entry.Aliases).Contains("h0198", StringComparison.OrdinalIgnoreCase)).ToArray();
        Console.WriteLine($"Catalog entries mentioning h0196-h0198: {hairModels.Length}");
        foreach (var entry in hairModels.Take(6))
            Console.WriteLine($"  {entry.ModelId} {entry.Name} [{entry.Category}] {entry.ModelCode}");

        var items = game.Excel.GetSheet<Lumina.Excel.Sheets.Item>();
        foreach (uint itemId in new uint[] { 60000, 60128 })
        {
            if (!items.TryGetRow(itemId, out var item)) { Console.WriteLine($"Item {itemId}: missing"); continue; }
            var category = item.EquipSlotCategory.ValueNullable;
            var main = new FFXIVClientStructs.FFXIV.Client.Game.Character.EquipmentModelId { Value = item.ModelMain };
            Console.WriteLine($"Item {itemId}: name={item.Name.ToString()}, slotCategory={category?.RowId}, body={(category?.Body ?? 0)}, " +
                $"modelMain={main.Id},{main.Variant}");
            var modelPath = $"chara/equipment/e{main.Id:0000}/model/c0101e{main.Id:0000}_top.mdl";
            Console.WriteLine($"  body model {modelPath} exists={game.FileExists(modelPath)}");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
