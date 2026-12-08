#nullable enable
using System;

namespace TimelineRecorder.Game;

internal readonly record struct RoomDutyFilterRequest(MirrorDutyLayout Scope, Guid Visit, uint Filter);

internal readonly record struct RoomDutyFilterTarget(uint Raw, uint Layer, bool Restoring)
{
    internal bool Matches(uint raw, uint? layer) => raw == Raw && layer == Layer;
}

internal sealed class RoomDutyFilterFollow
{
    private RoomDutyFilterRequest? source;
    private long readyAt;
    internal RoomDutyFilterRequest? Source => source;

    internal void Set(RoomDutyFilterRequest? value, long now)
    {
        if (value is { } next) value = next with { Scope = new(next.Scope.Territory, next.Scope.Content) };
        if (source == value) return;
        source = value;
        readyAt = now + 400;
    }

    internal RoomDutyFilterRequest? Ready(long now) =>
        now >= readyAt && source is { Filter: > 0 } valid ? valid : null;

    internal RoomDutyFilterTarget? Choose(MirrorDutyLayout currentScope, uint activeRaw, uint activeLayer,
        long now, (uint Raw, uint Layer)? baseline, Func<uint, uint, bool> compatible)
    {
        if (source == null)
        {
            if (baseline is not { } saved || saved.Raw == activeRaw && saved.Layer == activeLayer) return null;
            return saved.Layer == activeLayer || compatible(activeLayer, saved.Layer)
                ? new(saved.Raw, saved.Layer, Restoring: true) : null;
        }
        return Ready(now) is { } request && request.Scope.Territory == currentScope.Territory &&
            request.Scope.Content == currentScope.Content && activeLayer != request.Filter && compatible(activeLayer, request.Filter)
            ? new(request.Filter, request.Filter, Restoring: false) : null;
    }
}
