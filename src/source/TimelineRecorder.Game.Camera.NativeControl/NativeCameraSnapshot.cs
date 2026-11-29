namespace TimelineRecorder.Game.Camera.NativeControl;

public sealed record NativeCameraSnapshot(bool IsValid, string Status, string CameraManager, string WorldCamera, string ActiveCamera, string MenuCamera, string RenderCamera, NativeGameCameraSnapshot? World, NativeGameCameraSnapshot? Active, NativeSceneCameraSnapshot? Render)
{
	public static NativeCameraSnapshot Unavailable(string status)
	{
		return new NativeCameraSnapshot(IsValid: false, status, "null", "null", "null", "null", "null", null, null, null);
	}
}
