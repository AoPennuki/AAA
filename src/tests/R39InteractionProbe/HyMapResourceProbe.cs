using System.Text;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Hyperborea;

internal static class HyMapResourceProbe
{
    internal static void Verify(string image, string sqpack)
    {
        using var input = File.OpenRead(image);
        Require(HyNativeEntries.VerifyImage(input), "native loader, territory and content entry points");
        Require(HyNativeEntries.VerifyStandEventRetirementImage(input), "native stand-event retirement and slot clear match");
        Console.WriteLine("PASS native stand-event retirement entry and slot clear");
        input.Position = 0;
        using var edited = new MemoryStream();
        input.CopyTo(edited);
        edited.Position = edited.Length - 1;
        edited.WriteByte((byte)(edited.GetBuffer()[edited.Length - 1] ^ 1));
        Require(HyNativeEntries.VerifyImage(edited), "unrelated file bytes do not gate supported native entry points");
        byte[] setup = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9, 0x48, 0x81, 0xC1, 0xC0, 0, 0, 0];
        byte[] hooked = [0xFF, 0x24, 0x25, 0xA0, 0x0D, 0, 0x40, 0x90, 0x90, 0x48, 0x81, 0xC1, 0xC0, 0, 0, 0];
        Require(HyNativeEntries.HasContentHookShape(hooked, setup), "observed Dalamud jump keeps the verified content body");
        hooked[9] ^= 1;
        Require(!HyNativeEntries.HasContentHookShape(hooked, setup), "content body modification is rejected");

        using var game = new Lumina.GameData(sqpack, new()
        {
            CacheFileResources = false, DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified
        });
        var catalog = HyMapCatalog.Load(game.Excel.GetSheet<TerritoryType>()!, game.Excel.GetSheet<PlaceName>()!,
            game.Excel.GetSheet<ContentFinderCondition>()!, game.FileExists);
        var maps = catalog.Search("").ToArray();
        Require(maps.Length >= 1000 && catalog.Search(" 1073 ").Single() == catalog.Find(1073),
            "catalog and numeric search");
        var present = maps.Where(row => game.FileExists(row.LayoutPath)).ToArray();
        Require(present.Length == maps.Length, $"all catalogued layouts are readable from local SqPack ({present.Length}/{maps.Length})");
        foreach (var kind in new[] { "Inn", "CityArea", "Raid2", "QuestBattle2" })
        {
            var sample = present.First(row => row.Category == kind);
            var file = game.GetFile(sample.LayoutPath);
            Require(file?.Data.Length > 32, $"{kind} layout is decodable");
            Console.WriteLine($"PASS {kind} native LVB {sample.Id}");
        }
        Require(present.Any(row => row.Category.Contains("PvP", StringComparison.OrdinalIgnoreCase) ||
            row.Category.Contains("Frontline", StringComparison.OrdinalIgnoreCase)), "battleground layouts");
        var phases = present.Where(row => row.Phases.Length != 0).ToArray();
        Require(phases.Length != 0 && present.Any(row => row.DefaultSpawn != null), "authored stages and catalogued landing coordinates");
        Require(present.Where(row => row.Spawns.Length == 0).All(row => row.DefaultSpawn == null),
            "no generated spawn on maps that lack a known location");
        Require(catalog.Find(136) is { IsHousing: true } && catalog.Find(339) is { IsHousing: true } &&
            catalog.Find(132) is { IsHousing: false } && catalog.Find(149) is { IsHousing: false },
            "both residential territory aliases are excluded without excluding regular cities or duties");
        Require(present.Where(row => row.Spawns.Length == 0).All(row => row.ExplorationSpawn == System.Numerics.Vector3.Zero) &&
            present.Where(row => row.DefaultSpawn is { } spawn && HyWorldRuntime.ValidPosition(spawn.Position))
                .All(row => row.ExplorationSpawn == row.DefaultSpawn!.Position),
            "exploration uses catalogued spawns or the world origin");
        VerifyRoomDutyEntry(game, present);
        foreach (uint id in new uint[] { 160, 297 })
        {
            var duty = catalog.Find(id);
            Require(duty is { InstanceContent: > 0 } && game.FileExists(duty.LayoutPath),
                $"reported duty {id} remains available as a local layout");
        }
        Console.WriteLine($"PASS {present.Length} local layouts; {phases.Sum(row => row.Phases.Length)} stages on {phases.Length} maps");
        Console.WriteLine($"{present.Count(row => row.DefaultSpawn == null)} maps have no catalogued spawn");
        foreach (var id in new uint[] { 1073, 1186, 1213 })
        {
            var map = catalog.Find(id)!;
            var directory = map.LayoutPath[..(map.LayoutPath.LastIndexOf('/') + 1)];
            var layers = new[] { "bg.lgb", "planmap.lgb" }.SelectMany(file =>
                game.GetFile<Lumina.Data.Files.LgbFile>(directory + file)?.Layers ?? []).ToArray();
            int sets = layers.SelectMany(row => row.LayerSetReferences ?? []).Select(row => row.LayerSetId).Distinct().Count();
            Console.WriteLine($"STATIC map {id}: {sets} referenced LayerSets, {layers.Count(row => row.FestivalID != 0)} festival layers in bg/planmap");
        }
        Console.WriteLine("Native Scene A/B/revert and on-screen evidence: NOT RUN");
    }

    private static void VerifyRoomDutyEntry(Lumina.GameData game, HyMap[] maps)
    {
        var sheet = game.Excel.GetSheet<TerritoryType>()!;
        var map = maps.First(candidate => candidate.InstanceContent != 0 && candidate.DefaultSpawn == null &&
            sheet.TryGetRow(candidate.Id, out var row) && row.ContentFinderCondition.RowId is > 0 and <= ushort.MaxValue);
        ushort content = (ushort)sheet.GetRow(map.Id).ContentFinderCondition.RowId;
        var names = game.Excel.GetSheet<PlaceName>()!;
        var duties = game.Excel.GetSheet<ContentFinderCondition>()!;
        var runtimeCatalog = HyMapCatalog.Load(sheet, names, duties, game.FileExists);
        uint crc = LoadedMapLayers.PathCrc32(Encoding.UTF8.GetBytes(map.LayoutPath));
        var offer = new RoomDutyOffer(Guid.NewGuid(), Guid.NewGuid(), $"layout-v2:{crc:x8}{map.Id:x8}:1:0:{content}",
            map.Id, content);
        Require(runtimeCatalog.Find(map.Id)?.ExplorationSpawn == System.Numerics.Vector3.Zero &&
            offer.MatchesResource(crc, content), "duty layout uses zero when there is no preset");
        var otherLayout = offer with { Layout = $"layout-v2:{(crc ^ 1):x8}{map.Id:x8}:1:0:{content}" };
        Require(runtimeCatalog.Find(map.Id) != null && !otherLayout.MatchesResource(crc, content),
            "a different layout CRC does not block local map entry");
        Require(HyMapCatalog.Load(sheet, names, duties, path => path != map.LayoutPath && game.FileExists(path)).Find(map.Id) == null,
            "a missing local LVB still prevents native loading");
        Console.WriteLine($"PASS duty {map.Id}: optional preset, layout mismatch advisory, and missing local resource");
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException($"HY map check failed: {label}");
    }
}
