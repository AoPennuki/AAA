#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal bool CanEditRoomCamera => CanFollowRoomDirector && !IsCameraPlaying &&
        !IsDirectorPlaying && !IsPlaybackPaused &&
        (!SyncCameraWithActorPlayback || !IsActorPlaying && !IsActorWorkspacePlaying);

    internal AaaSharedTrack CaptureRoomCamera(string layout, IReadOnlyDictionary<Guid, MirrorLocalRole> roles)
    {
        var track = AuthoredCameraClone(CameraTimeline);
        track.Duration = TimelineMath.CameraDuration(track);
        var follows = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var frame in track.Keyframes.Where(frame => frame.FollowActorRoot))
        {
            if (frame.FollowActorBinding is not { } binding) throw new InvalidDataException("Missing camera follow binding.");
            var matches = ActorWorkspaceEntries.Where(actor => SameActorBinding(actor.Binding, binding))
                .SelectMany(actor => roles.Where(pair => pair.Value.WorkspaceActorId == actor.Id))
                .Select(pair => pair.Key).Distinct().Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Missing shared camera follow target.");
            follows.Add(frame.Id, matches[0]);
        }
        return AaaSharedTimeline.Camera(track, follows, layout);
    }

    internal void ImportRoomCamera(CameraTimeline track)
    {
        BeginTimelineEdit();
        CameraTimeline = track;
        CameraState.SelectedKeyframeId = null;
        CameraLensState.SelectedKeyframeId = null;
        CameraFovState.SelectedKeyframeId = null;
        CameraDistanceState.SelectedKeyframeId = null;
        CameraDofState.SelectedKeyframeId = null;
        NormalizeImportedTimelineKeyGroups();
        SyncCameraStateDuration();
    }
}
