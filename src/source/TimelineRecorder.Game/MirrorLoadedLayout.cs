#nullable enable
using System;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;

namespace TimelineRecorder.Game;

internal enum MirrorLayoutReadiness
{
    NotRead, Loading, NativeAddressUnavailable, NoActiveLayout, Prefetch, Initializing, FestivalTransition,
    MissingResource, InvalidResourceName, Ready, ReadyFromLayoutTable
}

internal readonly record struct MirrorLayoutSample(string? Identity, MirrorLayoutReadiness Readiness, int? InitState = null);

internal sealed class MirrorLoadedLayout
{
    private byte[] resourceName = [];
    private (uint Territory, int Type, uint Filter, uint Content) layers;
    private string? resourceIdentity;
    private (ulong Key, int Type, uint Filter, uint Content) indexedLayout;
    private string? indexedIdentity;

    internal unsafe MirrorLayoutSample Read(bool loading)
    {
        if (loading) return new(null, MirrorLayoutReadiness.Loading);
        if (LayoutWorld.Addresses.Instance.Value == 0) return new(null, MirrorLayoutReadiness.NativeAddressUnavailable);
        return ReadActive(LayoutWorld.Instance());
    }

    internal unsafe MirrorLayoutSample ReadActive(LayoutWorld* world)
    {
        var layout = world != null ? world->ActiveLayout : null;
        if (layout == null) return new(null, MirrorLayoutReadiness.NoActiveLayout);
        if (layout == world->PrefetchLayout) return new(null, MirrorLayoutReadiness.Prefetch);
        if (layout->InitState != 7) return new(null, MirrorLayoutReadiness.Initializing, layout->InitState);
        if (layout->InsideFestivalTransitionLayerUpdate) return new(null, MirrorLayoutReadiness.FestivalTransition);
        // A fully initialized layout can release its LVB handle. The native table still identifies
        // the actual active layout by (LVB CRC, territory row), alongside its active filter and content.
        var currentLayers = (Territory: layout->TerritoryTypeId, Type: layout->Type, Filter: layout->LayerFilterKey, Content: layout->CfcId);
        if (LoadedMapLayers.FindActiveKey(world, layout) is { } key)
        {
            var current = (key, currentLayers.Type, currentLayers.Filter, currentLayers.Content);
            if (indexedIdentity == null || indexedLayout != current)
            {
                indexedLayout = current;
                indexedIdentity = FormatIdentity(key, current.Type, current.Filter, current.Content);
            }
            return new(indexedIdentity, MirrorLayoutReadiness.ReadyFromLayoutTable);
        }
        if (layout->LvbResourceHandle == null) return new(null, MirrorLayoutReadiness.MissingResource);

        var name = layout->LvbResourceHandle->FileName.AsSpan();
        if (name.Length is < 7 or > 2048) return new(null, MirrorLayoutReadiness.InvalidResourceName);
        if (layers == currentLayers && name.SequenceEqual(resourceName))
            return new(resourceIdentity, resourceIdentity == null ? MirrorLayoutReadiness.InvalidResourceName : MirrorLayoutReadiness.Ready);
        resourceName = name.ToArray();
        layers = currentLayers;
        string path = Encoding.UTF8.GetString(name).Replace('\\', '/').ToLowerInvariant();
        if (!path.EndsWith(".lvb", StringComparison.Ordinal) || path.AsSpan().Contains('\0'))
        {
            resourceIdentity = null;
            return new(null, MirrorLayoutReadiness.InvalidResourceName);
        }
        // The upper half is the native LVB path CRC and the lower half is the
        // active layout's territory. Keep the same identity when only the handle is readable.
        ulong resourceKey = ((ulong)LoadedMapLayers.PathCrc32(name) << 32) | layers.Territory;
        resourceIdentity = FormatIdentity(resourceKey, layers.Type, layers.Filter, layers.Content);
        return new(resourceIdentity, MirrorLayoutReadiness.Ready);
    }

    private static string FormatIdentity(ulong key, int type, uint filter, uint content) =>
        FormattableString.Invariant($"layout-v2:{key:X16}:{type}:{filter}:{content}");
}
