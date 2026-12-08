using System.Numerics;
using Aaa.MapStageP1;

internal static class MapStageIntegrationProbe
{
    internal static void Verify()
    {
        const string tested = "bg/ex5/01_xkt_x6/twn/x6t1/level/x6t1.lvb";
        const string unverified = "bg/ex2/02_est_e3/evt/e3e4/level/e3e4.lvb";
        const string x6f3 = "bg/ex5/01_xkt_x6/fld/x6f3/level/x6f3.lvb";
        var stage = BuiltInStage.Find(tested, 1186) ?? throw new InvalidOperationException("Missing x6t1 stage.");
        bool catalog = stage.ValidatedInGame && stage.Choices.Count == 1 && BuiltInStage.Find(tested, 1) == null &&
            BuiltInStage.Find(x6f3) == null && BuiltInStage.Find(unverified) is { ValidatedInGame: false };
        var fixture = new Engine(stage);
        var driver = new HMapSyncStageVisibility(fixture);
        var baseline = fixture.Values.ToDictionary();
        var original = driver.Capture()!;
        bool hasAftermath = driver.HasOriginalScenery(original, 0);
        bool requested = driver.Select(original, 0, collision: false) == SelectionResult.Requested;
        bool canReturnToAftermath = driver.HasOriginalScenery(driver.Capture()!, 0);
        bool hidden = !fixture.Values[Engine.Changed].Value.Renders &&
            fixture.Values[Engine.Changed].Value.Collision == true &&
            fixture.Values[Engine.Common] == baseline[Engine.Common];
        bool restored = driver.FollowGame() && driver.Selected == -1 && !driver.HasOverride &&
            fixture.Values.All(entry => baseline[entry.Key] == entry.Value);
        bool markedAftermath = driver.HasOriginalScenery(driver.Capture()!, 0) && fixture.Values[Engine.Changed].Value.Renders;
        bool ordinaryAgain = driver.Select(driver.Capture(), 0, collision: false) == SelectionResult.Requested &&
            !fixture.Values[Engine.Changed].Value.Renders && driver.FollowGame();
        fixture.Values[Engine.Changed] = baseline[Engine.Changed] with { Value = baseline[Engine.Changed].Value with { Visible = false } };
        bool absentAftermathRejected = !driver.HasOriginalScenery(driver.Capture()!, 0);
        bool matched = catalog && requested && hidden && restored && hasAftermath && canReturnToAftermath &&
            markedAftermath && ordinaryAgain && absentAftermathRejected;
        Console.WriteLine($"{(matched ? "PASS" : "FAIL")} main DLL map stage gate: catalog={catalog}, " +
            $"A/B/A={requested && hidden && canReturnToAftermath && markedAftermath && ordinaryAgain}, missing B rejected={absentAftermathRejected}, common preserved={restored}");
        if (!matched) Environment.ExitCode = 1;
    }

    private sealed class Engine(BuiltInStage stage) : IStageInstanceEngine
    {
        internal static readonly StageInstanceKey Changed = new(1, 1, 2, 0, 3, 0, 1);
        internal static readonly StageInstanceKey Common = new(1, 1, 5, 0, 6, 0, 1);
        internal readonly Dictionary<StageInstanceKey, StageInstance> Values = new()
        {
            [Changed] = new(Changed, "sgbg_x6t1_q1_qic00", 0, 10, 11, 12, 13, new(true, Vector4.One, true)),
            [Common] = new(Common, "base", -1, 20, 21, 22, 23, new(true, Vector4.One, false)),
        };

        public StageInstanceFrame Read() =>
            new(new(1, stage.Lvb, false), stage, true, true, [], Values.ToDictionary());

        public bool TryApply(StageInstanceFrame expected, IReadOnlyList<StageInstanceWrite> changes, out bool rolledBack)
        {
            rolledBack = true;
            if (changes.Any(change => Values[change.Expected.Key] != change.Expected)) return false;
            foreach (var change in changes) Values[change.Expected.Key] = change.Expected with { Value = change.Value };
            return true;
        }
    }
}
