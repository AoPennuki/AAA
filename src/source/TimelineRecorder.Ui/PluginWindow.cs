using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using TimelineRecorder.Recording;

namespace TimelineRecorder.Ui;

public sealed class PluginWindow
{
	internal Func<bool>? OpenExternalEnvironment { get; init; }
	internal Func<bool>? OpenKtisisWorkspace { get; init; }
	internal TimelineRecorder.Mirror.AaaStarRoomRuntime? ActorMirror { get; init; }
	internal TimelineRecorder.Mirror.AaaMirrorRuntime? RelayMirror { get; init; }
	internal Aaa.MapStageP1.MapStageRuntime? MapStage { get; init; }
	internal Aaa.MapStageRebuild.MapNativeStageQa? NativeMapStages { get; init; }
	internal HyWorldPanel? HyWorld { get; init; }

	internal void DrawHyWorldButton()
	{
		if (HyWorld == null) return;
		ImGui.SameLine();
		if (ImGui.Button("自由世界##hy_open")) HyWorld.Toggle();
	}

	internal void OpenHyWorld()
	{
		if (directorConsolePanel.MultiplayerWindowOpen) return;
		if (visible && studioMode) HyWorld?.OpenDocked();
		else HyWorld?.Toggle();
	}

	internal bool IsMirrorPoseMode(TimelineRecorder.Entities.TimelineActorEntity actor) =>
		visible && directorConsolePanel.IsMirrorPoseMode(actor);

	private sealed class FilePickerState
	{
		public string Directory;

		public string FileName;

		public string Error = string.Empty;
        public string Search = string.Empty;
        private string cachedDirectory="",cachedSearch="";
        private string[] cachedDirectories=Array.Empty<string>(),cachedFiles=Array.Empty<string>(),filteredFiles=Array.Empty<string>();
        private DateTime nextDirectoryCheck;
        private DateTime directoryWrite;

		public string Title { get; }

		public string[] Extensions { get; }
		public string Extension => Extensions[0];

		public bool SaveMode { get; }

		public Action<string> OnSelected { get; }

		public string PopupId { get; }

		public bool OpenRequested { get; set; } = true;

		public FilePickerState(string title, string[] extensions, string directory, string fileName, bool saveMode, Action<string> onSelected)
		{
			Title = title;
			Extensions = extensions.Select(ext => ext.StartsWith('.') ? ext : "." + ext).ToArray();
			Directory = directory;
			FileName = (string.IsNullOrWhiteSpace(fileName) ? ("untitled" + Extension) : fileName);
			SaveMode = saveMode;
			OnSelected = onSelected;
			PopupId = title + "##timeline_file_picker";
		}

		public void ChangeDirectory(string directory)
		{
			try
			{
				if (!System.IO.Directory.Exists(directory))
				{
					Error = UiText.T("目录不存在。", "Directory does not exist.");
					return;
				}
				Directory = Path.GetFullPath(directory);
				Error = string.Empty;
			}
			catch (Exception ex)
			{
				Error = string.Format(UiText.T("打开目录失败：{0}", "Failed to open directory: {0}"), ex.GetType().Name);
			}
		}

		public void GoParent()
		{
			string directoryName = Path.GetDirectoryName(Path.GetFullPath(Directory));
			if (!string.IsNullOrWhiteSpace(directoryName))
			{
				ChangeDirectory(directoryName);
			}
		}

		public string BuildSelectedPath()
		{
			string text = (string.IsNullOrWhiteSpace(FileName) ? ("untitled" + Extension) : FileName);
			if (Extensions.Length == 1 && !text.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
			{
				text += Extension;
			}
			return Path.Combine(Directory, text);
		}

        private void RefreshDirectory()
        {
            bool changed=!string.Equals(cachedDirectory,Directory,StringComparison.OrdinalIgnoreCase);
            if(!changed&&DateTime.UtcNow<nextDirectoryCheck)return;
            nextDirectoryCheck=DateTime.UtcNow.AddSeconds(1);
            try
            {
                var write=System.IO.Directory.GetLastWriteTimeUtc(Directory);
                if(!changed&&write==directoryWrite)return;
                cachedDirectories=System.IO.Directory.GetDirectories(Directory).OrderBy(Path.GetFileName).ToArray();
                cachedFiles = System.IO.Directory.GetFiles(Directory, Extensions.Length == 1 ? "*" + Extension : "*")
                    .Where(path => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(Path.GetFileName).ToArray();
                cachedDirectory=Directory;directoryWrite=write;cachedSearch="\0";
            }
            catch {cachedDirectory=Directory;cachedDirectories=cachedFiles=filteredFiles=Array.Empty<string>();cachedSearch="\0";}
        }
        public string[] EnumerateDirectories(){RefreshDirectory();return cachedDirectories;}
        public string[] EnumerateFiles()
        {
            RefreshDirectory();string query=Search.Trim();
            if(cachedSearch!=query)
            {
                filteredFiles=query.Length==0?cachedFiles:cachedFiles.Where(p=>Path.GetFileName(p).Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
                cachedSearch=query;
            }
            return filteredFiles;
        }

	}

	private const string KoFiUrl = "https://ko-fi.com/W7W716NJ1A";
	private const string AfdianUrl = "https://ifdian.net/a/Minoru";

	private const float SupportFooterHeight = 28f;

	private static readonly Vector2 SupportButtonSize = new Vector2(26f, 22f);

	private static readonly Vector2 SupportImagePadding = new Vector2(2f, 2f);

	private readonly TimelineController controller;

	private readonly ISharedImmediateTexture supportTexture;

	private readonly DirectorConsolePanel directorConsolePanel;

	private readonly DirectorMiniWindow directorMiniWindow;

	private FilePickerState? filePicker;

	private bool visible;

	private bool studioMode = true;

	internal enum PointerOwner { None, Viewport, Ui }
	private volatile PointerOwner freeCameraPointer;
	private volatile bool hostUiHidden;
	internal bool OwnsFreeCameraDrag => freeCameraPointer == PointerOwner.Viewport;
	internal bool AllowsFreeCameraWheel { get; private set; }
	internal void OnHostUiHidden() => hostUiHidden = true;
	internal bool TraceBoneIkDrag { get; set; }

	internal void SetStudioMode(bool enabled) => studioMode = enabled;

	internal bool IsMiniWindowVisible => directorMiniWindow.Visible;
	internal void DrawViewportPathVisibilityControls() => directorConsolePanel.DrawViewportPathVisibilityControls();

	public PluginWindow(TimelineController controller, ISharedImmediateTexture supportTexture)
	{
		this.controller = controller;
		this.supportTexture = supportTexture;
		directorConsolePanel = new DirectorConsolePanel(controller, this);
		directorMiniWindow = new DirectorMiniWindow(controller, this);
		studioMode = !UiLayout.HasSaved || UiLayout.SavedStartupMode != "main";
	}

	public void Toggle() => SetInterfaceVisible(!visible && !directorMiniWindow.Visible);

	internal void SetInterfaceVisible(bool show)
	{
		if (show)
		{
			if (!visible && !directorMiniWindow.Visible) ShowMiniWindow();
		}
		else
		{
			visible = false;
			directorMiniWindow.Visible = false;
			directorConsolePanel.CloseMultiplayerWindow();
			HyWorld?.CloseCarpetBar();
			filePicker = null;
		}
	}

	internal void ToggleNativeTests() => directorConsolePanel.ToggleNativeTests();

	internal void DrawWorldTransition()
	{
		if (!visible && directorConsolePanel.MultiplayerWindowOpen)
			directorConsolePanel.DrawMultiplayerWindow();
		else HyWorld?.Draw();
	}

	internal bool HyTextInputActive => !hostUiHidden && (hyTextInput || filePicker != null);
	private bool hyTextInput;

	public void Draw()
	{
		// A global ShowUi notification can arrive while the game HUD still suppresses Draw.
		hostUiHidden = false;
		hyTextInput = ImGui.GetIO().WantTextInput;
		ImGui.GetIO().ConfigWindowsMoveFromTitleBarOnly = true;
		directorConsolePanel.HandleUndoRedoShortcuts();
		bool environmentHovered = false;
		environmentHovered = directorConsolePanel.DrawNativeTestsWindow();
		environmentHovered |= HyWorld?.DrawCarpet() == true;
		if (!visible)
		{
			directorMiniWindow.Draw();
			environmentHovered |= directorConsolePanel.DrawMultiplayerWindow();
			if (!directorConsolePanel.MultiplayerWindowOpen) environmentHovered |= HyWorld?.Draw() == true;
			bool owns = false;
			if (directorMiniWindow.Visible && !environmentHovered)
				owns = directorConsolePanel.DrawMiniRootSceneOverlay();
			else
			{
				directorConsolePanel.CancelBoneGizmo();
			}
			directorConsolePanel.DeselectActorOnBlankClick(!directorMiniWindow.Visible || environmentHovered || owns);
			RouteFreeCameraInput(overlayOwnsPointer: environmentHovered || owns);
			return;
		}
		environmentHovered |= HyWorld?.Draw(allowFloating: !studioMode) == true;
		if (studioMode)
		{
			UiLayout.Current.StartupMode="studio";
			directorConsolePanel.DrawStudio(environmentHovered);
			return;
		}
		var viewport = ImGui.GetMainViewport();
		Vector2 initialSize = Vector2.Min(new Vector2(1080f, 820f), viewport.Size);
		ImGui.SetNextWindowSize(initialSize, ImGuiCond.FirstUseEver);
		ImGui.SetNextWindowPos(viewport.Pos + (viewport.Size - initialSize) * .5f, ImGuiCond.FirstUseEver);
		UiLayout.RestoreWindow("main");
		if (!ImGui.Begin($"{Plugin.ProductName} {Plugin.DisplayVersion}###aaa_main_window", ref visible))
		{
			ImGui.End();
			directorConsolePanel.CancelBoneGizmo();
			RouteFreeCameraInput(overlayOwnsPointer: environmentHovered);
			return;
		}
		DrawWindowSwitchOverlay("main", ShowMiniWindow);
		UiLayout.Current.StartupMode="main";UiLayout.ObserveWindow("main");
		float footerHeight = Math.Max(SupportFooterHeight, SupportButtonSize.Y + ImGui.GetStyle().ItemSpacing.Y);
		if (ImGui.BeginChild("main_editor_content", new Vector2(0f, -footerHeight), border: false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
		{
			directorConsolePanel.Draw();
		}
		ImGui.EndChild();
		DrawSupportButtons("main");
		DrawFilePicker();
		ImGui.End();
		bool boneHit = environmentHovered || (visible && !studioMode && directorConsolePanel.DrawWindowedBoneOverlay());
		directorConsolePanel.DeselectActorOnBlankClick(boneHit);
		RouteFreeCameraInput(overlayOwnsPointer: boneHit);
	}

	internal void ShowMainWindow()
	{
		visible = true;
		directorMiniWindow.Visible = false;
	}

	internal void ShowMiniWindow()
	{
		visible = false;
		directorMiniWindow.Visible = true;
	}

	internal void ToggleMiniWindow()
	{
		ShowMiniWindow();
	}

	internal void DrawWindowSwitchButton(string id, Action onClick)
	{
		Vector2 size = new Vector2(18f, 18f);
		ImU8String strId = new ImU8String(16, 1);
		strId.AppendLiteral("##window_switch_");
		strId.AppendFormatted(id);
		if (ImGui.InvisibleButton(strId, size))
		{
			onClick();
		}
		Vector2 itemRectMin = ImGui.GetItemRectMin();
		Vector2 itemRectMax = ImGui.GetItemRectMax();
		uint colorU = ImGui.GetColorU32(ImGui.IsItemHovered() ? new Vector4(1f, 1f, 1f, 1f) : new Vector4(0.9f, 0.9f, 0.94f, 1f));
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		windowDrawList.AddLine(new Vector2(itemRectMin.X + 4f, itemRectMin.Y + 8f), new Vector2(itemRectMin.X + 4f, itemRectMax.Y - 4f), colorU, 1.5f);
		windowDrawList.AddLine(new Vector2(itemRectMin.X + 4f, itemRectMax.Y - 4f), new Vector2(itemRectMax.X - 4f, itemRectMax.Y - 4f), colorU, 1.5f);
		windowDrawList.AddLine(new Vector2(itemRectMax.X - 4f, itemRectMax.Y - 4f), new Vector2(itemRectMax.X - 4f, itemRectMin.Y + 11f), colorU, 1.5f);
		windowDrawList.AddLine(new Vector2(itemRectMin.X + 4f, itemRectMin.Y + 8f), new Vector2(itemRectMin.X + 8f, itemRectMin.Y + 4f), colorU, 1.5f);
		windowDrawList.AddLine(new Vector2(itemRectMin.X + 8f, itemRectMin.Y + 4f), new Vector2(itemRectMin.X + 10f, itemRectMin.Y + 4f), colorU, 1.5f);
		windowDrawList.AddLine(new Vector2(itemRectMin.X + 8f, itemRectMax.Y - 8f), new Vector2(itemRectMax.X - 3f, itemRectMin.Y + 3f), colorU, 1.7f);
		windowDrawList.AddLine(new Vector2(itemRectMax.X - 9f, itemRectMin.Y + 3f), new Vector2(itemRectMax.X - 3f, itemRectMin.Y + 3f), colorU, 1.7f);
		windowDrawList.AddLine(new Vector2(itemRectMax.X - 3f, itemRectMin.Y + 3f), new Vector2(itemRectMax.X - 3f, itemRectMin.Y + 9f), colorU, 1.7f);
		if (ImGui.IsItemHovered())
		{
			ImGui.BeginTooltip();
			ImGui.TextUnformatted(UiText.T("切换编辑器", "Switch Editor"));
			ImGui.EndTooltip();
		}
	}

	internal bool DrawWindowSwitchOverlay(string id, Action onClick, string? title = null)
	{
		Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
		Vector2 windowPos = ImGui.GetWindowPos();
		Vector2 windowSize = ImGui.GetWindowSize();
		float switchY = windowPos.Y + (ImGui.GetFrameHeight() - 18f) * .5f;
		Vector2 cursorScreenPos2 = new Vector2(windowPos.X + windowSize.X - 68f, switchY);
		ImGui.PushClipRect(windowPos, windowPos + windowSize, intersectWithCurrentClipRect: false);
		bool pathsInTitle = title != null && DrawMiniTitleControls(id, title, windowPos, cursorScreenPos2.X);
		ImGui.SetCursorScreenPos(cursorScreenPos2);
		DrawWindowSwitchButton(id, onClick);
		ImGui.PopClipRect();
		ImGui.SetCursorScreenPos(cursorScreenPos);
		return pathsInTitle;
	}

	internal bool Button(string label, bool enabled)
	{
		if (!enabled)
		{
			ImGui.BeginDisabled();
		}
		bool flag = ImGui.Button(label);
		if (!enabled)
		{
			ImGui.EndDisabled();
		}
		return enabled & flag;
	}

	private bool DrawMiniTitleControls(string surface, string title, Vector2 windowPosition, float rightLimit)
	{
		var style = ImGui.GetStyle();
		float height = ImGui.GetFrameHeight();
		float scale = Math.Min(1f, height / SupportButtonSize.Y);
		float inset = style.FramePadding.X;
		if (style.WindowMenuButtonPosition == ImGuiDir.Left)
			inset += ImGui.GetFontSize() + style.ItemInnerSpacing.X;
		float left = windowPosition.X + inset;
		float titleWidth = ImGui.CalcTextSize(title).X;
		float titleLeft = left + Math.Max(0, rightLimit - left - titleWidth) * style.WindowTitleAlign.X;
		float spacing = style.ItemSpacing.X;
		float groupWidth = SupportButtonSize.X * scale * 2 + spacing;
		float x = titleLeft + titleWidth + spacing;
		float controlsWidth = DirectorPropertiesPanel.ViewportPathVisibilityControlsWidth();
		if (RelayMirror != null)
			controlsWidth += spacing + ImGui.CalcTextSize(UiText.T("联机", "Multiplayer")).X + 2 * style.FramePadding.X;
		bool pathsFit = x + groupWidth + spacing + controlsWidth <= rightLimit;
		if (x + groupWidth > rightLimit) x = titleLeft - spacing - groupWidth;
		if (x < left) return false;

		ImGui.SetCursorScreenPos(new Vector2(x, windowPosition.Y + (height - SupportButtonSize.Y * scale) * .5f));
		DrawSupportButtons(surface, scale);
		if (pathsFit)
		{
			ImGui.SetCursorScreenPos(new Vector2(x + groupWidth + spacing, windowPosition.Y));
			DrawMiniPathAndMultiplayerControls();
		}
		return pathsFit;
	}

	internal void DrawMiniPathAndMultiplayerControls()
	{
		DrawViewportPathVisibilityControls();
		if (RelayMirror != null)
		{
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("联机##mini_multiplayer", "Multiplayer##mini_multiplayer")))
			{
				Vector2 anchor = ImGui.GetWindowPos() + new Vector2(ImGui.GetWindowSize().X, 0);
				if (directorConsolePanel.ToggleMultiplayerWindow(anchor)) directorMiniWindow.CollapseOnNextDraw();
			}
		}
	}

	internal void DrawSupportButtons(string surface, float scale = 1)
	{
		DrawSupportButton($"##kofi_support_{surface}", KoFiUrl,
			UiText.T("在 Ko-fi 上支持作者", "Support the author on Ko-fi"), heart: false, scale);
		ImGui.SameLine();
		DrawSupportButton($"##afdian_support_{surface}", AfdianUrl,
			UiText.T("在爱发电上支持作者", "Support the author on Afdian"), heart: true, scale);
	}

	private void DrawSupportButton(string id, string url, string tooltip, bool heart, float scale)
	{
		if (ImGui.InvisibleButton(id, SupportButtonSize * scale))
		{
			TryUiAction(() =>
			{
				Process.Start(new ProcessStartInfo
				{
					FileName = url,
					UseShellExecute = true
				});
			});
		}
		Vector2 itemRectMin = ImGui.GetItemRectMin();
		Vector2 itemRectMax = ImGui.GetItemRectMax();
		bool hovered = ImGui.IsItemHovered();
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		if (hovered)
		{
			windowDrawList.AddRectFilled(itemRectMin, itemRectMax, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.1f)), 3f);
		}
		if (heart)
		{
			Vector2 center = (itemRectMin + itemRectMax) * .5f;
			uint red = ImGui.GetColorU32(new Vector4(hovered ? 1f : .92f, .23f, .33f, 1f));
			windowDrawList.AddTriangleFilled(center + new Vector2(-8f, -2f) * scale, center + new Vector2(8f, -2f) * scale, center + new Vector2(0f, 7f) * scale, red);
			windowDrawList.AddCircleFilled(center + new Vector2(-4f, -2f) * scale, 4f * scale, red);
			windowDrawList.AddCircleFilled(center + new Vector2(4f, -2f) * scale, 4f * scale, red);
		}
		else if (supportTexture.GetWrapOrDefault() is IDalamudTextureWrap texture)
		{
			windowDrawList.AddImage(texture.Handle, itemRectMin + SupportImagePadding * scale, itemRectMax - SupportImagePadding * scale, Vector2.Zero, Vector2.One, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, hovered ? 1f : .78f)));
		}
		if (hovered) ImGui.SetTooltip(tooltip);
	}

	internal void DrawPathInput(string label, ref string value, string extension)
	{
		ImGui.SetNextItemWidth(-1f);
		ImGui.InputText(label, ref value);
		if (!value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
		{
			ImGui.TextColored(new Vector4(1f, 0.8f, 0.2f, 1f), string.Format(UiText.T("文件扩展名应为：{0}", "File extension should be: {0}"), extension));
		}
	}

	internal void OpenSaveFile(string title, string extension, string currentPath, Action<string> onSelected)
	{
		OpenFilePicker(title, [extension], currentPath, saveMode: true, onSelected);
	}

	internal void OpenLoadFile(string title, string extension, string currentPath, Action<string> onSelected)
	{
		OpenLoadFile(title, [extension], currentPath, onSelected);
	}

	internal void OpenLoadFile(string title, string[] extensions, string currentPath, Action<string> onSelected)
	{
		OpenFilePicker(title, extensions, currentPath, saveMode: false, onSelected);
	}

	internal void TryUiAction(Action action)
	{
		try
		{
			action();
		}
		catch
		{
		}
	}

	internal static string FreeCameraLockLabel => UiText.T("禁止人物移动", "Lock Character", "キャラクターを固定");

	internal void DrawFreeCameraCharacterLock()
	{
		bool enabled = UiLayout.Current.LockCharacterInFreeCamera;
		if (ImGui.Checkbox(FreeCameraLockLabel, ref enabled))
		{
			UiLayout.Current.LockCharacterInFreeCamera = enabled;
			controller.SetFreeCameraCharacterLock(enabled);
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(enabled && controller.IsCameraFreeCamEnabled ? controller.CameraStatus
				: UiText.T("仅在自由相机开启时生效", "Applies while free camera is active"));
	}

	internal bool HasOpenFilePicker => filePicker != null;

	internal void DrawCameraRecordingWarning()
	{
		if (controller.CameraRecordingStartFailed)
		{
			ImGui.TextWrapped(UiText.T("无法读取相机，原轨道已保留。", "Could not read the camera. The previous track is still available."));
			return;
		}
		int missed = controller.CameraRecordingMissedFrames;
		int gaps = controller.CameraRecordingFrameworkGaps;
		if (gaps > 0)
		{
			float longest = controller.CameraRecordingLongestFrameworkGap;
			ImGui.TextWrapped(UiText.T($"录制中有 {gaps} 次长停顿，最长 {longest:0.00}s，已保留实际时间间隔。",
				$"Recording had {gaps} long update gaps, up to {longest:0.00}s. Their duration was preserved."));
		}
		if (missed > 0)
			ImGui.TextWrapped(UiText.T($"相机录制有 {missed} 次采样失败。缺失区间由相邻有效帧插值。",
				$"Camera capture missed {missed} samples. Playback interpolates between valid samples."));
		if (controller.CameraRecordingFinalReadFailed)
			ImGui.TextWrapped(UiText.T("未读取到结束画面，已保留最后一个有效采样。",
				"Could not read the final camera pose. The last valid sample was kept."));
	}

	// FreeCam ON is not the same thing as a native CAMERA mouse gesture.
	// Only the latter may release ImGui mouse capture. This invariant prevents
	// bone handle clicks from being warped back by the game's own cursor lock.
	internal static bool ShouldYieldMouseToGame(bool studioPreview, bool cameraGesture,
		bool cameraInputAllowed, bool editorOwnsPointer) =>
		studioPreview && cameraGesture && cameraInputAllowed && !editorOwnsPointer;

	internal static PointerOwner NextFreeCameraPointer(PointerOwner previous, bool active, bool held, bool modal, bool canStart)
	{
		if (!active) return PointerOwner.Ui; // Require a release after losing the input session.
		if (!held) return PointerOwner.None;
		if (modal) return PointerOwner.Ui;
		if (previous != PointerOwner.None) return previous;
		return canStart ? PointerOwner.Viewport : PointerOwner.Ui;
	}

	// Dalamud stops invoking Draw while its HUD is hidden. Poll on the framework thread
	// so a press, release or focus change during that interval reaches the camera.
	internal bool HostUiHidden => hostUiHidden;

	internal void RouteHiddenFreeCameraInput(bool focusedScene, bool held, bool typing, bool pointerOnGameUi)
	{
		if (!hostUiHidden) return;
		ApplyFreeCameraInput(focusedScene && controller.IsCameraFreeCamEnabled, held, typing, !pointerOnGameUi,
			pointerBlocked: pointerOnGameUi);
	}

	private void ApplyFreeCameraInput(bool active, bool held, bool modal, bool sceneUnderPointer, bool pointerBlocked = false)
	{
		freeCameraPointer = NextFreeCameraPointer(freeCameraPointer, active, held, modal || pointerBlocked, sceneUnderPointer);
		controller.AllowFreeCamKeyboardInput = active && !modal;
		AllowsFreeCameraWheel = active && !modal && sceneUnderPointer;
	}

	internal void RouteFreeCameraInput(bool inScene = true, bool studioPreview = false, bool overlayOwnsPointer = false)
	{
		bool foreground = DirectorInput.IsGameForeground();
		var io = ImGui.GetIO();
		// On Alt+Tab or desktop focus loss, discard the old mouse gesture.
		// Otherwise its previous Camera owner is reused when the user returns
		// to the game, and the native cursor can keep being pulled to the center.
		if (!foreground || io.AppFocusLost || !controller.IsCameraFreeCamEnabled)
		{
			ApplyFreeCameraInput(active: false, held: false, modal: false, sceneUnderPointer: false);
			return;
		}
		bool held = DirectorInput.IsNativeKeyDown(0x01) ||
			DirectorInput.IsNativeKeyDown(0x02) ||
			ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right);
		bool modal = filePicker != null || io.WantTextInput || DirectorInput.IsGameTextInputActive() ||
			ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
		bool uiUnderPointer = ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) ||
			DirectorInput.IsGamePointerOnUi();
		bool inClient = DirectorInput.IsPointerInGameClient();
		bool sceneUnderPointer = inClient && inScene && !overlayOwnsPointer && !uiUnderPointer && !ImGui.IsAnyItemActive();
		bool pressed = held && freeCameraPointer == PointerOwner.None;
		// Mouse gesture ownership is decided on press and retained until release.
		// Independently allow WASD while a bone editor owns the left mouse:
		// blocking the mouse must never zero the entire camera framework dt.
		ApplyFreeCameraInput(active: true, held, modal || uiUnderPointer || !inClient, sceneUnderPointer);
		TimelineRecorder.Game.Camera.NativeControl.AaaCameraTrace.Record(
			TimelineRecorder.Game.Camera.NativeControl.AaaCameraTrace.Stage.Route, (long)freeCameraPointer,
			held ? 1 : 0, pressed ? 1 : 0, controller.AllowFreeCamKeyboardInput ? 1 : 0, overlayOwnsPointer ? 1 : 0);
		// Do not hand the mouse to the GAME merely because FreeCam is enabled.
		// When idle or when a bone/root gizmo is hovered, ImGui MUST retain
		// real mouse coordinates and click events. Releasing capture on every
		// frame was the direct source of spring-back and unselectable bone handles.
		if (ShouldYieldMouseToGame(studioPreview,
			freeCameraPointer == PointerOwner.Viewport,
			controller.AllowFreeCamKeyboardInput, overlayOwnsPointer))
			ImGui.SetNextFrameWantCaptureMouse(false);
	}

	private void OpenFilePicker(string title, string[] extensions, string currentPath, bool saveMode, Action<string> onSelected)
	{
		string path = (string.IsNullOrWhiteSpace(currentPath) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "TimelineRecorder", "untitled" + extensions[0]) : currentPath);
		string text = Path.GetDirectoryName(path);
		if (string.IsNullOrWhiteSpace(text))
		{
			text = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
		}
		filePicker = new FilePickerState(title, extensions, text, Path.GetFileName(path), saveMode, onSelected);
	}

	internal void DrawFilePicker()
	{
		FilePickerState picker = filePicker;
		if (picker == null)
		{
			return;
		}
		if (picker.OpenRequested)
		{
			ImGui.OpenPopup(picker.PopupId);
			picker.OpenRequested = false;
		}
		bool open = true;
		if (!ImGui.BeginPopupModal(picker.PopupId, ref open, ImGuiWindowFlags.AlwaysAutoResize))
		{
			if (!open)
			{
				filePicker = null;
			}
			return;
		}
		ImGui.TextUnformatted(picker.Title);
		ImGui.SetNextItemWidth(680f);
		ImGui.InputText(UiText.T("目录", "Directory"), ref picker.Directory, 1024);
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("打开目录", "Open Directory")))
		{
			picker.ChangeDirectory(picker.Directory);
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("上一级", "Parent")))
		{
			picker.GoParent();
		}
		ImGui.SetNextItemWidth(680f);
		ImGui.InputText(UiText.T("文件名", "File Name"), ref picker.FileName);
        ImGui.SetNextItemWidth(680f);
        ImGui.InputTextWithHint(UiText.T("搜索","Search", "検索"),UiText.T("按文件名筛选当前目录","Filter this directory by filename"),ref picker.Search,256);
        ImGui.SameLine();if(ImGui.SmallButton(UiText.T("清除##file_search","Clear##file_search", "消去##file_search")))picker.Search=string.Empty;
		if (!string.IsNullOrWhiteSpace(picker.Error))
		{
			ImGui.TextColored(new Vector4(1f, 0.45f, 0.35f, 1f), picker.Error);
		}
		bool loadOnDoubleClick = false;
		if (ImGui.BeginChild("file_picker_entries", new Vector2(760f, 300f), border: true))
		{
			string[] array = picker.EnumerateDirectories();
			foreach (string text in array)
			{
				string fileName = Path.GetFileName(text);
				ImU8String label = new ImU8String(9, 3);
				label.AppendLiteral("[");
				label.AppendFormatted(UiText.T("目录", "Dir"));
				label.AppendLiteral("] ");
				label.AppendFormatted(fileName);
				label.AppendLiteral("##dir_");
				label.AppendFormatted(text);
				if (ImGui.Selectable(label))
				{
					picker.ChangeDirectory(text);
				}
			}
			array = picker.EnumerateFiles();
			foreach (string text2 in array)
			{
				string fileName2 = Path.GetFileName(text2);
				ImU8String label2 = new ImU8String(7, 2);
				label2.AppendFormatted(fileName2);
				label2.AppendLiteral("##file_");
				label2.AppendFormatted(text2);
				if (ImGui.Selectable(label2, string.Equals(picker.FileName, fileName2, StringComparison.OrdinalIgnoreCase), ImGuiSelectableFlags.AllowDoubleClick))
				{
					picker.FileName = fileName2;
					loadOnDoubleClick = !picker.SaveMode && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
				}
			}
		}
		ImGui.EndChild();
		ImGui.Separator();
		if (ImGui.Button(picker.SaveMode ? UiText.T("保存", "Save", "保存") : UiText.T("加载", "Load", "読み込む")) || loadOnDoubleClick)
		{
			string selectedPath = picker.BuildSelectedPath();
			if (!picker.SaveMode && !File.Exists(selectedPath))
			{
				picker.Error = UiText.T("选择的文件不存在。", "The selected file does not exist.");
			}
			else
			{
				try
				{
					picker.OnSelected(selectedPath);
					filePicker = null;
					ImGui.CloseCurrentPopup();
				}
				catch (Exception error) { picker.Error = error.Message; }
			}
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル")))
		{
			filePicker = null;
			ImGui.CloseCurrentPopup();
		}
		ImGui.EndPopup();
	}
}
