using System.Diagnostics;
using Brio.Resources;

internal static class WorldIndexBootProbe
{
    internal static async Task Verify(string sqpack, string cache)
    {
        using var game = new Lumina.GameData(sqpack, new Lumina.LuminaOptions
        { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified, CacheFileResources = false });
        var timer = Stopwatch.StartNew();
        GameDataProvider.Initialize(game, cache);
        var provider = GameDataProvider.Instance;
        provider.StartWorldIndex();
        var firstTask = provider.WorldIndexTask ?? throw new Exception("startup did not start the index");
        provider.StartWorldIndex();
        if (!ReferenceEquals(firstTask, provider.WorldIndexTask)) throw new Exception("duplicate index tasks");
        Console.WriteLine($"Startup scheduled in {timer.ElapsedMilliseconds} ms before any selector exists");
        await firstTask;
        var catalog = provider.WorldCatalog;
        var model = "bgcommon/nature/earth/bgparts/earth01.mdl";
        var maps = catalog.AssemblyMaps(model).Select(m => m.Root).Order().ToArray();
        if (!catalog.AssemblyDirectoryReady || catalog.IndexedMaps != catalog.Maps.Count || maps.Length == 0)
            throw new Exception("ready index missing actual resource links");
        Console.WriteLine($"PASS {catalog.IndexedMaps}/{catalog.Maps.Count} maps; {maps.Length} Etheirys sources; {timer.ElapsedMilliseconds} ms; cache={catalog.LoadedFromDisk}");
        provider.StopWorldIndex();
        timer.Restart();
        GameDataProvider.Initialize(game, cache);
        provider = GameDataProvider.Instance;
        provider.StartWorldIndex();
        await provider.WorldIndexTask!;
        if (!provider.WorldCatalog.LoadedFromDisk || !provider.WorldCatalog.AssemblyMaps(model).Select(m => m.Root).Order().SequenceEqual(maps))
            throw new Exception("reopening did not reuse the complete index");
        Console.WriteLine($"PASS fresh provider restored the full index from disk in {timer.ElapsedMilliseconds} ms");
        provider.StopWorldIndex();
    }
}
