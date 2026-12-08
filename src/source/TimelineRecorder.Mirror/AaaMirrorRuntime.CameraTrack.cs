#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    internal sealed record RoomCameraView(long Revision, bool CanPublish, bool CanImport, string? Status);
    private RoomCameraView roomCamera = new(0, false, false, null);
    private (long Revision, bool Publish)? roomCameraRequest;
    private Task<MirrorWriteResult>? roomCameraWrite;
    private string? roomCameraStatus;
    private long confirmedCameraRevision;

    internal RoomCameraView SharedCamera => Volatile.Read(ref roomCamera);

    internal void RequestRoomCamera(bool publish, long revision) => commands.Enqueue(() =>
    {
        if (room != null && roomCameraRequest == null && roomCameraWrite == null)
            roomCameraRequest = (revision, publish);
    });

    private void AdvanceRoomCamera(AaaMirrorRoomSession active, string? layout)
    {
        var view = active.Receiver.View;
        long revision = view.ProjectRevisions.GetValueOrDefault(CameraKeyframeDelta.Key);
        bool hasTrack = view.Project.TryGetValue(CameraKeyframeDelta.Key, out var payload);
        if (roomCameraWrite is { IsCompleted: true } write)
        {
            roomCameraWrite = null;
            if (write.IsCompletedSuccessfully && write.Result is { Accepted: true, ProjectRevision: { } committed })
            {
                confirmedCameraRevision = committed;
                roomCameraStatus = "房间相机轨已发布";
            }
            else
            {
                Observe(write);
                roomCameraStatus = "房间相机轨提交失败，请核对最新版本后重试";
            }
        }

        bool ready = layout != null && view.Revision.HasValue && editor.CanEditRoomCamera &&
            roomCameraWrite == null && revision >= confirmedCameraRevision;
        bool canPublish = ready && active.Host != null;
        bool canImport = ready && hasTrack;
        if (roomCameraRequest is { } request)
        {
            roomCameraRequest = null;
            if (request.Revision != revision)
                roomCameraStatus = "房间相机轨已更新，请确认后重试";
            else if (request.Publish ? !canPublish : !canImport)
                roomCameraStatus = "请等待地图加载并停止播放或录制";
            else
            {
                try
                {
                    var roles = active.ReadSharedSceneRoles();
                    if (request.Publish)
                    {
                        var track = editor.CaptureRoomCamera(layout!, roles);
                        roomCameraWrite = active.PublishTimelineTrackAsync(track, revision, payload, stop!.Token);
                        roomCameraStatus = "正在发布房间相机轨";
                    }
                    else
                    {
                        editor.ImportRoomCamera(AaaSharedTimeline.ReadRoomCamera(payload, layout!, roles));
                        roomCameraStatus = "已载入房间相机轨，可撤销";
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or NotSupportedException)
                {
                    log.Debug(error, "Room camera track could not be transferred.");
                    roomCameraStatus = "相机轨无法传输，请检查地图、轨道大小与跟随演员";
                }
            }
        }
        var current = new RoomCameraView(revision, canPublish && roomCameraWrite == null,
            canImport && roomCameraWrite == null, roomCameraStatus);
        if (current != roomCamera) Volatile.Write(ref roomCamera, current);
    }

    private void ClearRoomCamera()
    {
        if (roomCameraWrite != null) Observe(roomCameraWrite);
        roomCameraWrite = null;
        roomCameraRequest = null;
        roomCameraStatus = null;
        confirmedCameraRevision = 0;
        Volatile.Write(ref roomCamera, new(0, false, false, null));
    }
}
