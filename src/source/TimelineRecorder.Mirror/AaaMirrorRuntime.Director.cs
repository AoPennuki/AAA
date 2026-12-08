#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using RoomDirectorAudio = TimelineRecorder.Recording.TimelineController.RoomDirectorAudio;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    internal sealed record RoomDirectorView(bool Enabled, bool CanSend, float Duration, float Position, string? Status);
    private RoomDirectorView roomDirectorView = new(false, false, 0, 0, null);
    private bool followsRoomDirector;
    private string? roomDirectorFingerprint, roomDirectorStatus, directorLayout;
    private long nextDirectorVerification, confirmedDirectorRevision;
    private RoomDirectorAudio? directorAudio;
    private IReadOnlyDictionary<int, TimelineActorEntity>? directorActorSlots;
    private readonly Dictionary<TimelineActorEntity, AaaDirectorActor> directorClaims = [];
    private readonly Dictionary<Guid, TimelineActorEntity> directorAliases = [];
    private (RoomDirectorAudio Audio, TimelineController.RoomDirectorProject Project, Task<string?> Task)? directorVerification;
    private Task<MirrorWriteResult>? directorCommandWrite;
    private (RoomDirectorOperation Operation, float Position)? directorCommand;

    internal RoomDirectorView DirectorSync => Volatile.Read(ref roomDirectorView);

    internal void FollowRoomDirector(bool enabled) => commands.Enqueue(() =>
    {
        if (!enabled || room == null)
        {
            ReleaseDirectorSync(null);
            return;
        }
        followsRoomDirector = true;
        roomDirectorStatus = "正在校验本机工程";
        nextDirectorVerification = 0;
    });

    internal void SendRoomDirector(RoomDirectorOperation operation, float position = 0) => commands.Enqueue(() =>
    {
        if (!DirectorSync.CanSend || directorCommand.HasValue) return;
        if (operation == RoomDirectorOperation.Seek && !float.IsFinite(position)) return;
        directorCommand = (operation, position);
        if (directorVerification is { } previous) Observe(previous.Task);
        directorVerification = null;
        nextDirectorVerification = 0;
    });

    private void AdvanceDirectorSync(AaaMirrorRoomSession active, string? layout, long now)
    {
        if (!followsRoomDirector) return;
        if (!editor.CanFollowRoomDirector || layout == null)
        {
            editor.ReleaseRoomDirector();
            PublishDirectorView(false, "等待场景加载或停止录制");
            return;
        }

        directorLayout ??= layout;
        if (directorLayout != layout)
        {
            ReleaseDirectorSync("地图布局已变更，请重新启用同步");
            return;
        }
        if (editor.ReferenceAudioLoading)
        {
            editor.ReleaseRoomDirector();
            PublishDirectorView(false, "正在载入本机参考音频");
            return;
        }
        var audio = editor.CurrentRoomDirectorAudio;
        if (directorAudio is { } previousAudio && audio != previousAudio)
        {
            ReleaseDirectorSync("本机参考音频已变更，请重新启用同步");
            return;
        }

        if (directorCommandWrite is { IsCompleted: true } written)
        {
            if (written.IsCompletedSuccessfully && written.Result.Accepted)
                confirmedDirectorRevision = written.Result.ProjectRevision ?? confirmedDirectorRevision;
            else
            {
                if (written.Exception is { } error) log.Debug(error, "Room director write failed.");
                roomDirectorStatus = "中继未接受导演指令";
            }
            directorCommandWrite = null;
        }
        if (directorVerification is { } stale && stale.Audio != audio)
        {
            Observe(stale.Task);
            directorVerification = null;
            nextDirectorVerification = 0;
        }
        if (directorVerification is { Task.IsCompleted: true } verification)
        {
            directorVerification = null;
            var verified = verification.Task;
            if (!verified.IsCompletedSuccessfully)
            {
                if (verified.Exception is { } error) log.Debug(error, "Room director fingerprint failed.");
                ReleaseDirectorSync("本机工程校验失败");
                return;
            }
            if (verified.Result is not { } fingerprint)
            {
                ReleaseDirectorSync(TimelineController.RoomDirectorAudioUnavailable);
                return;
            }
            if (roomDirectorFingerprint != null && roomDirectorFingerprint != fingerprint)
            {
                ReleaseDirectorSync("本机工程已变更，请重新启用同步");
                return;
            }
            directorAudio = audio;
            roomDirectorFingerprint = fingerprint;
            directorActorSlots = verification.Project.ActorSlots;
            nextDirectorVerification = now + 2000;
            if (directorCommand is { } pending && active.Host != null &&
                active.Member.TryReadRelayTime(out _) && directorCommandWrite == null)
            {
                var latest = active.ReadDirectorTransport(roomDirectorFingerprint, layout);
                SendDirectorCommand(active, layout, latest.Revision, pending.Operation, pending.Position);
                directorCommand = null;
            }
        }
        if (directorVerification == null && now >= nextDirectorVerification)
        {
            if (editor.CaptureRoomDirectorProject(out var issue) is not { } snapshot)
            {
                ReleaseDirectorSync(issue);
                return;
            }
            directorVerification = (audio, snapshot, Task.Run(() => TimelineController.FingerprintRoomDirectorProject(snapshot)));
        }
        if (roomDirectorFingerprint == null)
        {
            PublishDirectorView(false, roomDirectorStatus);
            return;
        }

        var sample = active.ReadDirectorTransport(roomDirectorFingerprint, layout);
        editor.ApplyRoomDirectorSample(sample, audio);
        string message = roomDirectorStatus ?? "";
        if (sample.Status != AaaDirectorTransportStatus.Absent)
        {
            message = sample.Status switch
            {
                AaaDirectorTransportStatus.Current => sample.Playing ? "房间时间轴播放中" : "房间时间轴已定位",
                AaaDirectorTransportStatus.Scheduled => "已安排房间指令",
                AaaDirectorTransportStatus.ProjectMismatch => "本机工程与房主不一致",
                AaaDirectorTransportStatus.LayoutMismatch => "当前地图布局与房主不一致",
                _ => "等待中继时钟"
            };
        }
        bool clockReady = active.Member.TryReadRelayTime(out _);
        if (sample.Status == AaaDirectorTransportStatus.Absent && !clockReady) message = "等待支持房间时间轴的中继";
        bool canSend = active.Host != null && clockReady && directorCommand == null &&
            directorCommandWrite == null && sample.Revision >= confirmedDirectorRevision;
        PublishDirectorView(canSend, message);
    }

    private void SendDirectorCommand(AaaMirrorRoomSession active, string layout, long revision,
        RoomDirectorOperation operation, float position)
    {
        float duration = Math.Min(editor.DirectorDuration, 86400);
        float cursor = Math.Clamp(editor.DirectorCurrentTime, 0, duration);
        position = operation switch
        {
            RoomDirectorOperation.Stop => 0,
            RoomDirectorOperation.Seek => Math.Clamp(position, 0, duration),
            RoomDirectorOperation.Play => cursor >= duration ? 0 : cursor,
            _ => editor.IsDirectorPlaying ? Math.Min(cursor + RoomDirectorSchedule.LeadMilliseconds / 1000f, duration) : cursor
        };
        bool playing = operation == RoomDirectorOperation.Play ||
            operation == RoomDirectorOperation.Seek && editor.IsDirectorPlaying;
        roomDirectorStatus = "正在提交指令";
        directorCommandWrite = active.PublishDirectorTransportAsync(new(operation, roomDirectorFingerprint!, layout, position, playing),
            revision, stop!.Token);
    }

    private void AdvanceDirectorActors(AaaMirrorRoomSession active, string? layout)
    {
        directorClaims.Clear();
        directorAliases.Clear();
        active.DirectorActors = directorClaims;
        active.Receiver.DirectorAliases = directorAliases;
        if (layout == null || editor.RoomDirectorActorWindow is not { } window ||
            roomDirectorFingerprint is not { } fingerprint || directorActorSlots is not { Count: > 0 } slots)
            return;

        foreach (var (slot, actor) in slots)
            if (editor.CanRepresentRoomDirectorActor(actor))
                directorClaims.Add(actor, new(fingerprint, window.Current, slot));

        if (!showOthers || directorClaims.Count == 0) return;
        var streams = active.Receiver.View.Actors;
        foreach (var role in roster.Roles)
        {
            if (localRoleIds.Contains(role.Id) || role.Controller != role.Owner ||
                actors.TryGetValue(role.Id, out var existing) && !editor.IsTransientRoomActor(existing) ||
                !streams.TryGetValue(role.Id, out var stream) || stream.Profile.OwnerId != role.Owner ||
                active.Receiver.RequiresNativeCarrier(stream.Profile) ||
                stream.Profile.Data.GetProperty("layoutId").GetString() != layout || stream.State is not { } state ||
                state.ProfileRevision != stream.Profile.Revision ||
                !RoomDirectorActorClaim.Matches(state.Data, fingerprint, window, out int slot) ||
                !slots.TryGetValue(slot, out var actor) || !directorClaims.ContainsKey(actor))
                continue;
            directorAliases.Add(role.Id, actor);
        }
    }

    private void PublishDirectorView(bool canSend, string? message) =>
        Volatile.Write(ref roomDirectorView,
            new(followsRoomDirector, canSend, editor.DirectorDuration, editor.DirectorCurrentTime, message));

    private void ReleaseDirectorSync(string? message)
    {
        editor.ReleaseRoomDirector();
        if (directorVerification is { } verification) Observe(verification.Task);
        if (directorCommandWrite != null) Observe(directorCommandWrite);
        directorVerification = null;
        directorCommandWrite = null;
        directorCommand = null;
        roomDirectorFingerprint = directorLayout = null;
        directorAudio = null;
        directorActorSlots = null;
        directorAliases.Clear();
        directorClaims.Clear();
        confirmedDirectorRevision = 0;
        followsRoomDirector = false;
        roomDirectorStatus = message;
        PublishDirectorView(false, message);
    }
}
