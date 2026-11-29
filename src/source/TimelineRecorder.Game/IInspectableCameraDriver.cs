using System.Collections.Generic;
using TimelineRecorder.Game.Camera.NativeControl;

namespace TimelineRecorder.Game;

public interface IInspectableCameraDriver
{
	IReadOnlyList<CameraPointerDiagnostic> GetCameraPointerDiagnostics();

	NativeCameraSnapshot GetCameraSnapshot();
}
