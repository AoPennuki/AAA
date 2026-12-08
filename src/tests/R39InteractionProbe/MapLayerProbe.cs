#nullable enable
using TimelineRecorder.Game;
using static TimelineRecorder.Game.LoadedMapLayers;

internal static class MapLayerProbe
{
    internal static void Verify()
    {
        var unchanged = new Layer(10, 3, 0, 0, [new(300, 300, 0, 1, true)]) { Active = 1 };
        var previous = new Layer(20, 4, 12, 1,
            [new(1, 100, 0, 1, true), new(2, 101, 0, 1, false), new(3, 102, 5, 1, true)]) { Active = 2 };
        var current = new Layer(20, 4, 12, 2,
            [new(1, 100, 0, 1, false), new(2, 101, 0, 1, true), new(3, 102, 6, 1, true)]) { Active = 2 };
        var before = Capture([previous, unchanged], ["bg/replaced/phase-a.lgb", "bg/replaced/common.lgb"]);
        var after = before with
        {
            Filter = 21,
            Content = 22,
            CapturedAt = before.CapturedAt.AddSeconds(1),
            Layers = [unchanged, current],
            LayerResources = ["BG/REPLACED/COMMON.LGB", "bg/replaced/phase-b.lgb"],
            LayoutFestivals = new([new(12, 2)], [new(15, 1)])
        };
        var diff = Compare(before, after);
        var change = diff?.Layers.SingleOrDefault();
        Check(change is { Key: 20, Before: { Active: 2 }, After: { Active: 2 } } &&
            change.ActivityChanged.Select(item => (item.InstanceId, item.Active)).SequenceEqual([(100U, false), (101U, true)]) &&
            change.Removed.Single().SubId == 5 && change.Added.Single().SubId == 6 &&
            diff!.AddedResources.SequenceEqual(["bg/replaced/phase-b.lgb"]) &&
            diff.RemovedResources.SequenceEqual(["bg/replaced/phase-a.lgb"]) &&
            diff.PreviousFilter == 11 && diff.CurrentFilter == 21 && diff.PreviousContent == 12 && diff.CurrentContent == 22 &&
            diff.PreviousLayoutFestivals.Active.Single().Phase == 1 && diff.CurrentLayoutFestivals.Active.Single().Phase == 2,
            "map capture detects activity flips, sub-instance replacement and loaded resource changes even when counts match");

        bool unrelated = Compare(before, before)?.Layers.Count == 0 &&
            Compare(before, after with { Generation = 6 }) == null &&
            Compare(before, after with { Scene = after.Scene with { Map = 8 } }) == null &&
            Compare(before, after with { Scene = after.Scene with { GPose = true } }) == null &&
            Compare(before, after with { Resource = "bg/different.lvb" }) == null;
        Check(unrelated, "map capture refuses to compare a different layout generation, resource, GPose state or map");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logical = new TaskCompletionSource<LocalMapLayerCatalog.Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var request = new LocalMapLayerRequest((_, _) =>
        {
            started.TrySetResult();
            return logical.Task;
        }, (layout, _) => Task.FromResult(new LocalMapLayerCatalog.Snapshot(layout.Scene.Territory, layout.Resource,
            LocalMapLayerCatalog.Status.Ready, layout.LayerResources.Select(path => new LocalMapLayerCatalog.Resource(path, [])).ToArray())));
        request.Poll(before.Scene.Territory, refresh: false);
        started.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

        LocalMapLayerCatalog.Snapshot? latest = null;
        bool switched = SpinWait.SpinUntil(() =>
            (latest = request.Poll(after.Scene.Territory, refresh: false, layout: after)) != null, TimeSpan.FromSeconds(2)) &&
            latest!.Background == after.Resource && latest.Resources.Select(entry => entry.Path).SequenceEqual(after.LayerResources);
        logical.SetResult(new(before.Scene.Territory, "logical/default", LocalMapLayerCatalog.Status.Ready, []));
        bool stable = ReferenceEquals(latest, request.Poll(after.Scene.Territory, refresh: false, layout: after));
        Check(switched && stable, "loaded LGB catalog takes precedence over a late logical territory lookup for the same territory");
        VerifyFestivalStyles();
        VerifyObservedMapStages();
    }

    private static void VerifyFestivalStyles()
    {
        const string activePath = "bg/replaced/bg.lgb";
        var runtime = new Layer(20, 4, 12, 1, [new(1, 100, 0, 1, true)]) { Active = 1 };
        var layout = Capture([runtime], [activePath]) with
        {
            LayoutFestivals = new([new(12, 1)], [new(12, 2)]),
            GameFestivals = new([new(15, 7)], [])
        };
        var catalog = new LocalMapLayerCatalog.Snapshot(layout.Scene.Territory, layout.Resource, LocalMapLayerCatalog.Status.Ready, [
            new(activePath.ToUpperInvariant(), [
                new(21, "First", 1, 12, 1, ""),
                new(22, "Second", 2, 12, 2, ""),
                new(23, "Inactive", 2, 15, 7, ""),
                new(24, "Ordinary layer set", 1, 0, 0, "12, 15")
            ]),
            new("bg/replaced/unloaded.lgb", [new(25, "Unloaded resource", 1, 33, 1, "")])
        ]);
        var styles = LocalMapLayerCatalog.FindFestivalStyles(layout, catalog);
        var displayed = styles.Select(item => (item.Festival.Id, item.Festival.Phase, item.Status, item.Loaded, item.Active))
            .ToArray();
        Check(displayed.SequenceEqual(new (ushort, ushort, LocalMapLayerCatalog.FestivalStatus, int, int)[]
        {
            (12, 1, LocalMapLayerCatalog.FestivalStatus.Active, 1, 1),
            (12, 2, LocalMapLayerCatalog.FestivalStatus.Pending, 0, 0),
            (15, 7, LocalMapLayerCatalog.FestivalStatus.AssetOnly, 0, 0)
        }) && styles[0].Assets.Single().Layer.Name == "First" &&
            LocalMapLayerCatalog.FindFestivalStyles(layout, catalog with { Background = "bg/logical/other.lvb" })
                .Single().Assets.Count == 0 &&
            LocalMapLayerCatalog.FindFestivalStyles(layout, catalog with { Territory = 111 }).Length == 1,
            "current map styles use only actual loaded resources and distinguish festival assets from active and pending layout slots");
    }

    private static void VerifyObservedMapStages()
    {
        var ground = Stage(4, 400, true);
        const string resource = "bg/replaced/bg.lgb";
        var first = Capture([ground, Stage(8, 800, true), Stage(9, 900, false)], [resource]);
        var second = first with
        {
            Filter = 22, CapturedAt = first.CapturedAt.AddSeconds(1),
            Layers = [ground, Stage(8, 800, false), Stage(9, 900, true)]
        };
        var diff = Compare(first, second);
        var result = FindStageObservation(second, diff);
        bool eligible = result is { StableActiveLayers: 1, BeforeFilter: 11, AfterFilter: 22 } &&
            result.BeforeOnly.SequenceEqual(new ushort[] { 8 }) && result.AfterOnly.SequenceEqual(new ushort[] { 9 });
        var festivalTransition = second with { LayoutFestivals = new([new(12, 2)], []) };
        var replacedInstances = second with { Layers = [ground, Stage(8, 801, false), Stage(9, 900, true)] };
        var resourcesChanged = second with { LayerResources = [resource, "bg/replaced/extra.lgb"] };
        var firstWithTwo = first with
        {
            Layers = [ground, Stage(8, 800, true) with { Entries = [new(800, 800, 0, 1, true), new(801, 801, 0, 1, true)], Active = 2 },
                Stage(9, 900, false)]
        };
        var partial = second with
        {
            Layers = [ground, Stage(8, 800, false) with { Entries = [new(800, 800, 0, 1, false), new(801, 801, 0, 1, true)], Active = 1 },
                Stage(9, 900, true)]
        };
        bool refused = FindStageObservation(festivalTransition, Compare(first, festivalTransition)) == null &&
            FindStageObservation(replacedInstances, Compare(first, replacedInstances)) == null &&
            FindStageObservation(resourcesChanged, Compare(first, resourcesChanged)) == null &&
            FindStageObservation(partial, Compare(firstWithTwo, partial)) == null &&
            FindStageObservation(second with { Generation = second.Generation + 1 }, diff) == null &&
            FindStageObservation(second with { Filter = 11 }, Compare(first, second with { Filter = 11 })) == null;
        Check(eligible && refused, $"map stage observation: stable common layers and exclusive groups={eligible}, incompatible captures rejected={refused}");

        static Layer Stage(ushort key, uint id, bool active) => new(key, key, 0, 0,
            [new(id, id, 0, 1, active)]) { Active = active ? 1 : 0 };
    }

    private static Snapshot Capture(IReadOnlyList<Layer> layers, IReadOnlyList<string> paths) =>
        new(5, new(10, 7, false), "bg/replaced/level.lvb", 11, 12, paths, DateTimeOffset.UnixEpoch, layers,
            new([new(12, 1)], []), null);

    private static void Check(bool passed, string evidence)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {evidence}");
        if (!passed) Environment.ExitCode = 1;
    }
}
