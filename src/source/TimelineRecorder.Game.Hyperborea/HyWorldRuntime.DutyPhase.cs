#nullable enable
using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    private readonly record struct DutyPhaseOwner(nint Layout, nint Environment, LayoutIdentity Identity);
    private sealed record DutyPhaseLease(DutyPhaseOwner Owner, string LayoutKey, Guid Visit,
        HyDutyAtmosphere Projection);
    private DutyPhaseLease? roomPhase;
    private (AaaDutyPhase Phase, bool AllowWeather)? lastAppliedRoomPhase;
    private bool restoreRoomPhase;
    private bool allowRoomPhaseWeather = true;

    internal void ApplyRoomDutyPhase(string? loadedLayout, AaaHostDutyEffects? incoming, bool allowWeather)
    {
        allowRoomPhaseWeather = allowWeather;
        if (loadedLayout == null || incoming?.Effects.Phase is not { } observed ||
            !MatchesRoomDutyLayout(loadedLayout, incoming))
        {
            RestoreRoomDutyPhase();
            return;
        }
        if (roomPhase is { } lease && lease.Visit == incoming.Effects.Visit && lease.LayoutKey == loadedLayout &&
            lastAppliedRoomPhase is { } last && last.AllowWeather == allowWeather && AaaDutyPhase.Same(last.Phase, observed))
            return;
        if (!TryReadRoomDutyPhase(loadedLayout, incoming.Effects.Content, out var owner, out var current, out var weather))
            return;
        if (roomPhase is { } prior && prior.Owner != owner) ForgetRoomDutyPhase();
        if (roomPhase is { } old && old.Visit != incoming.Effects.Visit)
        {
            RestoreRoomDutyPhase();
            if (roomPhase != null ||
                !TryReadRoomDutyPhase(loadedLayout, incoming.Effects.Content, out owner, out current, out weather)) return;
        }

        roomPhase ??= new(owner, loadedLayout, incoming.Effects.Visit, new());
        var desired = observed with
        {
            TerritoryBgm = observed.TerritoryBgm is ushort music &&
                data.GetExcelSheet<Lumina.Excel.Sheets.BGM>().HasRow(music) ? music : null
        };
        roomPhase.Projection.Update(desired, weather, current!.TerritoryBgm, allowWeather,
            value => WritePhaseWeather(owner, value), music => WritePhaseMusic(owner, music));
        restoreRoomPhase = false;
        lastAppliedRoomPhase = (observed, allowWeather);
    }

    private bool TryReadRoomDutyPhase(string layoutKey, ushort? content, out DutyPhaseOwner owner,
        out AaaDutyPhase? current, out HyDutyAtmosphere.Weather weather)
    {
        owner = default;
        current = null;
        weather = default;
        if (ReadDutyViewingLayout(new(layoutKey, MirrorLayoutReadiness.Ready)) is not { } scope ||
            content.HasValue && content.Value != scope.Content) return false;
        var layout = ActiveLayout();
        var environment = EnvManager.Instance();
        // The game uses 0 in a music scene to represent its baseline silence.
        ushort? music = BGMSystem.MemberFunctionPointers.SetBGM == null ? null : NativeDutyEffects.ReadTerritoryMusic();
        current = NativeDutyEffects.ReadPhase(layout, environment, music);
        if (current == null) return false;
        current = current with { TerritoryBgm = music };
        owner = new((nint)layout, (nint)environment, ReadLayout());
        weather = new(current.Weather, environment->TransitionTime);
        return true;
    }

    private bool StillOwnsDutyPhase(DutyPhaseOwner owner)
    {
        if (!HasSceneIsolation) return false;
        var layout = ActiveLayout();
        return layout != null && (nint)layout == owner.Layout && layout->InitState == 7 && FestivalIdle(layout) &&
            (nint)EnvManager.Instance() == owner.Environment && ReadLayout() == owner.Identity;
    }

    private void WritePhaseWeather(DutyPhaseOwner owner, HyDutyAtmosphere.Weather weather)
    {
        if (!StillOwnsDutyPhase(owner)) return;
        var environment = (EnvManager*)owner.Environment;
        environment->ActiveWeather = weather.Id;
        environment->TransitionTime = weather.Transition;
    }

    private void WritePhaseMusic(DutyPhaseOwner owner, ushort music)
    {
        if (StillOwnsDutyPhase(owner)) SetMusic(music);
    }

    private void RestoreRoomDutyPhase()
    {
        lastAppliedRoomPhase = null;
        restoreRoomPhase = roomPhase != null;
        if (roomPhase is not { } lease ||
            !TryReadRoomDutyPhase(lease.LayoutKey, null, out var owner, out var current, out var weather)) return;
        if (lease.Owner == owner)
            lease.Projection.Update(null, weather, current!.TerritoryBgm, allowRoomPhaseWeather,
                value => WritePhaseWeather(owner, value), music => WritePhaseMusic(owner, music));
        ForgetRoomDutyPhase();
    }

    private void ForgetRoomDutyPhase()
    {
        roomPhase = null;
        lastAppliedRoomPhase = null;
        restoreRoomPhase = false;
    }
}
