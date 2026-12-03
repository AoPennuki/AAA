#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private long? roomDirectorRevision;
    private long? roomDirectorStartRevision;
    private float? roomDirectorTarget;
    private bool roomDirectorOwnsPlayback;
    private bool roomDirectorHolding;
    private RoomDirectorAudio roomDirectorPlaybackAudio;

    internal readonly record struct RoomDirectorAudio(ReferenceAudioClip? Clip, float StartTime);
    internal sealed record RoomDirectorProject(SceneProjectFile Archive, ReferenceAudioClip? Audio,
        IReadOnlyDictionary<int, TimelineActorEntity> ActorSlots);

    internal const string RoomDirectorAudioUnavailable = "请重新载入本机参考音频后启用同步";

    internal RoomDirectorAudio CurrentRoomDirectorAudio => new(ReferenceAudioWaveform, ReferenceAudio?.StartTime ?? 0);
    internal (long Start, long Current)? RoomDirectorActorWindow => roomDirectorOwnsPlayback &&
        (IsDirectorPlaying || roomDirectorHolding) && roomDirectorStartRevision is { } start &&
        roomDirectorRevision is { } current ? (start, current) : null;

    internal bool CanRepresentRoomDirectorActor(TimelineActorEntity actor) =>
        !IsTransientRoomActor(actor) && !IsRetainedRoomActor(actor) && !IsMirrorActorPinned(actor) &&
        !pendingAppearanceRestores.ContainsKey(actor.Id) &&
        GetActorWorkspacePlaybackEntries().Contains(actor) && actorSpawnDriver?.Owns(actor.Binding) == true &&
        actorSpawnDriver.IsReady(actor.Binding) && IsActorTrackEnabled(actor.Id, "root") &&
        IsActorTrackEnabled(actor.Id, "anim");

    internal bool CanFollowRoomDirector => !IsCameraRecording && !IsActorRecording && !IsActorWorkspaceRecording &&
        !IsActorAnimationRecording && !IsActorPoseRecording && !IsNativeBoneRecording && !IsParameterRecording;

    internal RoomDirectorProject? CaptureRoomDirectorProject(out string? issue)
    {
        issue = null;
        if (!CanFollowRoomDirector)
        {
            issue = "请先停止录制";
            return null;
        }
        var audio = ReferenceAudioWaveform;
        if (ReferenceAudio is { } reference && (audio == null || audio.FilePath != reference.FilePath))
        {
            issue = RoomDirectorAudioUnavailable;
            return null;
        }
        if (ActorWorkspaceEntries.Count == 0 &&
            (ActorTimeline.Keyframes.Count != 0 || TimelineMath.HasActorAnimationContent(ActorAnimationTimeline)))
        {
            issue = "请将独立角色轨道纳入场景工程后再同步";
            return null;
        }
        if (!float.IsFinite(DirectorDuration) || DirectorDuration <= 0)
        {
            issue = "请先载入或建立导演轨道";
            return null;
        }

        var project = BuildSceneProject(captureLiveAppearance: false, includeRoomPlacements: false);
        var entries = ActorWorkspaceEntries.Where(actor => !IsTransientRoomActor(actor)).ToArray();
        var actorSlots = new Dictionary<int, TimelineActorEntity>();
        project.ProjectName = "";
        project.Director.CurrentTime = 0;
        project.Camera.Duration = 0;
        foreach (var actor in project.Actors)
        {
            if (actor.VirtualActor && actor.Appearance is { IsValid: true } && actor.RootTimeline.Keyframes.Count != 0 &&
                actor.AnimationTimeline.Keyframes.Any(key => key.Time == 0 && key.ActionTimelineId != 0 && key.Slot == 0 && !key.Blend))
                actorSlots.Add(actor.ActorSlot, entries[actor.ActorSlot - 1]);
            actor.DisabledTracks = actor.DisabledTracks.OrderBy(key => key, StringComparer.Ordinal).ToArray();
            actor.GroupCollapsed = false;
            actor.RootTimeline.Duration = actor.AnimationTimeline.Duration = 0;
            actor.SavedBindingMetadata = actor.RootTimeline.Binding = actor.AnimationTimeline.Binding = new();
            foreach (var gaze in actor.AnimationTimeline.GazeKeyframes) gaze.NativeTargetId = 0;
        }
        foreach (var key in project.Camera.Keyframes) key.FollowActorBinding = null;
        foreach (var item in project.SceneObjects)
        {
            if (item.CasterActorId != null || item.CasterActorSlot != 0) item.CasterActorId = "";
            if (item.TargetActorId != null || item.TargetActorSlot != 0) item.TargetActorId = "";
        }
        if (project.AudioReference is { } audioReference && audio != null)
        {
            project.AudioReference = audioReference with
            {
                FilePath = "sha256:" + audio.ContentSha256 + Path.GetExtension(audio.FilePath).ToLowerInvariant(),
                Volume = 1
            };
        }
        return new(project, audio, actorSlots);
    }

    internal static string? FingerprintRoomDirectorProject(RoomDirectorProject snapshot)
    {
        try
        {
            using var verifiedAudio = snapshot.Audio?.OpenVerifiedFile();
            byte[] archive = JsonSerializer.SerializeToUtf8Bytes(snapshot.Archive, TimelineJsonContext.Default.SceneProjectFile);
            return Convert.ToHexString(SHA256.HashData(archive));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal void ApplyRoomDirectorSample(AaaDirectorTransportSample sample, RoomDirectorAudio audio)
    {
        if (sample.Status == AaaDirectorTransportStatus.Scheduled)
        {
            roomDirectorTarget = null;
            return;
        }
        if (sample.Status != AaaDirectorTransportStatus.Current || sample.PositionSeconds is not { } position)
        {
            ReleaseRoomDirector();
            return;
        }

        roomDirectorPlaybackAudio = audio;
        float duration = DirectorDuration;
        if (duration <= 0)
        {
            ReleaseRoomDirector();
            return;
        }
        position = sample.Playing && LoopDirectorPlayback ? position % duration : Math.Clamp(position, 0, duration);
        if (sample.Revision != roomDirectorRevision)
        {
            roomDirectorRevision = sample.Revision;
            if (sample.Operation == RoomDirectorOperation.Stop)
            {
                StopDirectorPlayback();
                SetDirectorCurrentTime(position, evaluate: false);
                roomDirectorOwnsPlayback = false;
            }
            else if (sample.Playing)
            {
                bool resume = sample.Operation == RoomDirectorOperation.Play &&
                    roomDirectorOwnsPlayback && pausedPlayback?.Director == true &&
                    Math.Abs(DirectorCurrentTime - position) < .075f;
                if (!resume && (IsDirectorPlaying || pausedPlayback?.Director == true)) StopDirectorPlayback();
                roomDirectorOwnsPlayback = true;
                if (!resume) SetDirectorCurrentTime(position, evaluate: false);
                PlayDirector(restartAtEnd: false);
                roomDirectorOwnsPlayback = IsDirectorPlaying;
            }
            else
            {
                if (IsDirectorPlaying) PausePlayback();
                roomDirectorOwnsPlayback = true;
                SetDirectorCurrentTime(position, evaluate: true);
            }
        }
        roomDirectorStartRevision = roomDirectorOwnsPlayback ? roomDirectorStartRevision ?? sample.Revision : null;
        roomDirectorHolding = roomDirectorOwnsPlayback && !sample.Playing;
        roomDirectorTarget = sample.Playing && roomDirectorOwnsPlayback && IsDirectorPlaying ? position : null;
    }

    internal void ReleaseRoomDirector()
    {
        if (roomDirectorOwnsPlayback) StopDirectorPlayback();
        roomDirectorOwnsPlayback = false;
        roomDirectorHolding = false;
        roomDirectorPlaybackAudio = default;
        roomDirectorRevision = roomDirectorStartRevision = null;
        roomDirectorTarget = null;
    }

    private float RoomDirectorAdjustedDelta(float delta)
    {
        if (roomDirectorTarget is not { } target) return delta;
        float error = target - directorPlaybackTime;
        float period = directorAuthoredEnd;
        if (LoopDirectorPlayback && period > 0)
        {
            if (error > period * .5f) error -= period;
            else if (error < -period * .5f) error += period;
        }
        return delta * Math.Clamp(1 + error * 2, .90f, 1.10f);
    }
}
