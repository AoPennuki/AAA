#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aaa.MapStageP1;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;

namespace Aaa.MapStageRebuild;

internal sealed class MapRebuildRuntime(MapStageRuntime nativeHide, IDataManager data, IPluginLog log)
{
#if AAA_HMAPSYNC_NATURAL_LOAD_QA
    internal MapNativeStageQa? NativeQa { get; init; }
#endif
#if AAA_HMAPSYNC_AFTERMATH_QA
    internal MapAftermathQa? AftermathQa { get; init; }
#endif
    internal enum Stage { FollowGame, Ordinary, Aftermath, Battle }
    internal enum Status { Waiting, Ready, Applying, Applied, NativeAlreadyVisible, Rejected }
    internal sealed record View(long Generation, string? Resource, string? MapName, bool City,
        bool CanChooseOrdinary, bool CanRestoreAftermath, Stage Current, Status State, int Models = 0,
        int CollisionRecords = 0);
    private sealed record Choice(long Generation, string? Resource, Stage Stage);

    private View view = new(0, null, null, false, false, false, Stage.FollowGame, Status.Waiting);
    private Choice? requested;
    private LoadedMapLayers.Scene? scene;
    private string? resource;
    private long nativeGeneration;
    private long generation;
    private Stage selected;
    private Stage? pending;
    private long deadline;
    private Status state;
    private Task<SolutionNineAftermath.Dressing>? dressing;
    private bool reportedCatalogError;
    private ColdStageLayoutProof.Capture? coldBaseline;
    private Task<ColdStageLayoutProof.Profile?>? coldProfile;
    private uint coldTarget;
    private LoadedMapLayers.Snapshot? coldCompared;
    private ColdStageLayoutProof.Result? coldResult;

    internal void SetColdStageBaseline(LoadedMapLayers.Snapshot snapshot)
    {
        coldBaseline = snapshot.EffectiveFilterKey is { } filter && filter != 0 ? ColdStageLayoutCapture.FromSnapshot(snapshot, filter) : null;
        coldProfile = null;
        coldCompared = null;
        coldResult = null;
    }

    internal ColdStageLayoutProof.Result? ObserveColdStageProof(LoadedMapLayers.Snapshot snapshot)
    {
        if (coldBaseline is not { } baseline || snapshot.EffectiveFilterKey is not { } targetFilter ||
            targetFilter == 0 || targetFilter == baseline.Filter ||
            snapshot.Generation <= baseline.Generation ||
            !StringComparer.OrdinalIgnoreCase.Equals(snapshot.Resource, baseline.Resource)) return null;

        if (coldProfile == null || targetFilter != coldTarget)
        {
            coldTarget = targetFilter;
            coldCompared = null;
            coldProfile = Task.Run(() =>
            {
                try
                {
                    return ColdStageLayoutProof.Read(baseline.Resource, baseline.Filter, targetFilter,
                        path => data.GetFile(path)?.Data ?? throw new FileNotFoundException(path));
                }
                catch (Exception exception)
                {
                    log.Warning(exception, "AAA could not derive a cold-stage footprint for {Resource}.", baseline.Resource);
                    return null;
                }
            });
        }

        if (!coldProfile.IsCompletedSuccessfully || coldProfile.Result is not { } profile) return null;
        if (!ReferenceEquals(coldCompared, snapshot))
        {
            coldResult = ColdStageLayoutProof.Compare(profile, baseline, ColdStageLayoutCapture.FromSnapshot(snapshot, targetFilter));
            coldCompared = snapshot;
        }
        return coldResult;
    }

#if AAA_EMBED_HMAPSYNC
    private Task<int>? upstreamDressingCount;

    internal int? ObserveUpstreamDressingCatalog()
    {
        upstreamDressingCount ??= Task.Run(() =>
        {
            try { return new HMSync.Features.CutsceneDressing.DressingCatalog(log).Count; }
            catch (Exception exception)
            {
                log.Warning(exception, "AAA could not read the embedded HMapSync dressing catalog.");
                return 0;
            }
        });
        return upstreamDressingCount.IsCompletedSuccessfully ? upstreamDressingCount.Result : null;
    }
#endif

    internal static HmsSceneLoadPlan.Request BattleLoad => HmsSceneLoadPlan.LoadStage(
        new(SolutionNineAftermath.BattleTerritory, SolutionNineAftermath.Lvb), SolutionNineAftermath.CityTerritory);

    internal View Current => Volatile.Read(ref view);
    internal void ObservePanel() => nativeHide.ObservePanel();
    internal void Choose(View observed, Stage stage) =>
        Interlocked.Exchange(ref requested, new(observed.Generation, observed.Resource, stage));

    internal void Advance(LoadedMapLayers.Scene? active)
    {
        var native = nativeHide.Current;
        if (scene != active || !string.Equals(native.Resource, resource, StringComparison.Ordinal) ||
            (native.Generation != 0 && nativeGeneration != 0 && native.Generation != nativeGeneration))
        {
            scene = active;
            resource = native.Resource;
            nativeGeneration = native.Generation;
            generation++;
            selected = Stage.FollowGame;
            pending = null;
            state = Status.Waiting;
        }
        if (native.Generation != 0) nativeGeneration = native.Generation;
        bool city = active is { Territory: SolutionNineAftermath.CityTerritory } &&
            string.Equals(native.Resource, SolutionNineAftermath.Lvb, StringComparison.OrdinalIgnoreCase);
        bool settled = native.Count > 0 && native.Status is
            MapStageRuntime.Result.Ready or MapStageRuntime.Result.Following or MapStageRuntime.Result.Preview or MapStageRuntime.Result.Rejected;
        bool ordinary = city && settled;
        bool aftermath = ordinary && native.NativeAftermathAvailable;
        if (city)
        {
            dressing ??= Task.Run(() => SolutionNineAftermath.Read(path =>
                data.GetFile(path)?.Data ?? throw new FileNotFoundException(path)));
            if (!reportedCatalogError && dressing.Exception is { } failure)
            {
                reportedCatalogError = true;
                log.Warning(failure.GetBaseException(), "AAA could not verify the original Solution Nine aftermath dressing.");
            }
        }

        var choice = Interlocked.Exchange(ref requested, null);
        if (choice != null && choice.Generation == generation && choice.Resource == resource)
        {
            bool accepted = choice.Stage switch
            {
                Stage.FollowGame => native.Resource != null,
                Stage.Ordinary => ordinary,
                Stage.Aftermath => aftermath,
                _ => false
            };
            if (choice.Stage == Stage.Aftermath && aftermath && native.Selected < 0 &&
                native.Status is MapStageRuntime.Result.Ready or MapStageRuntime.Result.Following or MapStageRuntime.Result.Preview)
            {
                selected = native.NativeAftermathSelected ? Stage.Aftermath : Stage.FollowGame;
                pending = null;
                state = Status.NativeAlreadyVisible;
                log.Information("AAA stage B skipped: native aftermath scenery was already visible.");
            }
            else if (accepted)
            {
                pending = choice.Stage;
                state = Status.Applying;
                deadline = Environment.TickCount64 + 4000;
                if (choice.Stage == Stage.Aftermath) nativeHide.ChooseNativeAftermath(native);
                else nativeHide.Choose(native, choice.Stage == Stage.Ordinary ? 0 : -1);
            }
            else state = Status.Rejected;
        }
        else if (pending is { } desired)
        {
            bool observed = desired switch
            {
                Stage.FollowGame => native.Selected < 0 && !native.NativeAftermathSelected &&
                    native.Status is MapStageRuntime.Result.Following or MapStageRuntime.Result.Ready or MapStageRuntime.Result.NoStages,
                Stage.Ordinary => native.Status == MapStageRuntime.Result.Preview && native.AppliedStage == "peaceful",
                Stage.Aftermath => native.NativeAftermathSelected,
                _ => false
            };

            if (observed)
            {
                selected = desired;
                pending = null;
                state = Status.Applied;
            }
            else if (Environment.TickCount64 >= deadline)
            {
                pending = null;
                state = Status.Rejected;
            }
        }
        else if (state == Status.Waiting && native.Resource != null) state = Status.Ready;

        if (state == Status.Applied && pending == null &&
            ((selected == Stage.Aftermath && !native.NativeAftermathSelected) ||
             (selected == Stage.Ordinary && native.AppliedStage != "peaceful")))
        {
            // The independent hide tool or the game can relinquish the currently selected mode.
            selected = Stage.FollowGame;
            state = Status.Ready;
        }

        var catalog = city && dressing?.IsCompletedSuccessfully == true ? dressing.Result : null;
        var result = new View(generation, resource, native.Name, city, ordinary, aftermath, selected, state,
            catalog?.Models.Length ?? 0, catalog?.CollisionRecords ?? 0);
        if (result != Current) Volatile.Write(ref view, result);
    }
}

