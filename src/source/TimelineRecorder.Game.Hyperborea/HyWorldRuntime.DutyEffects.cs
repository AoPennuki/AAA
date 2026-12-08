#nullable enable
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    internal nint ReadRoomDutyVfxLayout(string? local, AaaHostDutyEffects? remote) =>
        local != null && remote is { } source &&
        (source.Effects.WorldVfx != null || source.Effects.SchedulerVfx != null) && MatchesRoomDutyLayout(local, source)
            ? (nint)ActiveLayout() : 0;

    internal nint ReadRoomDutySchedulerLayout(string? local, AaaHostDutyEffects? remote)
    {
        if (local == null || remote?.Effects.SchedulerVfx == null ||
            ReadDutyViewingLayout(new(local, MirrorLayoutReadiness.Ready)) is not { } scope ||
            scope.Content != remote.Effects.Content || !scope.MatchesResource(local, remote.Layout)) return 0;
        return (nint)ActiveLayout();
    }
}
