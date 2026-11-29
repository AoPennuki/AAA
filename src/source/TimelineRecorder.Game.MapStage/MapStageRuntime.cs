#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System.Threading;
using Brio.Resources;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;

namespace Aaa.MapStageP1;

internal readonly record struct SceneIdentity(long Generation, string LoadedLvb, bool GPose);
internal enum SelectionResult { UnverifiedOrNotLoaded, NativeRejected, Requested, Observed }

internal sealed class MapStageRuntime
{
    internal enum Result { Following, Ready, Loading, NoStages, AbiUnavailable, Rejected, Restoring, Preview }
    internal sealed record View(string? Resource, int Count, int Selected, Result Status, string? Name = null,
        long Generation = 0, string? AppliedStage = null, bool NativeAftermathAvailable = false,
        bool NativeAftermathSelected = false, int NativeFilterCount = 0);
    internal View Current => Volatile.Read(ref view);

    private readonly Cn758StageInstanceEngine engine;
    private readonly HMapSyncStageVisibility driver;
    private readonly IPluginLog log;
    private View view = new(null, 0, -1, Result.Loading);
    private LoadedMapLayers.Scene? scene;
    private string? candidateResource;
    private string? candidateName;
    private long requestedUntil;
    private long nextScan;
    private bool restoring;
    private bool selectAftermath;
    private bool selectedAftermath;
    private bool? abi;

    // Each choice carries the snapshot that exposed it so a delayed click cannot
    // change the same letter on a different map after a zone or GPose transition.
    private sealed record Selection(View View, int Phase, bool Aftermath = false);
    private Selection? requested;

    internal MapStageRuntime(IFramework framework, IPluginLog log)
    {
        this.log = log;
        engine = new(() => framework.IsInFrameworkUpdateThread, () => scene, () => candidateResource);
        driver = new(engine);
    }

    internal void ObservePanel() => Volatile.Write(ref requestedUntil, Environment.TickCount64 + 1500);
    internal void Choose(View visible, int phase) => Interlocked.Exchange(ref requested, new(visible, phase));
    internal void ChooseNativeAftermath(View visible) => Interlocked.Exchange(ref requested, new(visible, -1, true));

    internal void Advance(LoadedMapLayers.Scene? activeScene)
    {
        bool changed = scene != activeScene;
        scene = activeScene;
        if (changed)
        {
            restoring = driver.HasOverride || driver.Selected >= 0;
            selectAftermath = selectedAftermath = false;
            SetCandidate(activeScene);
            Volatile.Write(ref view, new(null, 0, -1, Result.Loading));
            nextScan = 0;
        }

        var request = Interlocked.Exchange(ref requested, null);
        bool sameMap = !changed && request != null && request.View.Generation == Current.Generation &&
            request.View.Resource == Current.Resource;
        if (sameMap && request is { Phase: -1 } &&
            (!request.Aftermath || Current.NativeAftermathAvailable))
        {
            restoring = true;
            selectAftermath = request.Aftermath;
            selectedAftermath = false;
        }
        bool select = sameMap && request is { Phase: >= 0 } && !restoring && request.Phase < Current.Count;
        long now = Environment.TickCount64;
        if (activeScene == null || (!select && request?.Phase != -1 && now < nextScan)) return;

        nextScan = now + 1000;

        if (restoring)
        {
            if (!Restore())
            {
                Volatile.Write(ref view, Current with { Count = 0, Status = Result.Restoring });
                return;
            }
        }

        string? resource = LoadedMapLayers.ActiveResource(candidateResource, out var identity);
        if (resource == null)
        {
            Volatile.Write(ref view, new(null, 0, -1, Result.Loading));
            return;
        }
        // The other source mappings remain available to the isolated test host.
        // Only the CN 7.58 x6t1 rendering and restoration cycle has visual evidence.
        string? name = StringComparer.OrdinalIgnoreCase.Equals(resource, candidateResource) ? candidateName : null;
        int filterCount = CountNativeFilters(identity);
        var stage = BuiltInStage.Find(resource, activeScene.Value.Territory);
        if (stage is not { ValidatedInGame: true })
        {
            Volatile.Write(ref view, new(resource, 0, -1, Result.NoStages, name, NativeFilterCount: filterCount));
            return;
        }
        if (!select && request == null && !driver.HasOverride && !selectAftermath &&
            now > Volatile.Read(ref requestedUntil))
        {
            if (Current.Resource != resource)
                Volatile.Write(ref view, new(resource, 0, -1, Result.Loading, name, NativeFilterCount: filterCount));
            return;
        }
        abi ??= engine.CheckClientAbi();
        if (abi != true)
        {
            Volatile.Write(ref view, new(resource, 0, -1, Result.AbiUnavailable, name, NativeFilterCount: filterCount));
            return;
        }
        var before = driver.Capture();
        if (before is not { Complete: true, Stage: not null })
        {
            Volatile.Write(ref view, new(resource, 0, driver.Selected, Result.Loading, name, NativeFilterCount: filterCount));
            return;
        }
        if (select && (before.Identity.Generation != request!.View.Generation ||
            !StringComparer.OrdinalIgnoreCase.Equals(resource, request.View.Resource))) select = false;
        int phase = select ? request!.Phase : driver.Selected;
        var status = select || phase >= 0 ? Apply(stage, before, phase, select) :
            request?.Phase == -1 ? Result.Following : Result.Ready;
        string? appliedStage = status == Result.Preview && phase >= 0 ? stage.Choices[phase].Name : null;
        bool aftermath = stage.Choices.Count == 1 && stage.Choices[0].Name == "peaceful" &&
            driver.HasOriginalScenery(before, 0);
        bool nativeAftermathVisible = aftermath && !driver.HasOverride &&
            before.Instances.Values.Any(part => part.HideState == 0 && part.Value.Renders);
        if (select) selectedAftermath = selectAftermath = false;
        if (selectAftermath)
        {
            selectedAftermath = nativeAftermathVisible;
            selectAftermath = false;
            if (!selectedAftermath) status = Result.Rejected;
            log.Information("AAA stage B native aftermath readback: {Visible}.", selectedAftermath);
        }
        selectedAftermath &= nativeAftermathVisible;
        Volatile.Write(ref view, new(resource, stage.Choices.Count, driver.Selected, status, name,
            before.Identity.Generation, appliedStage, aftermath, selectedAftermath, filterCount));
    }

    private static unsafe int CountNativeFilters(LoadedMapLayers.Identity? identity)
    {
        if (identity == null || !LoadedMapLayers.IsCurrent(identity)) return 0;
        var filters = ((LayoutManager*)identity.Layout)->Filters;
        if (filters.LongCount is <= 0 or > 1024) return 0;
        var keys = new HashSet<uint>();
        foreach (var entry in filters)
            if (entry.Item2.Value != null && entry.Item2.Value->Key != 0)
                keys.Add(entry.Item2.Value->Key);
        return keys.Count;
    }

    private Result Apply(BuiltInStage stage, StageInstanceFrame before, int phase, bool userSelected)
    {
        var result = driver.Select(before, phase, collision: false);
        if (!userSelected && result == SelectionResult.Observed) return Result.Preview;
        var after = driver.Capture();
        bool observed = (result is SelectionResult.Observed or SelectionResult.Requested) &&
            after is { Complete: true } && after.Identity == before.Identity &&
            after.Instances.Values.Where(part => part.HideState == phase).All(part => !part.Value.Renders) &&
            (stage.Choices[phase].VisibleState < 0 ||
                after.Instances.Values.Any(part => part.HideState == stage.Choices[phase].VisibleState && part.Value.Renders));
        if (userSelected)
            log.Information("AAA map stage {Phase} {Result} {Readback} visible {Before} -> {After}",
                phase, result, observed, before.Instances.Values.Count(part => part.Value.Renders),
                after?.Instances.Values.Count(part => part.Value.Renders));
        if (observed) return Result.Preview;
        if (driver.HasOverride) restoring = true;
        return Result.Rejected;
    }

    private void SetCandidate(LoadedMapLayers.Scene? active)
    {
        candidateResource = candidateName = null;
        if (active == null || GameDataProvider.Instance is not { } data ||
            !data.GetExcelSheet<TerritoryType>().TryGetRow(active.Value.Territory, out var row)) return;
        var background = row.Bg.ToString();
        if (!background.Contains("/level/", StringComparison.Ordinal)) return;
        candidateResource = $"bg/{background}.lvb";
        var name = row.PlaceName.ValueNullable?.Name.ToString();
        if (!string.IsNullOrWhiteSpace(name)) candidateName = name;
    }

    internal bool Restore()
    {
        var wasOverridden = driver.HasOverride;
        restoring = !driver.FollowGame();
        if (wasOverridden && !restoring) log.Information("AAA map stage restored the native layout.");
        return !restoring;
    }

    internal bool ReleaseForNativeSceneLoad()
    {
        Interlocked.Exchange(ref requested, null);
        selectAftermath = selectedAftermath = false;
        nextScan = 0;
        return Restore();
    }
}
