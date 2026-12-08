#nullable enable
using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    private sealed record FilterOrigin(MirrorDutyLayout Scope, uint Raw, uint Layer, byte Weather,
        float WeatherTransition, ushort? Bgm, GameMain.Festival[] Festivals);
    private sealed record FilterTravel(MirrorDutyLayout Scope, RoomDutyFilterTarget Target,
        Vector3 Position, float Yaw, long Deadline, bool Anchored = false);

    private readonly RoomDutyFilterFollow filterFollow = new();
    private FilterOrigin? filterOrigin;
    private FilterTravel? filterTravel;
    private uint? lastRequestedNativeFilter, previousNativeFilter;
    private uint manualPhaseFilter;

    internal NativeDutyLayerEvidence? DutyLayers { private get; set; }

    internal void RequestRoomDutyFilter(RoomDutyFilterRequest? request) =>
        filterFollow.Set(request, Environment.TickCount64);

    private bool OwnsLayoutTerritory(LayoutIdentity active, HyMap map) =>
        active.GameTerritory == map.Id && (active.LayoutTerritory == map.Id ||
            active.LayoutTerritory == 0 && active.GameFilter != 0 &&
            (active.GameFilter == lastRequestedNativeFilter || active.GameFilter == previousNativeFilter) &&
            active.Filter == active.GameFilter);

    private bool MatchesRoomDutyLayout(string local, AaaHostDutyEffects remote)
    {
        if (ReadDutyViewingLayout(new(local, MirrorLayoutReadiness.Ready)) is not { } scope ||
            scope.Content != remote.Effects.Content) return false;
        return remote.Effects.LayerSelection != null || scope.Layers.HasVariants
            ? scope.Layers.Selection is uint confirmed && remote.Effects.LayerSelection?.Key == confirmed &&
              scope.MatchesResource(local, remote.Layout)
            : scope.Matches(local, remote.Layout);
    }

    private void AdvanceDutyFilter(HyMap map, LayoutIdentity active, ICharacter player)
    {
        if (filterTravel is { } pending)
        {
            if (!OwnsLayoutTerritory(active, map) || !MatchesDutyContent(active, pending.Scope.Content) ||
                !pending.Target.Matches(active.GameFilter,
                    DutyLayers?.Read(pending.Scope, (nint)ActiveLayout(), lastRequestedNativeFilter).Selection) ||
                !RestoreInterruptedDraws(ActiveLayout())) return;

            if (!pending.Anchored)
            {
                var nativePlayer = (GameObject*)player.Address;
                if (!IsGrounded(player) || nativePlayer->DrawObject == null ||
                    nativePlayer->DrawObject->LoadState != 3) return;
                nativePlayer->SetPosition(pending.Position.X, pending.Position.Y, pending.Position.Z);
                nativePlayer->SetRotation(pending.Yaw);
                if (pending.Target.Restoring && filterOrigin is { } saved)
                {
                    var env = EnvManager.Instance();
                    env->ActiveWeather = saved.Weather;
                    env->TransitionTime = saved.WeatherTransition;
                    if (!FestivalsMatch(ActiveLayout(), saved.Festivals) &&
                        LayoutManager.MemberFunctionPointers.SetActiveFestivals != null)
                        ApplyFestivals(ActiveLayout(), saved.Festivals);
                    if (saved.Bgm != ReadMusic()) SetMusic(saved.Bgm);
                }
                filterTravel = pending with { Anchored = true };
                return;
            }

            if (Vector3.DistanceSquared(player.Position, pending.Position) > .25f ||
                MathF.Abs(MathF.IEEERemainder(player.Rotation - pending.Yaw, MathF.Tau)) > .1f)
                return;
            if (pending.Target.Restoring && filterOrigin is { } original &&
                (EnvManager.Instance()->ActiveWeather != original.Weather ||
                    !FestivalsMatch(ActiveLayout(), original.Festivals) ||
                    original.Bgm is ushort music && ReadMusic() != music)) return;
            previousNativeFilter = null;
            filterTravel = null;
            if (pending.Target.Restoring) filterOrigin = null;
            Status = pending.Target.Restoring ? "已恢复观看前布景。" : "已读回房主布景与本地位置。";
            LogDutyFilter(pending.Target.Raw, pending.Target.Layer, pending.Target.Restoring);
            return;
        }

        if (DutyLayers is not { } layers || !OwnsLayoutTerritory(active, map) || !IsGrounded(player) ||
            !ValidPosition(player.Position) || !float.IsFinite(player.Rotation)) return;
        bool restoring = filterFollow.Source == null;
        var request = filterFollow.Ready(Environment.TickCount64);
        var scope = restoring ? filterOrigin?.Scope : request?.Scope;
        if (scope is not { } known || known.Territory != map.Id || known.Content != ReadDutyContentId(map.Id) ||
            layers.Read(known, (nint)ActiveLayout(), lastRequestedNativeFilter).Selection is not uint current ||
            !MatchesDutyContent(active, known.Content)) return;

        var savedLayer = filterOrigin is { } baselineLayer ? (baselineLayer.Raw, baselineLayer.Layer) : ((uint, uint)?)null;
        if (restoring && savedLayer == (active.GameFilter, current))
        {
            filterOrigin = null;
            return;
        }
        if (filterFollow.Choose(known, active.GameFilter, current, Environment.TickCount64, savedLayer,
                (from, to) => layers.SupportsTransition(known, from, to)) is not { } target ||
            HasFilterPrefetchConflict(active, target.Raw)) return;

        // Release native overlays and temporary carriers in the old scene before dispatch.
        RestoreRoomDutyPhase();
        var baseline = filterOrigin;
        if (!restoring && baseline == null)
        {
            var env = EnvManager.Instance();
            baseline = new(known, active.GameFilter, current, env->ActiveWeather, env->TransitionTime,
                ReadMusic(), ReadFestivals(ActiveLayout()));
        }
        var source = filterFollow.Source;
        if (!PrepareDutyFilterTravel(active, target.Raw, player) || filterFollow.Source != source) return;
        filterOrigin = baseline;
        var readback = new FilterTravel(known, target, player.Position, player.Rotation,
            Environment.TickCount64 + 18_000);
        filterTravel = readback;
        previousNativeFilter = lastRequestedNativeFilter;
        lastRequestedNativeFilter = target.Raw;
        layers.InvalidateObservation();
        Status = restoring ? "正在恢复观看前布景。" : "等待原生副本布景读回。";
        Dispatch(map.Id, target.Raw);
    }

    private static bool MatchesDutyContent(LayoutIdentity active, ushort content)
    {
        uint gameContent = GameMain.Instance()->CurrentContentFinderConditionId;
        return (active.ContentCondition == 0 || active.ContentCondition == content) &&
            (gameContent == 0 || gameContent == content);
    }

    private static bool HasFilterPrefetchConflict(LayoutIdentity active, uint target)
    {
        var world = LayoutWorld.Instance();
        var pending = world == null ? null : world->PrefetchLayout;
        return pending != null && (pending->Id == active.LayoutId ||
            pending->TerritoryTypeId == active.GameTerritory || target != 0 && pending->LayerFilterKey == target);
    }

    private static bool IsGrounded(ICharacter actor)
    {
        var player = (Character*)actor.Address;
        return player->Mount.MountId == 0 && player->MoveController.MovementState == MovementStateOptions.Normal;
    }

    private void ClearDutyFilterVisit()
    {
        filterFollow.Set(null, Environment.TickCount64);
        filterOrigin = null;
        filterTravel = null;
        lastRequestedNativeFilter = previousNativeFilter = null;
        manualPhaseFilter = 0;
    }
}
