#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Aaa.MapAdditionalContent;
using Aaa.MapStageRebuild;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using Lumina.Excel.Sheets;
using TimelineRecorder.Mirror.Aaa;
using LayerKey = Aaa.MapStageRebuild.ColdStageLayoutProof.LayerKey;

namespace TimelineRecorder.Game;

internal sealed unsafe class NativeDutyLayerEvidence(IDataManager data, IPluginLog log)
{
    private (uint Territory, ushort Content) scope;
    private Task<(uint ResourceCrc, DutyLayerEvidence? Evidence)>? preparing;
    private uint resourceCrc;
    private DutyLayerEvidence? catalog;
    private long nextSample;
    private nint layoutAddress;
    private DutyLayerObservation observation;
    private readonly NativeDutyWorldVfx worldVfx = new();
    private readonly NativeDutySchedulerVfx scheduler = new();
    private AaaDutyVfx[]? observedScheduler;
    internal Func<IReadOnlySet<nint>>? ReadOwnedVfxGraphics { private get; init; }

    internal void ResetScheduler()
    {
        scheduler.Reset();
        observedScheduler = null;
    }

    internal void ObserveScheduler(MirrorDutyScene scene, Guid visit)
    {
        if (ReadOwnedVfxGraphics is not { } owned)
        {
            ResetScheduler();
            return;
        }
        worldVfx.Read(scene.LayoutAddress, visit, AaaDutyVfx.Capacity);
        observedScheduler = scheduler.Read(scene.LayoutAddress, visit, worldVfx.LayoutGraphics, owned,
            AaaDutyVfx.SchedulerCapacity, observeBetweenFrames: true);
    }

    internal AaaDutyEffects? Capture(MirrorDutyScene scene, Guid visit)
    {
        var effects = NativeDutyEffects.Capture(scene, visit);
        var layers = Read(new(scene.Territory, scene.Content), scene.LayoutAddress);
        var vfx = worldVfx.Read(scene.LayoutAddress, visit, AaaDutyVfx.Capacity);
        var sceneVfx = observedScheduler;
        long now = Environment.TickCount64;
        if (effects == null && !layers.HasVariants && vfx == null && sceneVfx == null) return null;
        return (effects ?? new(visit, scene.Content, 0, [], [])) with
        {
            LayerSelection = layers.HasVariants ? new(layers.Selection) : null,
            WorldVfx = vfx,
            SchedulerVfx = sceneVfx,
            SchedulerPulses = sceneVfx == null ? null : scheduler.ReadPulses(now),
            PulsesMeasuredAt = sceneVfx == null ? null : now
        };
    }

    internal bool SupportsTransition(MirrorDutyLayout requested, uint from, uint to) =>
        scope == (requested.Territory, requested.Content) && catalog?.SupportsTransition(from, to) == true;

    internal DutyLayerObservation Read(MirrorDutyLayout requested, nint expectedAddress = 0, uint? explicitLocalFilter = null)
    {
        // Maintain one bounded resource read per client. The task reads installed assets only.
        if (scope != (requested.Territory, requested.Content))
        {
            if (preparing is { IsCompleted: false }) return default;
            if (preparing?.Exception is { } previous) log.Debug(previous.GetBaseException(), "AAA duty layer catalog read failed");
            scope = (requested.Territory, requested.Content);
            catalog = null;
            observation = default;
            nextSample = 0;
            layoutAddress = 0;
            string? path = data.GetExcelSheet<TerritoryType>().TryGetRow(scope.Territory, out var row)
                ? row.Bg.ToString() : null;
            preparing = path is { Length: > 0 } && path.Contains("/level/", StringComparison.Ordinal)
                ? Task.Run(() => ReadCatalog($"bg/{path}.lvb", requested)) : null;
        }
        if (preparing is { IsCompleted: true } completed)
        {
            if (completed.IsCompletedSuccessfully) (resourceCrc, catalog) = completed.Result;
            else if (completed.Exception is { } error) log.Debug(error.GetBaseException(), "AAA duty layer catalog read failed");
            preparing = null;
        }
        if (catalog is not { HasVariants: true } stageCatalog) return default;
        if (LayoutWorld.Addresses.Instance.Value == 0) return new(true, null);
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        if (layout == null || layout == world->PrefetchLayout || layout->InitState != 7 ||
            layout->InsideFestivalTransitionLayerUpdate ||
            (layout->TerritoryTypeId != requested.Territory &&
                (layout->TerritoryTypeId != 0 || explicitLocalFilter is not > 0 || layout->LayerFilterKey != explicitLocalFilter)) ||
            (expectedAddress != 0 && (nint)layout != expectedAddress) ||
            (layout->CfcId != 0 && layout->CfcId != requested.Content)) return new(true, null);
        uint? crc = LoadedMapLayers.FindActiveKey(world, layout) is { } key ? (uint)(key >> 32) :
            layout->LvbResourceHandle != null ? LoadedMapLayers.PathCrc32(layout->LvbResourceHandle->FileName.AsSpan()) : null;
        if (crc != resourceCrc) return new(true, null);
        long now = Environment.TickCount64;
        if (layoutAddress != (nint)layout || now >= nextSample)
        {
            nextSample = now + 100;
            layoutAddress = (nint)layout;
            observation = Observe(layout, stageCatalog);
        }
        return observation;
    }

    private (uint, DutyLayerEvidence?) ReadCatalog(string path, MirrorDutyLayout requested)
    {
        byte[] Read(string file) => data.GetFile(file)?.Data ?? throw new FileNotFoundException(file);
        byte[] lvb = Read(path);
        var candidates = DutyLayerEvidence.Candidates(new SceneAsset(lvb).Filters(), requested.Territory, requested.Content);
        uint crc = LoadedMapLayers.PathCrc32(Encoding.UTF8.GetBytes(path));
        return (crc, candidates.Length > 1
            ? new(ColdStageLayoutProof.ReadCatalog(path, file => file == path ? lvb : Read(file)), candidates)
            : null);
    }

    internal void InvalidateObservation()
    {
        layoutAddress = 0;
        nextSample = 0;
        observation = default;
    }

    private static DutyLayerObservation Observe(LayoutManager* layout, DutyLayerEvidence stageCatalog)
    {
        var active = new HashSet<LayerKey>();
        long count = layout->Layers.LongCount;
        if (count is < 1 or > 4096 || layout->Layers.WithOps.Tree.Head == null) return new(true, null);
        int visited = 0;
        foreach (var row in layout->Layers)
        {
            var layer = row.Item2.Value;
            if (++visited > count || layer == null) return new(true, null);
            var key = new LayerKey(layer->LayerGroupId, row.Item1);
            if (layer->FestivalId != 0 || !stageCatalog.Differing.Contains(key)) continue;
            long remaining = layer->Instances.LongCount;
            if (remaining is < 1 or > 250_000 || layer->Instances.WithOps.Tree.Head == null) continue;
            foreach (var node in layer->Instances)
            {
                var instance = node.Item2.Value;
                if (--remaining < 0 || instance == null || instance->Layer != layer || instance->Layout != layout)
                    return new(true, null);
                if (instance->IsActive && (instance->Id.Type is InstanceType.BgPart or InstanceType.SharedGroup ||
                    ColdStageLayoutProof.StageRoot.IsStageContent((int)instance->Id.Type)))
                {
                    active.Add(key);
                    break;
                }
            }
        }
        return visited == count ? stageCatalog.Identify(active) : new(true, null);
    }
}
