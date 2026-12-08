#nullable enable
using System;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe partial class HyWorldRuntime
{
    internal RoomDutyOffer? RoomDutySource { get; private set; }
    internal RoomAreaOffer? RoomAreaView { get; private set; }
    internal string? RoomAreaEntryError { get; private set; }
    private long? roomDutySourceMissingSince;

    internal void QueueRoomArea(RoomAreaOffer clicked, Func<RoomAreaOffer?> readArea) =>
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (Busy) return;
            RoomAreaEntryError = null;
            if (readArea() is not { } area || !clicked.SameArea(area) || Catalog.Find(area.Territory) is not { } map)
            {
                RoomAreaEntryError = "房主已更换区域，请重新选择。";
                return;
            }
            if (GameMain.Addresses.Instance.Value != 0 && GameMain.Instance() is var game && game != null &&
                game->CurrentTerritoryTypeId == map.Id)
            {
                if (CanControlActor) RoomAreaView = area;
                else RoomAreaEntryError = "已在该区域。AAA 会接收当前布局允许播放的共享内容。";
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

    internal string? RoomDutyResourceNotice(RoomDutyOffer offer, HyMap map)
    {
        uint crc = LoadedMapLayers.PathCrc32(Encoding.UTF8.GetBytes(map.LayoutPath));
        return offer.MatchesResource(crc, ReadDutyContentId(map.Id)) ? null :
            "演员和放置在地图上的特效会等待本地布局匹配。";
    }

    internal void TrackRoomSource(Guid? room, RoomDutyOffer? incoming)
    {
        if (RoomAreaView is not { } area) return;
        if (area.Room != room)
        {
            ClearRoomArea();
            RequestRoomDutyFilter(null);
            return;
        }
        if (incoming is not { } duty)
        {
            if (!RoomDutySource.HasValue) return;
            long now = Environment.TickCount64;
            roomDutySourceMissingSince ??= now;
            if (now - roomDutySourceMissingSince.Value < 8000) return;
            RequestRoomDutyFilter(null);
            RoomDutySource = null;
            roomDutySourceMissingSince = null;
            return;
        }
        roomDutySourceMissingSince = null;
        if (!area.MatchesDuty(duty))
        {
            RequestRoomDutyFilter(null);
            RoomDutySource = null;
            return;
        }
        RoomDutySource = duty;
    }

    private void ClearRoomArea()
    {
        RoomAreaView = null;
        RoomDutySource = null;
        roomDutySourceMissingSince = null;
        RoomAreaEntryError = null;
    }
}
