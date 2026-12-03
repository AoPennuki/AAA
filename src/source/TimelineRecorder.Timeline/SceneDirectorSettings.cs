namespace TimelineRecorder.Timeline;

public sealed class SceneDirectorSettings
{
	public float CurrentTime { get; set; }

	public float PlaybackSpeed { get; set; } = 1f;

	public float CameraPlaybackSpeed { get; set; } = 1f;

	public float ActorRootPlaybackSpeed { get; set; } = 1f;

	public float ActorAnimationPlaybackSpeed { get; set; } = 1f;

	public bool SyncPlaybackSpeedWithCamera { get; set; } = true;

	public bool SyncPlaybackSpeedWithActorRoot { get; set; } = true;

	public bool SyncPlaybackSpeedWithActorAnimation { get; set; } = true;

	public bool LoopDirectorPlayback { get; set; }
	public bool ResetAnimationOnDirectorEnd { get; set; } = true;

	public bool LoopActorWorkspacePlayback { get; set; }

	public bool SyncCameraWithActorPlayback { get; set; }

	public bool SyncActorAnimationWithActorPlayback { get; set; } = true;

	public bool CameraBreathingOverlayEnabled { get; set; }

	public float CameraBreathingSpeed { get; set; } = 1f;

	public float CameraBreathingStrength { get; set; } = 1f;
}
