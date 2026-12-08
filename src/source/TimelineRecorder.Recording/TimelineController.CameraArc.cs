using System;
using System.Linq;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
	public bool SetCameraArcOffset(float horizontal, float vertical, bool recordUndo = true)
	{
		if (!float.IsFinite(horizontal) || !float.IsFinite(vertical)) return false;
		var key = CameraTimeline.Keyframes.FirstOrDefault(k => k.Id == CameraState.SelectedKeyframeId);
		if (key != null && recordUndo) BeginTimelineEdit();
		manualCameraFrame.ArcOffsetHorizontal = horizontal; manualCameraFrame.ArcOffsetVertical = vertical;
		PauseLiveCameraMonitorForManualEdit();
		if (key == null) return true;
		key.ArcOffsetHorizontal = horizontal; key.ArcOffsetVertical = vertical;
		key.TrimmedIncomingCurve = null;
		key.IncomingTangents = null;
		key.IncomingOrbit = null;
		var sample = Timeline.TimelineMath.Sample(CameraTimeline, CameraState.CurrentTime);
		sample.Time = CameraState.CurrentTime;
		ApplyActorRootFollow(sample, ActorRootTimelineTimeFromDirector(ToDirectorCameraTime(CameraState.CurrentTime)));
		if(IsCameraTrackEnabled("camera"))ApplyCameraTrackSample(sample,!ShouldHoldCameraOverride());
		return true;
	}
}
