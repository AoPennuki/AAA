#nullable enable
using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    internal RoomDutyOffer? RoomDutySource { get; private set; }
    internal RoomAreaOffer? RoomAreaView { get; private set; }
    internal string? RoomAreaEntryError { get; private set; }

    private readonly MirrorLoadedLayout roomTravelLayout = new();
    private (RoomAreaOffer Area, Func<RoomAreaOffer?> Read)? pendingRoomArrival;

    internal void QueueRoomArea(RoomAreaOffer clicked, Func<RoomAreaOffer?> readArea, bool goToActor = false) =>
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (Busy) return;
            RoomAreaEntryError = null;
            pendingRoomArrival = null;
            if (readArea() is not { } area || !clicked.SameArea(area) ||
                Catalog.Find(area.Territory) is not { IsHousing: false } map ||
                goToActor && (area.Position is not { } point || !ValidPosition(point)))
            {
                RoomAreaEntryError = UiText.T("该角色的位置或区域已变化，请重新选择。",
                    "The actor's position or area changed. Select it again.", "キャラクターの位置またはエリアが変わりました。選び直してください。");
                return;
            }

            bool sameArea = GameMain.Addresses.Instance.Value != 0 && GameMain.Instance() is var game &&
                game != null && game->CurrentTerritoryTypeId == map.Id;
            if (sameArea && area.MatchLoadedLayout(roomTravelLayout.Read(false).Identity) == null)
            {
                RoomAreaEntryError = UiText.T("当前地图布局或阶段与目标不一致。",
                    "The target is in a different active layout or phase.", "対象のレイアウトまたはフェーズが異なります。");
                return;
            }
            if (!sameArea || goToActor && !CanControlActor)
                Enter(map, -1, map.ExplorationSpawn, stayInArea: sameArea);
            if (!Busy && (!sameArea || goToActor && !CanControlActor))
            {
                RoomAreaEntryError = Status;
                return;
            }

            RoomAreaView = area;
            RoomDutySource = null;
            RequestRoomDutyFilter(null);
            if (goToActor)
            {
                pendingRoomArrival = (area, readArea);
                if (!Busy) AdvanceRoomArrival();
            }
        });

    private void AdvanceRoomArrival()
    {
        if (pendingRoomArrival is not { } pending || !CanControlActor) return;
        pendingRoomArrival = null;
        if (pending.Read() is not { } live || !pending.Area.SameArea(live) ||
            live.Position is not { } point || !ValidPosition(point) ||
            live.MatchLoadedLayout(roomTravelLayout.Read(false).Identity) == null ||
            origin is not { } saved || !IsOriginalPlayer(saved) || BlockReason(entering: false) != null ||
            conditions[ConditionFlag.InCombat] || conditions[ConditionFlag.OccupiedInEvent] ||
            conditions[ConditionFlag.Unconscious])
        {
            RoomAreaEntryError = UiText.T("未前往角色位置，目标已离开或当前位置无法确认。",
                "Could not visit the actor's position. The target left or the position could not be verified.",
                "対象が離れたか位置を確認できませんでした。");
            return;
        }

        ((GameObject*)saved.Player)->SetPosition(point.X, point.Y, point.Z);
    }

    internal void TrackRoomArea(Guid? room)
    {
        if (RoomAreaView is not { } area || area.Room == room) return;
        ClearRoomArea();
        RequestRoomDutyFilter(null);
    }

    private void ClearRoomArea()
    {
        RoomAreaView = null;
        pendingRoomArrival = null;
        RoomDutySource = null;
        RoomAreaEntryError = null;
    }
}
