using System;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal static class ClientCursorRecovery
{
	// Respect the system/overlay cursor and avoid repeating a native Show call.
	internal static bool TryShow(bool gameForeground, bool gameCursorVisible, bool systemCursorVisible, Action showClientCursor)
	{
		if (!gameForeground || gameCursorVisible || systemCursorVisible) return false;
		showClientCursor();
		return true;
	}
}
