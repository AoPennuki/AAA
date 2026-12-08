using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface ICameraDriver
{
	bool IsAvailable { get; }

	string Status { get; }

	bool IsFreeCameraEnabled { get; }
	bool IsFocusTargetViewEnabled => false;
	bool SetFocusTargetView(bool enabled) => false;

	bool TryRead(out CameraKeyframe frame);

	bool TryApply(CameraKeyframe frame);

	bool TryPreview(CameraKeyframe frame);
	bool TrySetManualFrame(CameraKeyframe frame) => TryApply(frame);
	bool TryRestoreDefaults() => false;

	void SetFreeCameraEnabled(bool enabled);

	bool SetFreeCameraCharacterLock(bool enabled) => !enabled;

	void UpdateFreeCamera(float deltaSeconds);

	void StopPlayback();
}
