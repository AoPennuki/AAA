#if AAA_EMBED_HMAPSYNC
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Aaa.MapStageP1;
using HMSync.Services;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;

namespace Aaa.MapStageRebuild;

internal sealed class MapNativeStageQa(ZoneLoadService? loader, IDataManager data, IPluginLog log,
    Func<bool> prepareNativeLoad, Func<bool> ownsIsolatedScene) : IDisposable
{
    internal enum Status { Waiting, Ready, Checking, Restoring, Observed, Recovered, Failed, AbiUnavailable, CatalogUnavailable, NoPhases, LocalSceneRequired }
    internal sealed record View(string? Name, long Generation, string? Resource, uint[] Options, uint? Active, Status State)
    {
        internal ZoneLoadService.PhaseResult Diagnostic { get; init; }
    }
    private sealed record Pending(LoadedMapLayers.Snapshot Before, uint Target, bool Native, long Deadline);
    private sealed record Selection(View View, uint? Filter);
    private View view = new(null, 0, null, [], null, Status.Waiting);
    private Selection? selection;
    private Pending? pending;
    private Pending? unverifiedRestore;
    private ColdStageLayoutProof.Result? lastProof;
    private LoadedMapLayers.Snapshot? origin;
    private LoadedMapLayers.Identity? lastIdentity;
    private LoadedMapLayers.Scene? observedScene;
    private long generation;
    private long nextScan;
    private long visibleUntil;
    private MapLayoutAbi? layoutAbi;
    private string? catalogResource;
    private Task<ColdStageLayoutProof.Catalog?>? catalog;
    private Status status;
    private ZoneLoadService.PhaseResult diagnostic;
    private long travelSerial;
    private long restoreUntil;
    private ZoneLoadService.PhaseResult? recoveryReason;
    private static readonly IReadOnlySet<uint> NoGroups = new HashSet<uint>();

    internal View Current => Volatile.Read(ref view);
    internal bool IsTransitioning => pending != null;
    internal void ObservePanel() => Volatile.Write(ref visibleUntil, Environment.TickCount64 + 1500);
    internal void Select(View visible, uint? filter)
    {
        if (loader != null) Interlocked.Exchange(ref selection, new(visible, filter));
    }

    internal void Advance(LoadedMapLayers.Scene? active)
    {
        long now = Environment.TickCount64;
        if (loader?.HasMapCleanup == true && !ownsIsolatedScene())
        {
            Reset();
            return;
        }
        if (loader != null && travelSerial != loader.NativeTravelSerial)
        {
            travelSerial = loader.NativeTravelSerial;
            Reset();
        }
        var nativeResult = loader?.PollCurrentMapPhase() ?? ZoneLoadService.PhaseResult.Idle;
        if (pending is { } waiting && (now >= waiting.Deadline ||
            nativeResult is ZoneLoadService.PhaseResult.TimedOut or ZoneLoadService.PhaseResult.ActorUnavailable or
                ZoneLoadService.PhaseResult.ActorMoved or ZoneLoadService.PhaseResult.ScopeChanged))
            FailPending(waiting, nativeResult, now);
        if (restoreUntil != 0 && now >= restoreUntil) restoreUntil = 0;
        ObserveScene(active);
        var request = Interlocked.Exchange(ref selection, null);
        if (request != null && request.View.Generation != generation) request = null;
        if (request == null && (now < nextScan || pending == null && restoreUntil == 0 && now > Volatile.Read(ref visibleUntil))) return;
        nextScan = now + (pending != null || restoreUntil != 0 ? 200 : 1000);

        layoutAbi ??= MapLayoutAbi.ResolveCurrent();
        if (layoutAbi == null)
        {
            Volatile.Write(ref view, Current with { State = Status.AbiUnavailable });
            return;
        }

        if (active is not { GPose: false } scene || !data.GetExcelSheet<TerritoryType>().TryGetRow(scene.Territory, out var row))
        {
            Volatile.Write(ref view, Current with { State = pending == null ? Status.Waiting : status, Options = [] });
            return;
        }
        var mapName = row.PlaceName.ValueNullable?.Name.ToString();
        if (pending is { } transition && transition.Before.Scene != scene)
        {
            Volatile.Write(ref view, new(mapName, generation, null, [], null, status));
            return;
        }
        var background = row.Bg.ToString();
        string candidate = $"bg/{background}.lvb";
        string? actualResource = LoadedMapLayers.ActiveResource(candidate, out var initialIdentity);
        var groupRoots = catalog?.IsCompletedSuccessfully == true &&
            StringComparer.OrdinalIgnoreCase.Equals(actualResource, catalogResource)
            ? catalog.Result?.ProbeGroupRoots : null;
        if (initialIdentity == null || ColdStageLayoutCapture.Read(scene, generation, out var identity, candidate,
                layoutAbi.Value, groupRoots ?? NoGroups) is not { } snapshot || identity == null || !initialIdentity.Matches(identity))
        {
            Volatile.Write(ref view, new(mapName, generation, null, [], null, pending == null ? Status.Waiting : status));
            return;
        }
        if (snapshot.EffectiveFilterKey is not > 0)
        {
            Volatile.Write(ref view, new(mapName, generation, snapshot.Resource, [], null, pending == null ? Status.NoPhases : status));
            return;
        }
        uint filter = snapshot.EffectiveFilterKey.Value;
        snapshot = ObserveLayout(snapshot, identity);
        if (pending != null && !StringComparer.OrdinalIgnoreCase.Equals(snapshot.Resource, pending.Before.Resource))
        {
            Volatile.Write(ref view, new(mapName, generation, null, [], null, status));
            return;
        }
        if (origin == null || !StringComparer.OrdinalIgnoreCase.Equals(origin.Resource, snapshot.Resource) ||
            origin.Scene != snapshot.Scene)
        {
            if (loader?.OwnsCurrentMapPhase == true)
            {
                Volatile.Write(ref view, new View(mapName, generation, snapshot.Resource, [], null, Status.Failed)
                    { Diagnostic = ZoneLoadService.PhaseResult.ScopeChanged });
                return;
            }
            origin = snapshot;
            status = Status.Waiting;
        }
        else if (pending == null && groupRoots != null && loader?.OwnsCurrentMapPhase != true && origin.Generation == snapshot.Generation &&
            origin.EffectiveFilterKey == snapshot.EffectiveFilterKey && NativeSelectorMatches(snapshot, origin))
            origin = snapshot;
        if (!StringComparer.OrdinalIgnoreCase.Equals(catalogResource, snapshot.Resource))
        {
            catalogResource = snapshot.Resource;
            string resource = snapshot.Resource;
            catalog = Task.Run(() =>
            {
                try { return ColdStageLayoutProof.ReadCatalog(resource, path => data.GetFile(path)?.Data ?? throw new FileNotFoundException(path)); }
                catch (Exception exception)
                {
                    log.Warning(exception, "AAA could not read native stage definitions for {Resource}.", resource);
                    return null;
                }
            });
        }

        uint[] choices = [];
        if (catalog?.IsCompletedSuccessfully == true && catalog.Result is { } stageCatalog)
        {
            uint original = origin.EffectiveFilterKey!.Value;
            choices = stageCatalog.Choices(original, origin.Scene.Territory, origin.Content);
            if (status == Status.Waiting) status = Status.Ready;
            if (pending is { } inFlight && nativeResult == (inFlight.Native ? ZoneLoadService.PhaseResult.Restored : ZoneLoadService.PhaseResult.Loaded))
            {
                lastProof = Confirm(inFlight, snapshot, origin, stageCatalog);
                if (lastProof == ColdStageLayoutProof.Result.Confirmed)
                {
                    pending = null;
                    if (inFlight.Native)
                    {
                        unverifiedRestore = null;
                        loader!.ForgetCurrentMapPhase();
                    }
                    loader!.DisposeLoadHooks();
                    status = inFlight.Native && recoveryReason.HasValue ? Status.Recovered : Status.Observed;
                    diagnostic = recoveryReason ?? nativeResult;
                    recoveryReason = null;
                    log.Information("AAA observed native phase {Resource} filter {Filter} raw={Raw} territory={Territory} generation={Generation} layers={Layers} before={PriorLayers} restore={Restore}.",
                        snapshot.Resource, filter, snapshot.Filter, snapshot.NativeLayoutTerritory, snapshot.Generation,
                        snapshot.Layers.Count, inFlight.Before.Layers.Count, inFlight.Native);
                }
            }
            if (restoreUntil != 0 && origin.Scene == snapshot.Scene && origin.Resource == snapshot.Resource)
                Dispatch(null, snapshot, origin, original, choices, stageCatalog, now);
            else if (request != null && request.View.Generation == generation && request.View.Resource == snapshot.Resource)
                Dispatch(request.Filter, snapshot, origin, original, choices, stageCatalog, now);
        }

        var visibleStatus = pending != null || status == Status.Failed ? status :
            catalog?.IsCompleted == true && (!catalog.IsCompletedSuccessfully || catalog.Result == null) ? Status.CatalogUnavailable :
            catalog?.IsCompleted == true && choices.Length == 0
            ? Status.NoPhases : choices.Length == 0 ? Status.Waiting :
            status;
        Volatile.Write(ref view, new View(mapName, generation, snapshot.Resource, choices, filter, visibleStatus) { Diagnostic = diagnostic });
    }

    private void ObserveScene(LoadedMapLayers.Scene? scene)
    {
        if (scene == observedScene) return;
        var previous = observedScene;
        observedScene = scene;
        nextScan = 0;
        if (previous is not { } prior || scene is not { } current ||
            prior.Territory != current.Territory || prior.Map != current.Map)
        {
            lastIdentity = null;
            if (pending == null && loader?.OwnsCurrentMapPhase != true)
            {
                origin = null;
                status = Status.Waiting;
            }
        }
        Volatile.Write(ref view, new(null, ++generation, null, [], null, status));
    }

    private LoadedMapLayers.Snapshot ObserveLayout(LoadedMapLayers.Snapshot snapshot, LoadedMapLayers.Identity identity)
    {
        if (lastIdentity?.Matches(identity) == true) return snapshot;
        lastIdentity = identity;
        return snapshot with { Generation = ++generation };
    }

    private void FailPending(Pending waiting, ZoneLoadService.PhaseResult result, long now)
    {
        pending = null;
        unverifiedRestore = waiting.Native && result == ZoneLoadService.PhaseResult.Restored ? waiting : null;
        status = Status.Failed;
        diagnostic = result;
        log.Warning("AAA could not confirm native {Action} for {Resource} filter {Filter}. Native status {Result}, scenery proof {Proof}.",
            waiting.Native ? "restore" : "load", waiting.Before.Resource, waiting.Target, result,
            lastProof?.ToString() ?? "NoReadback");
        if (!waiting.Native && loader?.OwnsCurrentMapPhase == true)
        {
            recoveryReason = result;
            restoreUntil = now + 15_000;
        }
    }

    private static bool NativeSelectorMatches(LoadedMapLayers.Snapshot snapshot, LoadedMapLayers.Snapshot origin) =>
        snapshot.Filter == origin.Filter && snapshot.Content == origin.Content &&
        snapshot.NativeLayoutTerritory == origin.NativeLayoutTerritory;

    private static ColdStageLayoutProof.Result Confirm(Pending pending, LoadedMapLayers.Snapshot snapshot, LoadedMapLayers.Snapshot origin,
        ColdStageLayoutProof.Catalog catalog)
    {
        if (snapshot.Scene != pending.Before.Scene) return ColdStageLayoutProof.Result.WrongScene;
        if (snapshot.Generation <= pending.Before.Generation) return ColdStageLayoutProof.Result.SameGeneration;
        if (snapshot.EffectiveFilterKey != pending.Target) return ColdStageLayoutProof.Result.WrongFilter;
        if (pending.Native && !NativeSelectorMatches(snapshot, origin)) return ColdStageLayoutProof.Result.NativeSelectorMismatch;
        uint previous = pending.Before.EffectiveFilterKey!.Value;
        if (pending.Native && previous == pending.Target)
            return OriginalSceneryPresent(origin, snapshot, catalog) ? ColdStageLayoutProof.Result.Confirmed :
                ColdStageLayoutProof.Result.IncompleteBaseline;
        if (catalog.Between(previous, pending.Target, returningToOrigin: pending.Native) is not { } proof)
            return ColdStageLayoutProof.Result.MissingTransition;
        return ColdStageLayoutProof.Compare(proof, ColdStageLayoutCapture.FromSnapshot(pending.Before, proof.From),
            ColdStageLayoutCapture.FromSnapshot(snapshot, proof.To),
            pending.Native ? ColdStageLayoutCapture.FromSnapshot(origin, proof.To) : null);
    }

    private static bool OriginalSceneryPresent(LoadedMapLayers.Snapshot origin, LoadedMapLayers.Snapshot snapshot,
        ColdStageLayoutProof.Catalog stageCatalog)
    {
        if (origin.Resource != snapshot.Resource || origin.EffectiveFilterKey is not { } key ||
            snapshot.EffectiveFilterKey != key || !NativeSelectorMatches(snapshot, origin)) return false;
        var layouts = stageCatalog.Stages.FirstOrDefault(stage => stage.Key == key)?.Layers;
        if (layouts == null) return false;
        var original = ColdStageLayoutCapture.FromSnapshot(origin, key).Layers.ToDictionary(layer => layer.Id);
        var current = ColdStageLayoutCapture.FromSnapshot(snapshot, key).Layers.ToDictionary(layer => layer.Id);
        return layouts.All(layer => original.TryGetValue(layer.Id, out var prior) &&
            current.TryGetValue(layer.Id, out var now) &&
            prior.ActiveModelRoots.IsSubsetOf(now.ActiveModelRoots) &&
            prior.ActiveStageContent.IsSubsetOf(now.ActiveStageContent) &&
            prior.Colliders.All(pair => now.Colliders.TryGetValue(pair.Key, out var counts) && counts == pair.Value));
    }

    private void Dispatch(uint? selectionFilter, LoadedMapLayers.Snapshot snapshot, LoadedMapLayers.Snapshot origin,
        uint original, uint[] choices, ColdStageLayoutProof.Catalog stageCatalog, long now)
    {
        if (loader == null || pending != null || selectionFilter.HasValue && !choices.Contains(selectionFilter.Value)) return;
        if (restoreUntil == 0 || selectionFilter.HasValue) recoveryReason = null;
        uint desired = selectionFilter ?? original;
        uint current = snapshot.EffectiveFilterKey!.Value;
        bool restoring = desired == original;
        if (desired == current && (!restoring || !loader.OwnsCurrentMapPhase)) { status = Status.Ready; return; }
        if (snapshot.Resource != origin.Resource || snapshot.Scene != origin.Scene ||
            !snapshot.Resource.StartsWith("bg/", StringComparison.Ordinal) ||
            !snapshot.Resource.EndsWith(".lvb", StringComparison.OrdinalIgnoreCase) ||
            current != desired && stageCatalog.Between(current, desired, returningToOrigin: restoring) == null)
        {
            status = Status.Failed;
            diagnostic = ZoneLoadService.PhaseResult.ScopeChanged;
            return;
        }
        if (restoring && unverifiedRestore is { } previousRestore &&
            loader.CurrentPhaseResult == ZoneLoadService.PhaseResult.Restored &&
            current == original && NativeSelectorMatches(snapshot, origin))
        {
            // The engine already restored the original selector. Retain the preview's layer set
            // for verification so retrying cannot hide lingering preview content or reload the map.
            lastProof = null;
            pending = previousRestore with { Deadline = now + 20_000 };
            status = Status.Restoring;
            diagnostic = ZoneLoadService.PhaseResult.Restored;
            return;
        }
        if (!ownsIsolatedScene()) { status = Status.LocalSceneRequired; return; }
        if (!loader.InitializeSceneHooks()) { status = Status.AbiUnavailable; return; }
        if (restoring)
        {
            if (!loader.OwnsCurrentMapPhase || !prepareNativeLoad()) { status = Status.Failed; diagnostic = ZoneLoadService.PhaseResult.Busy; return; }
            loader.Revert();
            diagnostic = loader.CurrentPhaseResult;
        }
        else
        {
            string background = snapshot.Resource[3..^4];
            diagnostic = loader.LoadCurrentMapPhase(new(snapshot.Scene.Territory, background, snapshot.Filter, current),
                desired, prepareNativeLoad);
        }
        if (diagnostic != (restoring ? ZoneLoadService.PhaseResult.Restoring : ZoneLoadService.PhaseResult.Loading))
        {
            loader.DisposeLoadHooks();
            status = Status.Failed;
            if (diagnostic == ZoneLoadService.PhaseResult.CreateSceneMissing && !restoring && loader.OwnsCurrentMapPhase)
            {
                recoveryReason = diagnostic;
                restoreUntil = now + 15_000;
            }
            else if (diagnostic is not (ZoneLoadService.PhaseResult.SceneNotReady or ZoneLoadService.PhaseResult.Busy))
                restoreUntil = 0;
            return;
        }
        restoreUntil = 0;
        unverifiedRestore = null;
        lastProof = null;
        pending = new(snapshot, desired, restoring, now + 20_000);
        status = restoring ? Status.Restoring : Status.Checking;
    }

    internal void Reset()
    {
        loader?.ForgetCurrentMapPhase();
        loader?.DisposeLoadHooks();
        Interlocked.Exchange(ref selection, null);
        pending = null;
        unverifiedRestore = null;
        lastProof = null;
        origin = null;
        lastIdentity = null;
        observedScene = null;
        restoreUntil = 0;
        diagnostic = ZoneLoadService.PhaseResult.Idle;
        recoveryReason = null;
        nextScan = 0;
        status = Status.Waiting;
        Volatile.Write(ref view, new(null, ++generation, null, [], null, status));
    }

    internal async Task RestoreForUnloadAsync(IFramework framework, Func<LoadedMapLayers.Scene?> currentScene,
        Func<bool> releaseForRestore)
    {
        if (loader == null) return;
        bool restoreIssued = false;
        long deadline = Environment.TickCount64 + 35_000;
        long nextInspection = 0;
        while (!framework.IsFrameworkUnloading && Environment.TickCount64 < deadline)
        {
            bool finished = await framework.RunOnTick(() =>
            {
                if (!loader.HasMapCleanup) return true;
                if (!ownsIsolatedScene()) { Reset(); return true; }
                var result = loader.PollCurrentMapPhase();
                if (!loader.HasMapCleanup) return true;
                if (!loader.OwnsCurrentMapPhase) return false;
                if (currentScene() is not { } scene || origin == null || scene.Territory != origin.Scene.Territory || scene.Map != origin.Scene.Map)
                {
                    // Travel/logout wins over a restoration of the previous map, including on plugin unload.
                    return result == ZoneLoadService.PhaseResult.ScopeChanged;
                }
                if (scene.GPose || result is ZoneLoadService.PhaseResult.Loading or ZoneLoadService.PhaseResult.Restoring) return false;
                long now = Environment.TickCount64;
                if (now < nextInspection) return false;
                nextInspection = now + 150;
                if (result == ZoneLoadService.PhaseResult.Restored)
                {
                    if (layoutAbi == null || catalog?.IsCompletedSuccessfully != true || catalog.Result is not { } stageCatalog ||
                        ColdStageLayoutCapture.Read(scene, generation, out var identity, origin.Resource, layoutAbi.Value,
                            stageCatalog.ProbeGroupRoots) is not { } restored || identity == null)
                        return false;
                    restored = ObserveLayout(restored, identity);
                    var restore = pending is { Native: true } ? pending : unverifiedRestore;
                    if (restore != null
                        ? Confirm(restore, restored, origin, stageCatalog) != ColdStageLayoutProof.Result.Confirmed
                        : !OriginalSceneryPresent(origin, restored, stageCatalog))
                        return false;
                    log.Information("AAA confirmed native original selector, actor position, scenery and collider readback before plugin unload.");
                    loader.ForgetCurrentMapPhase();
                    return true;
                }
                if (restoreIssued || !ownsIsolatedScene() || !releaseForRestore() || !loader.InitializeSceneHooks()) return false;
                loader.Revert();
                restoreIssued = loader.CurrentPhaseResult is ZoneLoadService.PhaseResult.Restoring or ZoneLoadService.PhaseResult.CreateSceneMissing;
                return false;
            }, delayTicks: 1).ConfigureAwait(false);
            if (finished) return;
        }
        if (loader.HasMapCleanup)
            log.Warning("AAA could not verify original scenery before unload, status={Status}.", loader.CurrentPhaseResult);
    }

    public void Dispose()
    {
        Reset();
        loader?.Dispose();
    }

    internal bool ReleaseForTravel()
    {
        if (pending != null) return false;
        if (loader?.OwnsCurrentMapPhase == true)
        {
            restoreUntil = Environment.TickCount64 + 15_000;
            nextScan = 0;
            return false;
        }
        loader?.DisposeLoadHooks();
        return true;
    }
}
#endif
