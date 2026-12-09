#nullable enable
using System;
using System.Numerics;
using System.Text;
using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TimelineRecorder.Game;

internal enum MirrorLayoutReadiness
{
    NotRead, Loading, NativeAddressUnavailable, NoActiveLayout, Prefetch, Initializing, FestivalTransition,
    MissingResource, InvalidResourceName, Ready, ReadyFromLayoutTable
}

internal readonly record struct MirrorLayoutSample(string? Identity, MirrorLayoutReadiness Readiness, int? InitState = null);

internal readonly record struct MirrorDutyLayout(uint Territory, ushort Content)
{
    internal DutyLayerObservation Layers { get; init; }
    internal bool ExplicitLocalFilter { get; init; }

    // Resource compatibility is weaker than scenography compatibility. It is used only
    // to admit a scoped request or when both native layouts prove the same structural layer.
    internal bool MatchesResource(string local, string remote)
    {
        if (!ReadFields(local, out var left, out int localType, out _, out uint localContent) ||
            !ReadFields(remote, out var right, out int remoteType, out _, out uint remoteContent) ||
            Content == 0 || (uint)right != Territory || localType != remoteType ||
            left >> 32 != right >> 32) return false;
        return ((uint)left == Territory || ExplicitLocalFilter && (uint)left == 0) &&
            HasValidContent(localContent) && HasValidContent(remoteContent);
    }

    internal bool Matches(string local, string remote) =>
        MatchesResource(local, remote) &&
        ReadFields(local, out _, out _, out uint filter, out _) &&
        ReadFields(remote, out _, out _, out uint remoteFilter, out _) && filter == remoteFilter;

    internal static bool ReadFields(string identity, out ulong key, out int type, out uint filter, out uint cfc)
    {
        key = 0;
        type = 0;
        filter = cfc = 0;
        if (identity.Length < 32 || !identity.StartsWith("layout-v2:", StringComparison.Ordinal) ||
            identity[26] != ':' || !ulong.TryParse(identity.AsSpan(10, 16), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out key) || key >> 32 == 0) return false;
        var tail = identity.AsSpan(27);
        int first = tail.IndexOf(':'), last = tail.LastIndexOf(':');
        return first > 0 && last > first && int.TryParse(tail[..first], NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out type) && uint.TryParse(tail[(first + 1)..last], NumberStyles.None,
            CultureInfo.InvariantCulture, out filter) && uint.TryParse(tail[(last + 1)..], NumberStyles.None,
            CultureInfo.InvariantCulture, out cfc);
    }

    private bool HasValidContent(uint content) => content == 0 || content == Content;
}

internal readonly record struct RoomAreaOffer(Guid Room, Guid HostRole, uint Territory, uint ResourceCrc, Vector3? Position)
{
    internal string? Layout { get; init; }
    internal bool SameArea(RoomAreaOffer other) => Room == other.Room && HostRole == other.HostRole &&
        Territory == other.Territory && ResourceCrc == other.ResourceCrc;
    internal string? MatchLoadedLayout(string? loadedLayout)
    {
        if (loadedLayout == null || Layout == null ||
            !MirrorDutyLayout.ReadFields(loadedLayout, out ulong local, out int localType, out uint localFilter, out uint localContent) ||
            !MirrorDutyLayout.ReadFields(Layout, out ulong host, out int hostType, out uint hostFilter, out uint hostContent) ||
            host != ((ulong)ResourceCrc << 32 | Territory) || local != host ||
            localType != hostType || localFilter != hostFilter ||
            localContent != hostContent && localContent != 0 && hostContent != 0) return null;
        return Layout;
    }

    internal bool MatchesDuty(RoomDutyOffer duty) =>
        Room == duty.Room && HostRole == duty.HostRole && Territory == duty.Territory &&
        duty.MatchesResource(ResourceCrc, duty.Content);
}

// The viewer resolves the actual resource from its local game data.
internal readonly record struct RoomDutyOffer(Guid Room, Guid HostRole, string Layout, uint Territory, ushort Content)
{
    internal static RoomDutyOffer? Read(Guid room, Guid hostRole, string layout, ushort content)
    {
        if (room == Guid.Empty || hostRole == Guid.Empty || content == 0 ||
            !MirrorDutyLayout.ReadFields(layout, out ulong resource, out _, out _, out uint layoutContent) ||
            (uint)resource is 0 or > ushort.MaxValue || layoutContent != 0 && layoutContent != content) return null;
        return new(room, hostRole, layout, (uint)resource, content);
    }

    internal bool MatchesResource(uint localPathCrc, uint localContent) =>
        localContent == Content && MirrorDutyLayout.ReadFields(Layout, out ulong resource, out _, out _, out _) &&
        resource >> 32 == localPathCrc;

    internal bool SameDuty(RoomDutyOffer next) =>
        Room == next.Room && HostRole == next.HostRole && Territory == next.Territory &&
        Content == next.Content &&
        new MirrorDutyLayout(Territory, Content).MatchesResource(Layout, next.Layout);
}

internal static class DutyProjectionLayout
{
    // An ordinary client sees a distinct layout and cannot instantiate the projection as a native room actor.
    private const string Prefix = "aaa-duty-view:";

    internal static bool IsProjection(string? layout) => layout?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static string? Create(Guid hostRole, string? layout, Guid visit, uint layer) =>
        hostRole != Guid.Empty && visit != Guid.Empty && layout is not null &&
        MirrorDutyLayout.ReadFields(layout, out _, out _, out _, out _)
            ? FormattableString.Invariant($"{Prefix}{hostRole:N}:{visit:N}:{layer}:{layout}") : null;
}

internal readonly record struct MirrorDutyScene(uint Territory, ushort Content, nint LayoutAddress)
{
    internal static unsafe MirrorDutyScene? Read(MirrorLayoutSample sample, bool boundByDuty, uint territory)
    {
        if (!boundByDuty || sample.Identity == null || GameMain.Addresses.Instance.Value == 0 ||
            LayoutWorld.Addresses.Instance.Value == 0) return null;
        var game = GameMain.Instance();
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        if (game == null || layout == null || game->CurrentTerritoryTypeId != territory ||
            layout->TerritoryTypeId != territory || game->CurrentContentFinderConditionId == 0 ||
            layout->CfcId != 0 && layout->CfcId != game->CurrentContentFinderConditionId) return null;
        return new(territory, game->CurrentContentFinderConditionId, (nint)layout);
    }
}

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
