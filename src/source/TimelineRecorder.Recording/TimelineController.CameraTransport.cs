#nullable enable
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private bool directorOwnsCamera;
    private bool restoreFreeCameraAfterDirector;
    private bool restoreFreeCameraAfterCamera;
    private bool workspaceOwnsCamera;
    private bool cameraPlaybackOwnsOutput;
    private bool rootPlaybackOwnsCamera;
    private bool cameraReleasedForTransport;

    private bool CameraTransportActive => IsCameraPlaying || IsDirectorPlaying || IsActorWorkspacePlaying || IsActorPlaying ||
        pausedPlayback is { Camera: true } or { Director: true } or { Workspace: true } or { Actor: true };

    private bool CameraTransportReleased => cameraReleasedForTransport && CameraTransportActive;

    private void NoteCameraTransportWrite()
    {
        if (IsDirectorPlaying || pausedPlayback?.Director == true) directorOwnsCamera = true;
        else if (IsCameraPlaying || pausedPlayback?.Camera == true) cameraPlaybackOwnsOutput = true;
        else if (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) workspaceOwnsCamera = true;
        else if (IsActorPlaying || pausedPlayback?.Actor == true) rootPlaybackOwnsCamera = true;
    }

    private bool HasEnabledCameraPlayback =>
        IsCameraTrackEnabled("camera") && CameraTimeline.Keyframes.Count > 0 ||
        IsCameraTrackEnabled("lens") && (TimelineMath.HasFovTrack(CameraTimeline) || TimelineMath.HasDistanceTrack(CameraTimeline));

    private void FinishDirectorCameraOutput()
    {
        bool ownsCamera = directorOwnsCamera;
        bool restoreFree = restoreFreeCameraAfterDirector;
        directorOwnsCamera = restoreFreeCameraAfterDirector = false;
        if (!IsCameraRecording && ownsCamera) FinishCameraOutput(restoreFree);
        if (!IsCameraRecording) ReleaseDofOutput();
    }

    private void FinishCameraPlayback()
    {
        IsCameraPlaying = false;
        bool restoreFree = restoreFreeCameraAfterCamera;
        restoreFreeCameraAfterCamera = false;
        bool ownsOutput = cameraPlaybackOwnsOutput;
        cameraPlaybackOwnsOutput = false;
        if (ownsOutput || restoreFree) FinishCameraOutput(restoreFree);
        ReleaseDofOutput();
    }

    private void FinishCameraOutput(bool restoreFree)
    {
        if (preserveCameraDuringCleanup || cameraDriver.IsFreeCameraEnabled) return;
        if (restoreFree)
        {
            cameraDriver.SetFreeCameraEnabled(true);
            if (cameraDriver.IsFreeCameraEnabled) return;
        }
        ReleaseCameraOutput();
    }

    private void ReleaseCameraForAnimationReset(PausedPlayback paused)
    {
        if (IsCameraRecording) return;
        if (paused.Director && directorOwnsCamera)
            FinishCameraOutput(restoreFreeCameraAfterDirector);
        else if (paused.Camera && (cameraPlaybackOwnsOutput || restoreFreeCameraAfterCamera))
            FinishCameraOutput(restoreFreeCameraAfterCamera);
        else if (paused.Workspace && workspaceOwnsCamera || paused.Actor && rootPlaybackOwnsCamera)
            FinishCameraOutput(restoreFree: false);
        else return;
        ReleaseDofOutput();
    }

    private void ReacquirePausedTimelineCamera(PausedPlayback paused)
    {
        if (IsCameraRecording || !cameraDriver.IsFreeCameraEnabled || !HasEnabledCameraPlayback) return;
        if (paused.Director && directorOwnsCamera) restoreFreeCameraAfterDirector = true;
        else if (paused.Camera) restoreFreeCameraAfterCamera = true;
        else return;
        cameraDriver.SetFreeCameraEnabled(false);
    }
}
