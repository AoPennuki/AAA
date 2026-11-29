#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;

namespace Aaa.MapAdditionalContent;

internal sealed class MapAdditionalContentRuntime
{
    internal enum Status
    {
        WaitingForMap, NoReviewedContent, DisasterSceneryPending, AlreadyPresent, QaOnly, Unavailable, Ready, Preparing,
        Activated, Restoring, Failed
    }

    internal sealed record View(string? MapName, Status State, long Revision, int OwnedCount = 0);
    private sealed record Request(long Revision, bool Load);

    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly Cn758AdditionalContentAttachment attachment;
    private readonly AdditionalContentLoader loader;
    private View view = new(null, Status.WaitingForMap, 0);
    private Request? requested;
    private LoadedMapLayers.Scene? scene;
    private LoadedMapLayers.Identity? identity;
    private AdditionalPhase? phase;
    private long revision;
    private long visibleUntil;
    private long nextScan;
    private bool? abi;
    private bool catalogFailed;
    private bool stableLayoutObserved;

    internal MapAdditionalContentRuntime(IFramework framework, IDataManager data, IPluginLog log)
    {
        this.data = data;
        this.log = log;
        attachment = new(framework, log);
        loader = new(attachment, TimeProvider.System);
    }

    internal View Current => Volatile.Read(ref view);
    internal void ObservePanel() => Volatile.Write(ref visibleUntil, Environment.TickCount64 + 1500);
    internal void Choose(View observed, bool load) => Interlocked.Exchange(ref requested, new(observed.Revision, load));

    internal void Advance(LoadedMapLayers.Scene? active)
    {
        var request = Interlocked.Exchange(ref requested, null);
        if (scene != active)
        {
            scene = active;
            identity = null;
            nextScan = 0;
            stableLayoutObserved = false;
            attachment.InvalidateScene();
            bool restored = Restore();
            UpdateView(null, restored ? Status.WaitingForMap : Status.Restoring, ++revision);
            request = null;
        }

        if (request != null && request.Revision == Current.Revision && !request.Load)
        {
            if (Restore()) nextScan = 0;
            else UpdateView(Current.MapName, Status.Restoring, revision);
            request = null;
        }

        if (loader.HasBatch)
        {
            if (Current.State == Status.Restoring)
            {
                if (Restore()) nextScan = 0;
                else return;
            }
            else if (!attachment.CheckActiveLayout())
            {
                attachment.InvalidateScene();
                UpdateView(Current.MapName, Restore() ? Status.WaitingForMap : Status.Restoring, ++revision);
                return;
            }
            else
            {
                var state = loader.Advance();
                UpdateView(Current.MapName, StateAfter(state), revision);
                return;
            }
        }

        if (active == null) return;
        long now = Environment.TickCount64;
        bool wantsLoad = request is { Load: true } && request.Revision == Current.Revision &&
            Current.State is Status.Ready or Status.Failed;
        if (!wantsLoad && (now > Volatile.Read(ref visibleUntil) || now < nextScan)) return;
        nextScan = now + 1000;

        var status = Inspect(active.Value, out string? mapName, out var ready);
        if (status != Status.Ready || ready == null)
        {
            stableLayoutObserved = false;
            UpdateView(mapName, status, revision);
            return;
        }

        var (current, layout, definition) = ready.Value;
        if (identity == null || !identity.Matches(layout))
        {
            identity = layout;
            wantsLoad = false;
            stableLayoutObserved = false;
            current = current with { Generation = ++revision };
        }

        if (!stableLayoutObserved)
        {
            stableLayoutObserved = true;
            UpdateView(mapName, Status.WaitingForMap, revision);
            return;
        }

        if (!wantsLoad)
        {
            UpdateView(mapName, Current.State == Status.Failed ? Status.Failed : Status.Ready, revision);
            return;
        }

        log.Information("AAA additional map QA preparing {Count} placements in {Resource} from filter {FromFilter} to {Filter}.",
            definition.Entries.Length, current.Resource, current.NativeFilter, definition.Filter);
        var result = attachment.Bind(current, layout) ? loader.Begin(current, definition) : LoadState.Failed;
        if (result == LoadState.Failed)
            log.Warning("AAA additional map QA declined or rolled back the x6f3 batch. Own groups remaining: {Count}.",
                attachment.OwnedCount);
        UpdateView(mapName, StateAfter(result), revision);
    }

    private Status StateAfter(LoadState state) => state switch
    {
        LoadState.Waiting => Status.Preparing,
        LoadState.Ready => Status.Activated,
        _ => loader.HasBatch || attachment.OwnershipUnresolved ? Status.Restoring : Status.Failed
    };

    internal bool Restore()
    {
        bool restored = loader.Restore() && !attachment.OwnershipUnresolved;
        if (restored) attachment.InvalidateScene();
        return restored;
    }

    private unsafe Status Inspect(LoadedMapLayers.Scene active, out string? name,
        out (LoadedScene, LoadedMapLayers.Identity, AdditionalPhase)? ready)
    {
        name = null;
        ready = null;
        var sheet = data.GetExcelSheet<TerritoryType>();
        if (!sheet.TryGetRow(active.Territory, out var row)) return Status.WaitingForMap;
        string background = row.Bg.ToString();
        string? candidate = background.Contains("/level/", StringComparison.Ordinal) ? $"bg/{background}.lvb" : null;
        var path = LoadedMapLayers.ActiveResource(candidate, out var layout);
        if (path == null || layout == null) return Status.WaitingForMap;
        if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
            name = row.PlaceName.ValueNullable?.Name.ToString();
        if (string.Equals(path, X6t1DisasterScene.Resource, StringComparison.OrdinalIgnoreCase))
            return Status.DisasterSceneryPending;
        if (!string.Equals(path, X6f3AdditionalContent.Resource, StringComparison.OrdinalIgnoreCase))
            return Status.NoReviewedContent;
        if (name == null && sheet.TryGetRow(X6f3AdditionalContent.Territory, out var reviewed))
            name = reviewed.PlaceName.ValueNullable?.Name.ToString();

        if (!Cn758AdditionalContentAttachment.EnabledInBuild) return Status.QaOnly;
        if (active.GPose || active.Territory != X6f3AdditionalContent.Territory) return Status.Unavailable;
        if (attachment.SessionDisabled || attachment.OwnershipUnresolved) return Status.Unavailable;
        abi ??= attachment.CheckAbi();
        if (abi != true) return Status.Unavailable;

        var snapshot = LoadedMapLayers.Read(active, revision, out var verified, candidate);
        if (snapshot == null || verified == null || !layout.Matches(verified) ||
            !snapshot.LayerResources.Contains(X6f3AdditionalContent.GroupResource, StringComparer.OrdinalIgnoreCase))
            return Status.WaitingForMap;
        if (!Cn758AdditionalContentAttachment.TryGetEffectiveFilter((LayoutManager*)verified.Layout, out uint filter))
            return Status.Unavailable;
        var present = snapshot.Layers.Where(layer => layer.Key == X6f3AdditionalContent.LayerKey).ToArray();
        if (present.Length != 0)
            return present.Length == 1 && present[0].Group == X6f3AdditionalContent.LayerGroup && present[0].Active == 20
                ? Status.AlreadyPresent : Status.Unavailable;
        if (filter != X6f3AdditionalContent.NativeFilter) return Status.Unavailable;

        if (catalogFailed) return Status.Unavailable;
        try
        {
            phase ??= X6f3AdditionalContent.Read(path =>
                data.GetFile(path)?.Data ?? throw new FileNotFoundException(path));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OverflowException)
        {
            catalogFailed = true;
            log.Warning(error, "AAA could not verify the installed x6f3 additional content manifest.");
            return Status.Unavailable;
        }
        ready = (new(path, revision, filter), verified, phase);
        return Status.Ready;
    }

    private void UpdateView(string? name, Status state, long currentRevision)
    {
        var next = new View(name, state, currentRevision, attachment.OwnedCount);
        if (next != Current) Volatile.Write(ref view, next);
    }
}

