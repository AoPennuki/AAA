using System;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.UI;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal static class DirectorInput
{
	private const int VkShift = 16;

	private const int VkControl = 17;

	private const int VkLeftShift = 160;

	private const int VkRightShift = 161;

	private const int VkLeftControl = 162;

	private const int VkRightControl = 163;

	public static bool IsShiftDown()
	{
		if (!ImGui.GetIO().KeyShift && !ImGui.IsKeyDown(ImGuiKey.LeftShift) && !ImGui.IsKeyDown(ImGuiKey.RightShift) && !IsNativeKeyDown(16) && !IsNativeKeyDown(160))
		{
			return IsNativeKeyDown(161);
		}
		return true;
	}

	public static bool IsCtrlDown()
	{
		if (!ImGui.GetIO().KeyCtrl && !ImGui.IsKeyDown(ImGuiKey.LeftCtrl) && !ImGui.IsKeyDown(ImGuiKey.RightCtrl) && !IsNativeKeyDown(17) && !IsNativeKeyDown(162))
		{
			return IsNativeKeyDown(163);
		}
		return true;
	}

	internal static bool IsNativeKeyDown(int virtualKey)
	{
		return IsGameForeground() && (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
	}

	internal static bool IsGameForeground()
	{
		GetWindowThreadProcessId(GetForegroundWindow(), out uint process);
		return process == Environment.ProcessId;
	}

	internal static unsafe bool IsGamePointerOnUi()
	{
		if (FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Addresses.Instance.Value == 0) return false;
		var ui = RaptureAtkModule.Instance();
		return ui != null && ui->IsUiVisible && ui->AtkCollisionManager.IntersectingCollisionNode != null;
	}

	internal static unsafe bool IsGameTextInputActive()
	{
		if (FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Addresses.Instance.Value == 0) return false;
		var ui = RaptureAtkModule.Instance();
		return ui != null && ui->IsTextInputActive();
	}

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(nint window, out uint process);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int virtualKey);
}
