#nullable enable
using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    internal RoomDutyOffer? RoomDutySource { get; private set; }
    internal RoomAreaOffer? RoomAreaView { get; private set; }
    internal string? RoomAreaEntryError { get; private set; }

    internal void QueueRoomArea(RoomAreaOffer clicked, Func<RoomAreaOffer?> readArea) =>
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (Busy) return;
            RoomAreaEntryError = null;
            if (readArea() is not { } area || !clicked.SameArea(area) || Catalog.Find(area.Territory) is not { } map)
            {
                RoomAreaEntryError = UiText.T("房主已更换区域，请重新选择。",
                    "The host changed areas. Select the area again.", "ホストがエリアを移動しました。選び直してください。");
                return;
            }
            if (GameMain.Addresses.Instance.Value != 0 && GameMain.Instance() is var game && game != null &&
                game->CurrentTerritoryTypeId == map.Id)
            {
                if (CanControlActor) RoomAreaView = area;
                else RoomAreaEntryError = UiText.T("已在该区域。AAA 会接收当前布局允许播放的共享内容。",
                    "You are already in this area. AAA will play shared content that matches the current layout.",
                    "すでに同じエリアにいます。現在のレイアウトと一致する共有コンテンツを再生します。");
                return;
            }
            Enter(map, -1, map.ExplorationSpawn);
            if (Busy)
            {
                RoomAreaView = area;
                RoomDutySource = null;
                RequestRoomDutyFilter(null);
            }
            else RoomAreaEntryError = Status;
        });

    internal void TrackRoomArea(Guid? room)
    {
        if (RoomAreaView is not { } area || area.Room == room) return;
        ClearRoomArea();
        RequestRoomDutyFilter(null);
    }

    private void ClearRoomArea()
    {
        RoomAreaView = null;
        RoomDutySource = null;
        RoomAreaEntryError = null;
    }
}
