#if AAA_HMAPSYNC_AFTERMATH_QA
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aaa.MapAdditionalContent;
using Dalamud.Plugin.Services;
using HMSync.Services;
using TimelineRecorder.Game;

namespace Aaa.MapStageRebuild;

internal sealed class MapAftermathQa : IDisposable
{
    internal enum Status { Waiting, NativePresent, Ready, Preparing, Visible, Busy, Retry, Failed, Restoring }
    internal sealed record View(bool City, long Generation, Status State);
    private sealed record Choice(long Generation, bool Aftermath);
    private readonly ZoneLoadService native;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly Func<bool> prepareScene;
    private readonly Cn758AdditionalContentAttachment attachment;
    private readonly AdditionalContentLoader loader;
    private View view = new(false, 0, Status.Waiting);
    private Choice? choice;
    private LoadedMapLayers.Identity? layout;
    private LoadedMapLayers.Scene? scene;
    private Task<AdditionalPhase>? phase;
    private long generation, observedUntil, nextScan, visibleDeadline;

    internal MapAftermathQa(ZoneLoadService native, IFramework framework, IDataManager data, IPluginLog log, Func<bool> prepareScene)
    {
        this.native = native;
        this.data = data;
        this.log = log;
        this.prepareScene = prepareScene;
        attachment = new(framework, log);
        loader = new(attachment, TimeProvider.System);
        native.ZoneWillChange += Reset;
    }

    internal View Current => Volatile.Read(ref view);
    internal void ObservePanel() => Volatile.Write(ref observedUntil, Environment.TickCount64 + 1500);
    internal void Select(View from, bool aftermath) => Interlocked.Exchange(ref choice, new(from.Generation, aftermath));

    private void Publish(bool city, Status state)
    {
        var next = new View(city, generation, state);
        if (next != Current) Volatile.Write(ref view, next);
    }

    internal void Advance(LoadedMapLayers.Scene? active)
    {
        bool city = active is { Territory: SolutionNineAftermath.CityTerritory, GPose: false };
        if (scene != active)
        {
            scene = active;
            Reset();
            Publish(city, loader.HasBatch ? Status.Restoring : Status.Waiting);
        }

        var wanted = Interlocked.Exchange(ref choice, null);
        if (wanted?.Generation != generation) wanted = null;
        if (wanted is { Aftermath: false })
        {
            if (!Restore()) { Publish(city, Status.Restoring); return; }
            Publish(city, Status.Waiting);
            wanted = null;
        }
        long now = Environment.TickCount64;
        if (wanted == null && (now < nextScan || !loader.HasBatch && now > Volatile.Read(ref observedUntil))) return;
        nextScan = now + (loader.HasBatch ? 200 : 1000);

        if (loader.HasBatch)
        {
            if (!city || Current.State == Status.Restoring || !attachment.CheckActiveLayout())
            {
                Publish(city, Restore() ? Status.Waiting : Status.Restoring);
                return;
            }
            var state = loader.Advance();
            if (state == LoadState.Ready && (Current.State == Status.Visible || attachment.HasVisibleCityModel()))
            {
                Publish(city, Status.Visible);
                return;
            }
            if (state == LoadState.Failed || now >= visibleDeadline)
            {
                PublishFailedAttempt(city);
                return;
            }
            Publish(city, Status.Preparing);
            return;
        }

        if (!city) { Publish(false, Status.Waiting); return; }
        if (!attachment.CheckAbi()) { Publish(true, Status.Failed); return; }
        if (LoadedMapLayers.Read(active!.Value, generation, out var current, SolutionNineAftermath.Lvb) is not { } snapshot ||
            current == null || snapshot.Resource != SolutionNineAftermath.Lvb ||
            snapshot.EffectiveFilterKey != SolutionNineAftermath.CityFilter || snapshot.Content != 0)
        {
            Publish(true, Status.Waiting);
            return;
        }
        if (layout == null || !layout.Matches(current))
        {
            layout = current;
            generation++;
            wanted = null;
        }
        if (snapshot.Layers.Any(layer => layer.Entries.Any(instance => instance.InstanceId == SolutionNineAftermath.RootId)))
        {
            Publish(true, Status.NativePresent);
            return;
        }

        phase ??= Task.Run(ReadOriginalPlacement);
        if (phase.IsFaulted || attachment.SessionDisabled || attachment.OwnershipUnresolved)
        {
            Publish(true, Status.Failed);
            return;
        }
        if (!phase.IsCompletedSuccessfully) { Publish(true, Status.Waiting); return; }
        if (wanted is not { Aftermath: true })
        {
            Publish(true, Current.State is Status.Busy or Status.Retry ? Current.State : Status.Ready);
            return;
        }

        var authored = phase.Result;
        var expected = new LoadedScene(snapshot.Resource, generation, SolutionNineAftermath.CityFilter);
        if (!prepareScene())
        {
            Publish(true, Status.Busy);
            return;
        }
        if (!native.InitializeSceneHooks())
        {
            Publish(true, Status.Failed);
            return;
        }
        if (!attachment.Bind(expected, current, authored.Entries[0]) || loader.Begin(expected, authored) == LoadState.Failed)
        {
            PublishFailedAttempt(city: true);
            return;
        }
        visibleDeadline = now + 15_000;
        Publish(true, Status.Preparing);
    }

    private void PublishFailedAttempt(bool city)
    {
        if (!Restore())
        {
            Publish(city, Status.Restoring);
            return;
        }
        Publish(city, attachment.SessionDisabled ? Status.Failed : Status.Retry);
    }

    private AdditionalPhase ReadOriginalPlacement()
    {
        var original = SolutionNineAftermath.Read(path => data.GetFile(path)?.Data ?? throw new FileNotFoundException(path));
        return new(SolutionNineAftermath.Lvb, SolutionNineAftermath.CityFilter, SolutionNineAftermath.CityFilter,
            [new(new(SolutionNineAftermath.Lgb, SolutionNineAftermath.GroupId, SolutionNineAftermath.LayerId,
                SolutionNineAftermath.RootId), SolutionNineAftermath.Prefab, original.RootPlacement)], RestoresNativeOverlay: true);
    }

    internal bool Restore()
    {
        if (!loader.Restore() || attachment.OwnershipUnresolved) return false;
        attachment.InvalidateScene();
        nextScan = 0;
        return true;
    }

    internal void Reset()
    {
        Interlocked.Exchange(ref choice, null);
        layout = null;
        generation++;
        try
        {
            if (!Restore()) log.Warning("AAA aftermath QA could not confirm release of its owned group.");
        }
        catch (Exception exception) { log.Error(exception, "AAA aftermath QA could not release its group before map load."); }
    }

    public void Dispose()
    {
        native.ZoneWillChange -= Reset;
        Reset();
    }
}
#endif
