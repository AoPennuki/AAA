using System;
using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private static string CameraLane(string track)=>track is "fov" or "distance"?"lens":track;
    public bool IsCameraTrackEnabled(string track)=>CameraTimeline.DisabledTracks?.Contains(CameraLane(track))!=true;
    public void SetCameraTrackEnabled(string track,bool enabled)
    {
        track=CameraLane(track);if(track is not ("camera" or "lens" or "dof"))return;
        CameraTimeline.DisabledTracks??=new();
        if(enabled)CameraTimeline.DisabledTracks.Remove(track);else CameraTimeline.DisabledTracks.Add(track);
        if (!enabled && track == "dof")
        {
            dofPreviewActive = false;
            cameraDofDriver.SuspendPlayback();
        }
        if (!enabled && (track is "camera" or "lens") && CameraTransportActive && !HasEnabledCameraPlayback &&
            (cameraPlaybackOwnsOutput || directorOwnsCamera || workspaceOwnsCamera || rootPlaybackOwnsCamera))
            FinishCameraOutput(restoreFree: false);
        if (!enabled || (track != "dof" && cameraDriver.IsFreeCameraEnabled) ||
            CurrentCameraTransportPosition(depthOnly: track == "dof") is not { } playback) return;
        if (track == "dof") ApplyCameraDofAtTime(playback.Time);
        else ApplyCameraAtTime(playback.Time, playback.RootTime);
    }

    // Editor time may be parked on a key, or clamped while a followed actor keeps moving.
    private (float Time, float? RootTime)? CurrentCameraTransportPosition(bool depthOnly)
    {
        if (IsCameraPlaying && !IsDirectorPlaying) return (cameraPlaybackTime, null);
        if (IsDirectorPlaying || pausedPlayback?.Director == true)
            return (directorCameraPlaybackTime, directorActorRootPlaybackTime);
        bool synchronizedDepth = depthOnly && SyncCameraWithActorPlayback;
        if ((IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) &&
            (CanApplyActorWorkspaceCamera || synchronizedDepth))
            return (CameraTimeForActorRootTime(ActorWorkspaceState.CurrentTime), ActorWorkspaceState.CurrentTime);
        if ((IsActorPlaying || pausedPlayback?.Actor == true) &&
            (CanApplySynchronizedActorCamera || synchronizedDepth))
            return (CameraTimeForActorRootTime(actorPlaybackTime), actorPlaybackTime);
        if (pausedPlayback?.Camera == true) return (cameraPlaybackTime, null);
        return null;
    }

    private bool ApplyCameraTrackSample(CameraKeyframe frame,bool preview)
    {
        if (CameraTransportReleased || cameraDriver.IsFreeCameraEnabled) return true;
        bool motion=IsCameraTrackEnabled("camera")&&CameraTimeline.Keyframes.Count>0,lens=IsCameraTrackEnabled("lens");
        if(!motion&&!lens)return true;
        if(!motion||!lens)
        {
            if(!cameraDriver.TryRead(out var current))return true;
            if(!motion)
            {
                if(!TimelineMath.HasFovTrack(CameraTimeline)&&!TimelineMath.HasDistanceTrack(CameraTimeline))return true;
                var value=CloneCameraFrame(current);
                if(TimelineMath.HasFovTrack(CameraTimeline))value.Fov=frame.Fov;
                if (TimelineMath.HasDistanceTrack(CameraTimeline))
                {
                    if (CameraTimeline.Keyframes.Count == 0) ApplyOpticalDolly(value, current.Distance, frame.Distance);
                    value.Distance = frame.Distance;
                }
                if (!cameraDriver.TrySetManualFrame(value)) return false;
                NoteCameraTransportWrite();
                return true;
            }
            frame.Fov=current.Fov;frame.Distance=current.Distance;
        }
        var output = frame;
        if (motion && lens && TimelineMath.HasDistanceTrack(CameraTimeline))
        {
            output = CloneCameraFrame(frame);
            ApplyCameraTrackDolly(output);
        }
        bool applied = preview ? cameraDriver.TryPreview(output) : cameraDriver.TryApply(output);
        if (applied) NoteCameraTransportWrite();
        return applied;
    }

    internal static void ApplyOpticalDolly(CameraKeyframe frame, float baseDistance, float targetDistance)
    {
        var direction = frame.LookAt - frame.Position;
        if (!TryGetDollyDirection(direction, baseDistance, targetDistance, out var forward)) return;

        // Preserve the optical orientation even when the zoom distance crosses
        // the authored look-at distance.
        var aimDistance = direction.Length();
        frame.Position += forward * (baseDistance - targetDistance);
        frame.LookAt = frame.Position + forward * aimDistance;
    }

    private static bool TryGetDollyDirection(Vector3 direction, float baseDistance, float targetDistance, out Vector3 forward)
    {
        forward = default;
        float lengthSquared = direction.LengthSquared();
        if (!float.IsFinite(baseDistance) || !float.IsFinite(targetDistance) || baseDistance <= 0 || targetDistance <= 0 ||
            !float.IsFinite(lengthSquared) || lengthSquared < 1e-8f) return false;
        forward = Vector3.Normalize(direction);
        return true;
    }
    private void ApplyCameraTrackDolly(CameraKeyframe frame) =>
        ApplyOpticalDolly(frame, TimelineMath.SampleCameraMotion(CameraTimeline, frame.Time).Distance, frame.Distance);

    internal sealed class CameraFollowSampleCache
    {
        private readonly List<(ActorBinding Binding, Vector3? Position)> reads = new();
        private readonly List<(ActorBinding Binding, TimelineActorEntity? Actor, float Period)> trackedActors = new();

        internal (TimelineActorEntity? Actor, float Period) ReadTrackedActor(TimelineController owner, ActorBinding binding)
        {
            foreach (var known in trackedActors)
                if (SameActorBinding(known.Binding, binding)) return (known.Actor, known.Period);
            var actor = owner.FindCameraFollowActor(binding);
            float period = actor == null ? 0 : owner.ActorLoopPeriod(actor);
            trackedActors.Add((binding, actor, period));
            return (actor, period);
        }

        internal bool ReadLiveRoot(TimelineController owner, ActorBinding binding, out Vector3 position)
        {
            foreach (var observed in reads)
            {
                if (!SameActorBinding(observed.Binding, binding)) continue;
                position = observed.Position.GetValueOrDefault();
                return observed.Position.HasValue;
            }
            bool read = owner.TryReadActorRootPosition(binding, out position);
            reads.Add((binding, read ? position : null));
            return read;
        }
    }

    internal Vector3 SampleCameraRoutePosition(float cameraTime, CameraKeyframe? node = null, CameraFollowSampleCache? follow = null)
    {
        var sample = node ?? TimelineMath.SampleCameraMotion(CameraTimeline, cameraTime);
        var position = sample.Position;
        var lookAt = sample.LookAt;
        if (sample.FollowActorRoot && sample.FollowActorBinding is { } binding &&
            TryGetFollowActorRoot(binding, ActorRootTimeForCameraTimelineTime(cameraTime), out var root, follow))
        {
            var offset = root - sample.FollowRootPosition;
            position += offset;
            lookAt += offset;
        }
        if (IsCameraTrackEnabled("lens") && TimelineMath.HasDistanceTrack(CameraTimeline))
        {
            float distance = TimelineMath.SampleDistance(CameraTimeline, cameraTime);
            if (TryGetDollyDirection(lookAt - position, sample.Distance, distance, out var forward))
                position += forward * (sample.Distance - distance);
        }
        return position;
    }
}
