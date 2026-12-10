using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed class DirectorConsolePanel
{
	internal bool IsMirrorPoseMode(TimelineRecorder.Entities.TimelineActorEntity actor) =>
		state.BoneWorkspace && controller.SelectedActorWorkspaceEntry?.Id == actor.Id;

	private sealed record WorkspaceSnapshot(bool BoneWorkspace, DirectorSelectionKind Selection, string? SelectedActorId,
		bool ActorTrackOverview, int LastActorSelectionIndex, string ActiveTimelineTrack);

	private readonly TimelineController controller;

	private readonly PluginWindow window;

	private readonly DirectorConsoleState state = new DirectorConsoleState();

	private readonly DirectorTransportPanel transport;

	private readonly DirectorEntityListPanel entityList;

	private readonly DirectorPropertiesPanel properties;

	private readonly DirectorSceneObjectTools sceneObjectTools;

	private readonly DirectorTimelinePanel timeline;

	public DirectorConsolePanel(TimelineController controller, PluginWindow window)
	{
		this.controller = controller;
		this.window = window;
		transport = new DirectorTransportPanel(controller, window, state);
		sceneObjectTools = new DirectorSceneObjectTools(controller, window, state);
		properties = new DirectorPropertiesPanel(controller, window, state);
		entityList = new DirectorEntityListPanel(controller, state, transport, sceneObjectTools, properties);
		timeline = new DirectorTimelinePanel(controller, state, transport);
		if(UiLayout.HasSaved)
		{
			var saved=UiLayout.Current;state.Grid=new(saved.GridDivision);state.TimelineZoom=saved.TimelineZoom;state.TimelineScale=saved.TimelineScale;state.TimelineScrollSeconds=saved.TimelineScrollSeconds;
			toolsFloating=saved.ToolsFloating;studioEntityFraction=saved.EntityFraction;
			controller.CaptureCameraKey=saved.CaptureCameraKey;controller.CaptureCameraFocusKey=saved.CaptureFocusKey;controller.CaptureCameraDistanceKey=saved.CaptureDistanceKey;
		}
	}

	private float studioLeftWidth = -1f;
	private bool toolsFloating;
	private bool windowedToolsOpen;
	private bool studioCollapsed;
	private float studioRightWidth = -1f;
	private float studioBottomHeight = -1f;
	private float studioEntityFraction = .45f;
	private bool restoreStudioDimensions = UiLayout.HasSaved;
	private WorkspaceSnapshot? cameraReturnWorkspace;
	private const float ResizeHandleSize = 8f;

	internal bool MultiplayerWindowOpen => properties.MultiplayerWindowOpen;
	internal bool ToggleMultiplayerWindow(Vector2 anchor) => properties.ToggleMultiplayerWindow(anchor);
	internal bool DrawMultiplayerWindow() => properties.DrawMultiplayerWindow();
	internal void CloseMultiplayerWindow() => properties.CloseMultiplayerWindow();
	internal void ToggleNativeTests() => properties.ToggleNativeTests();
	internal bool DrawNativeTestsWindow() => properties.DrawNativeTestsWindow();

	public void Draw()
	{
		state.BoneWorkspace = false;
		if (ImGui.Button(UiText.T("全屏工作区", "Fullscreen Workspace", "全画面ワークスペース"))) window.SetStudioMode(true);
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("工具", "Tools", "ツール"))) windowedToolsOpen = !windowedToolsOpen;
		ImGui.SameLine();
		properties.DrawEnvironmentEditorButton();
		window.DrawHyWorldButton();
		transport.DrawProjectControls(inline: true);
		float y = Math.Clamp(ImGui.GetContentRegionAvail().Y - 390f, 320f, 430f);
		if (ImGui.BeginChild("director_entities", new Vector2(310f, y), border: true))
		{
			entityList.Draw();
		}
		ImGui.EndChild();
		ImGui.SameLine();
		if (ImGui.BeginChild("director_properties", new Vector2(0f, y), border: true))
		{
			properties.Draw();
		}
		ImGui.EndChild();
		ImGui.Separator();
		if (ImGui.BeginChild("director_timeline_area", new Vector2(0, 0), border: false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)) timeline.Draw();
		ImGui.EndChild();
		DrawFloatingTools(ref windowedToolsOpen, canDock: false);
	}

	// Panel arrangement adapted from the 1.0.2.42 studio workspace. All controls below
	// are the 1.0.2.12 panels and retain their original controller and state.
	public void DrawStudio(bool environmentHovered = false)
	{
        // Scope background styling to AAA's fullscreen panels only.
        using var childBackground=Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.ChildBg,Vector4.Zero);
		var viewport = ImGui.GetMainViewport();
		Vector2 origin = viewport.Pos, size = viewport.Size;
        if(UiLayout.Current.HideStudioUiDuringPlayback&&(controller.IsDirectorPlaying||controller.IsCameraPlaying||controller.IsActorPlaying||controller.IsActorAnimationPlaying||controller.IsMultiActorAnimationPlaying||controller.IsActorWorkspacePlaying))
        {CancelBoneGizmo();DrawRestorePlaybackUi(origin,size);window.RouteFreeCameraInput(overlayOwnsPointer: environmentHovered);return;}
		if (state.RequestBoneWorkspaceOpen)
		{
			state.RequestBoneWorkspaceOpen = false;
			if (state.BoneWorkspace) properties.OpenBoneWorkspace(fromBodyTimeline: true);
		}
		if(restoreStudioDimensions){studioLeftWidth=UiLayout.Current.LeftFraction*size.X;studioRightWidth=UiLayout.Current.RightFraction*size.X;studioBottomHeight=UiLayout.Current.BottomFraction*size.Y;restoreStudioDimensions=false;}
		float header = MathF.Round(Math.Min(size.Y * 0.22f, Math.Max(44f, ImGui.GetFrameHeightWithSpacing() + 16f)));
		float minBottom = Math.Min(160f, size.Y * 0.25f);
		if (state.BoneWorkspace)
			minBottom = Math.Max(minBottom, Math.Min(size.Y * .38f, 58f + (controller.ReferenceAudio == null ? 206f : 246f) * Math.Clamp(state.TimelineScale, .5f, 2.5f)));
		float maxBottom = Math.Max(minBottom, size.Y - header - Math.Min(180f, size.Y * 0.25f));
		float preferredBottom = size.Y * .17f;
		float bottom = Math.Clamp(studioBottomHeight < 0 ? preferredBottom : studioBottomHeight, minBottom, maxBottom);
		float minSide = Math.Min(150f, size.X * 0.18f);
		float minCenter = Math.Min(240f, size.X * 0.3f);
		float left = Math.Clamp(studioLeftWidth < 0 ? Math.Clamp(size.X * .105f, 180f, 300f) : studioLeftWidth, minSide, Math.Max(minSide, size.X - minSide - minCenter));
		float right = Math.Clamp(studioRightWidth < 0 ? Math.Clamp(size.X * .115f, 220f, 360f) : studioRightWidth, minSide, Math.Max(minSide, size.X - left - minCenter));
		left = MathF.Round(left);
		right = MathF.Round(right);
		bottom = MathF.Round(bottom);
		UiLayout.Current.LeftFraction=left/size.X;UiLayout.Current.RightFraction=right/size.X;UiLayout.Current.BottomFraction=bottom/size.Y;UiLayout.Current.EntityFraction=studioEntityFraction;UiLayout.Current.ToolsFloating=toolsFloating;
		const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
		BeginStudioPanel("##aaa_studio_header", origin, new Vector2(size.X, header), flags | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
		ImGui.TextUnformatted($"{Plugin.ProductName} {Plugin.DisplayVersion}"); ImGui.SameLine();
		if (ImGui.Button(UiText.T("返回窗口", "Windowed", "ウィンドウ表示"))) window.SetStudioMode(false);
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("简易动画录制器", "Simple Animation Recorder", "簡易アニメーションレコーダー"))) window.ShowMiniWindow();
		transport.DrawProjectControls(inline: true, supportSurface: "studio");
		string cameraLabel = UiText.T("相机", "Camera", "カメラ");
		string boneLabel = UiText.T("骨骼姿态", "Bone Pose", "ボーンポーズ");
		float spacing = ImGui.GetStyle().ItemSpacing.X;
		float labelWidth = Math.Max(ImGui.CalcTextSize(cameraLabel).X, ImGui.CalcTextSize(boneLabel).X);
		const float rightControlsWidth = 60f;
		float modeButtonWidth = Math.Max((right - rightControlsWidth - spacing) * .5f,
			labelWidth + ImGui.GetStyle().FramePadding.X * 2);
		float modeWidth = rightControlsWidth + modeButtonWidth;
		if (Plugin.BoneEditingVisible) modeWidth += modeButtonWidth + spacing;
		DrawStudioOpacity(size.X, modeWidth);
		window.DrawFilePicker();
		ImGui.SetCursorPos(new Vector2(size.X - modeWidth, 6));
		bool cameraButtonClicked = DrawStudioModeButton(cameraLabel, modeButtonWidth,
			!state.BoneWorkspace && state.Selection == DirectorSelectionKind.Camera);
		if (cameraButtonClicked) SwitchStudioWorkspace(false);
		if (Plugin.BoneEditingVisible)
		{
			ImGui.SameLine();
			if (DrawStudioModeButton(boneLabel, modeButtonWidth, state.BoneWorkspace))
				SwitchStudioWorkspace(true);
		}

		ImGui.SetCursorPos(new Vector2(size.X - 52, 6));
		window.DrawWindowSwitchButton("studio_top_right", window.ShowMiniWindow);
		float arrowWidth = ImGui.GetFrameHeight();
		ImGui.SetCursorPos(new Vector2(size.X - arrowWidth - 6, 6));
		if (ImGui.ArrowButton("##studio_collapse", studioCollapsed ? ImGuiDir.Down : ImGuiDir.Up))
		{
			studioCollapsed = !studioCollapsed;
			if (studioCollapsed) CancelBoneGizmo();
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(studioCollapsed ? UiText.T("展开全屏面板", "Expand Fullscreen Panels", "全画面パネルを開く") :
				UiText.T("折叠全屏面板", "Collapse Fullscreen Panels", "全画面パネルを折りたたむ"));
		ImGui.End();
		if (studioCollapsed)
		{
			var previewTop = origin + new Vector2(0, header);
			var previewExtent = size - new Vector2(0, header);
			bool owns = environmentHovered || DrawMiniSceneAndCameraOverlay(previewTop, previewExtent);
			DeselectActorOnBlankClick(owns);
			window.RouteFreeCameraInput(inScene: ImGui.GetMousePos().Y >= previewTop.Y,
				studioPreview: true, overlayOwnsPointer: owns);
			return;
		}

		BeginStudioPanel("##aaa_studio_entities", origin + new Vector2(0, header), new Vector2(left, size.Y - header - bottom), flags);
		DrawStudioSideSplitter("##studio_left_resize", left, minSide, Math.Max(minSide, size.X - right - minCenter), true);
		if (state.BoneWorkspace)
		{
			if (ImGui.BeginChild("##studio_entities_content", new Vector2(-ResizeHandleSize - 4f, 0))) entityList.Draw();
			ImGui.EndChild();
		}
		else
		{
			float availableChildHeight = Math.Max(2f, ImGui.GetContentRegionAvail().Y - ResizeHandleSize - ImGui.GetStyle().ItemSpacing.Y * 2);
			float minChildHeight = Math.Min(100f, availableChildHeight * .4f);
			float entityHeight = Math.Clamp(availableChildHeight * studioEntityFraction, minChildHeight, availableChildHeight - minChildHeight);
			if (toolsFloating) entityHeight = Math.Max(50, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
			if (ImGui.BeginChild("##studio_entities_content", new Vector2(-ResizeHandleSize - 4f, entityHeight))) entityList.Draw();
			ImGui.EndChild();
			if (!toolsFloating) DrawStudioEntityToolsSplitter(entityHeight, availableChildHeight, minChildHeight);
			if (toolsFloating)
			{
				if (ImGui.Button(UiText.T("工具窗口停靠左侧", "Dock Tools Left", "ツールを左に固定"))) toolsFloating = false;
			}
			else
			{
				if (ImGui.BeginChild("##studio_workspace_tools", new Vector2(-ResizeHandleSize - 4f, 0), false, ImGuiWindowFlags.HorizontalScrollbar))
				{
					if (ImGui.SmallButton(UiText.T("移动工具窗口", "Move Tools Window", "ツールを移動"))) toolsFloating = true;
					else DrawToolContents();
				}
				ImGui.EndChild();
			}
		}
		ImGui.End();

		BeginStudioPanel("##aaa_studio_properties", origin + new Vector2(size.X - right, header), new Vector2(right, size.Y - header - bottom), flags);
		DrawStudioSideSplitter("##studio_right_resize", right, minSide, Math.Max(minSide, size.X - left - minCenter), false);
		ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ResizeHandleSize + 4f);
		if (ImGui.BeginChild(state.BoneWorkspace ? "##studio_bone_inspector" : "##studio_properties_content",
			Vector2.Zero, false, ImGuiWindowFlags.HorizontalScrollbar))
		{
			if (state.BoneWorkspace) properties.DrawBoneWorkspace();
			else properties.Draw(fullscreen: true);
		}
		ImGui.EndChild();
		ImGui.End();

		BeginStudioPanel("##aaa_studio_timeline", origin + new Vector2(0, size.Y - bottom), new Vector2(size.X, bottom), flags);
		Vector2 divider = ImGui.GetCursorScreenPos();
		float dividerWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
		float grip = ResizeHandleSize;
		ImGui.InvisibleButton("##studio_bottom_resize", new Vector2(dividerWidth, grip));
		bool resizing = ImGui.IsItemActive(), hovered = ImGui.IsItemHovered();
		if (resizing) studioBottomHeight = Math.Clamp(bottom - ImGui.GetIO().MouseDelta.Y, minBottom, maxBottom);
		if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) studioBottomHeight = -1f;
		if (hovered || resizing) ImGui.SetTooltip(UiText.T("按住左键上下拖动调整时间轴高度；双击恢复默认。", "Drag up/down to resize the timeline. Double-click to reset."));
		var draw = ImGui.GetWindowDrawList();
		var line = hovered || resizing ? new Vector4(.20f,.65f,1f,.85f) : new Vector4(.55f,.65f,.67f,.65f);
		draw.AddLine(divider + new Vector2(0, grip / 2), divider + new Vector2(dividerWidth, grip / 2), ImGui.GetColorU32(line), 1f);
		if (ImGui.BeginChild("##studio_timeline_content", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
		{
			timeline.Draw(fullscreen: true);
		}
		ImGui.EndChild();
		ImGui.End();
		var previewOrigin = origin + new Vector2(left, header);
		var previewSize = new Vector2(size.X - left - right, size.Y - header - bottom);
		if (!state.BoneWorkspace)
		{
			DrawPreviewTransport(previewOrigin, previewSize);
			DrawFloatingTools(ref toolsFloating, canDock: true);
		}
		else properties.DrawBoneWorkspaceModeOverlay(previewOrigin, previewSize);
		bool boneHit = environmentHovered || DrawViewportOverlays(previewOrigin, previewSize, studioPreview: true);
		bool preview = IsStudioPreviewMouse(ImGui.GetIO().MousePos, origin, size, left, right, header, bottom);
		DeselectActorOnBlankClick(boneHit);
		window.RouteFreeCameraInput(inScene: preview, studioPreview: true, overlayOwnsPointer: boneHit);
	}

	internal static bool IsStudioPreviewMouse(Vector2 mouse, Vector2 origin, Vector2 size, float left, float right, float header, float bottom) =>
		mouse.X >= origin.X + left && mouse.X < origin.X + size.X - right &&
		mouse.Y >= origin.Y + header && mouse.Y < origin.Y + size.Y - bottom;

	private static bool DrawStudioModeButton(string label, float width, bool active)
	{
		if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
		bool clicked = ImGui.Button(label, new Vector2(width, 0));
		if (active) ImGui.PopStyleColor();
		return clicked;
	}

	private void SwitchStudioWorkspace(bool bones)
	{
		if (bones && !Plugin.BoneEditingVisible) return;
		CancelBoneGizmo();
		if (!bones && !state.BoneWorkspace && state.Selection == DirectorSelectionKind.Camera)
		{
			ReturnToPreviousWorkspace();
			return;
		}
		if (bones && state.BoneWorkspace)
		{
			state.BoneWorkspace = false;
			state.Selection = DirectorSelectionKind.Actor;
			state.SelectedActorId = controller.SelectedActorWorkspaceEntry?.Id;
			state.ActorTrackOverview = false;
			state.LastActorSelectionIndex = -1;
			state.ActiveTimelineTrack = "anim";
			ClearTimelineSelection();
			return;
		}
		if (!bones)
			cameraReturnWorkspace = new(state.BoneWorkspace, state.Selection, state.SelectedActorId,
				state.ActorTrackOverview, state.LastActorSelectionIndex, state.ActiveTimelineTrack);
		state.BoneWorkspace = bones;
		state.Selection = bones ? DirectorSelectionKind.Actor : DirectorSelectionKind.Camera;
		state.ActorTrackOverview = false;
		state.SelectedActorId = bones ? controller.SelectedActorWorkspaceEntry?.Id : null;
		state.LastActorSelectionIndex = -1;
		state.ActiveTimelineTrack = bones ? ActorBoneLanes.Body : "camera";
		ClearTimelineSelection();
		if (bones) properties.OpenBoneWorkspace();
	}

	private void ReturnToPreviousWorkspace()
	{
		CancelBoneGizmo();
		var previous = cameraReturnWorkspace ?? new(false, DirectorSelectionKind.Actor,
			controller.SelectedActorWorkspaceEntry?.Id, false, -1, "anim");
		cameraReturnWorkspace = null;
		// Camera → Actor must return to the ACTOR inspector, not silently
		// resurrect BoneWorkspace from the saved pre-camera state.
		// The dedicated Bone Pose button remains the explicit way to re-enter
		// pose editing, and FreeCam itself remains enabled independently.
		state.BoneWorkspace = false;
		state.Selection = previous.BoneWorkspace ? DirectorSelectionKind.Actor : previous.Selection;
		state.SelectedActorId = previous.BoneWorkspace
			? controller.SelectedActorWorkspaceEntry?.Id : previous.SelectedActorId;
		state.ActorTrackOverview = previous.BoneWorkspace ? false : previous.ActorTrackOverview;
		state.LastActorSelectionIndex = previous.BoneWorkspace ? -1 : previous.LastActorSelectionIndex;
		state.ActiveTimelineTrack = previous.BoneWorkspace ? "anim" : previous.ActiveTimelineTrack;
		ClearTimelineSelection();
	}

	public void CancelBoneGizmo()
	{
		properties.CancelCameraRouteDrag();
		properties.CancelRootSceneDrag();
		properties.CancelBoneGizmo();
	}

	private (string ActorId, Vector2 Mouse)? actorDeselectPress;

	internal void DeselectActorOnBlankClick(bool overlayOwnsPointer)
	{
		var mouse = ImGui.GetMousePos();
		var viewport = ImGui.GetMainViewport();
		var io = ImGui.GetIO();
		var selected = controller.SelectedActorWorkspaceEntry?.Id;
		if (selected == null || overlayOwnsPointer || controller.IsMouseOverNativeRoomActor || window.HasOpenFilePicker || io.AppFocusLost ||
			io.WantTextInput || io.KeyCtrl || io.KeyShift || io.KeyAlt || ImGui.IsAnyItemHovered() ||
			ImGui.IsAnyItemActive() || ImGui.IsMouseDown(ImGuiMouseButton.Right) ||
			ImGui.IsMouseDown(ImGuiMouseButton.Middle) ||
			ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) ||
			!IsStudioPreviewMouse(mouse, viewport.Pos, viewport.Size, 0, 0, 0, 0))
		{
			actorDeselectPress = null;
			return;
		}

		if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) actorDeselectPress = (selected, mouse);
		if (actorDeselectPress is not { } press) return;
		if (press.ActorId != selected ||
			Vector2.DistanceSquared(mouse, press.Mouse) > io.MouseDragThreshold * io.MouseDragThreshold)
		{
			actorDeselectPress = null;
			return;
		}
		if (!ImGui.IsMouseReleased(ImGuiMouseButton.Left))
		{
			if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) actorDeselectPress = null;
			return;
		}
		actorDeselectPress = null;
		controller.ClearActorWorkspaceSelection();
		state.SelectedActorId = null;
		state.LastActorSelectionIndex = -1;
	}

	internal void DrawViewportPathVisibilityControls() => properties.DrawViewportPathVisibilityControls();

	public bool DrawMiniRootSceneOverlay()
	{
		var viewport = ImGui.GetMainViewport();
		return DrawMiniSceneAndCameraOverlay(viewport.Pos, viewport.Size);
	}

	private bool DrawMiniSceneAndCameraOverlay(Vector2 origin, Vector2 size)
	{
		bool scene = properties.DrawRootSceneOverlay(origin, size, boneOwnsPointer: properties.OwnsCameraRouteDrag);
		bool camera = properties.DrawCameraRoute(origin, size, !scene && !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow));
		bool actor = properties.DrawActorModels(origin, size, !scene && !camera && !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow));
		return scene || camera || actor;
	}

	public bool DrawWindowedBoneOverlay()
	{
		
		var viewport = ImGui.GetMainViewport();
		return DrawViewportOverlays(viewport.Pos, viewport.Size);
	}

	private bool DrawViewportOverlays(Vector2 origin, Vector2 size, bool studioPreview = false)
	{
		bool bone = Plugin.BoneEditingVisible && !properties.OwnsCameraRouteDrag && !properties.OwnsRootSceneDrag && properties.DrawBoneOverlay(origin, size);
		bool rootOrScene = properties.DrawRootSceneOverlay(origin, size, bone || properties.OwnsCameraRouteDrag);
		bool uiUnderPointer = ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow);
		bool route = properties.DrawCameraRoute(origin, size, !bone && !rootOrScene && !uiUnderPointer);
		bool actor = properties.DrawActorModels(origin, size, !bone && !rootOrScene && !route && !uiUnderPointer);
		return bone || rootOrScene || route || actor;
	}



    private void DrawRestorePlaybackUi(Vector2 origin,Vector2 size)
    {
        float scale=Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        Vector2 buttonSize=new(22*scale);
        ImGui.SetNextWindowPos(origin+new Vector2(Math.Max(0,size.X-buttonSize.X-8*scale),8*scale),ImGuiCond.Always);
        ImGui.SetNextWindowSize(buttonSize,ImGuiCond.Always);ImGui.SetNextWindowSizeConstraints(buttonSize,buttonSize);ImGui.SetNextWindowBgAlpha(0);
        using var padding=Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.WindowPadding,Vector2.Zero);
        const ImGuiWindowFlags flags=ImGuiWindowFlags.NoTitleBar|ImGuiWindowFlags.NoResize|ImGuiWindowFlags.NoMove|ImGuiWindowFlags.NoSavedSettings|ImGuiWindowFlags.NoScrollbar|ImGuiWindowFlags.NoScrollWithMouse|ImGuiWindowFlags.NoFocusOnAppearing;
        if(ImGui.Begin("##aaa_restore_playback_ui",flags))
        {
            if(ImGui.InvisibleButton("##restore_pause_x",buttonSize))controller.PausePlaybackAndResetAnimations();
            bool hovered=ImGui.IsItemHovered();
            Vector2 min=ImGui.GetItemRectMin(),max=ImGui.GetItemRectMax(),inset=new(7*scale);
            var draw=ImGui.GetWindowDrawList();
            draw.AddRectFilled(min,max,ImGui.GetColorU32(new Vector4(.05f,.05f,.06f,.55f)),3*scale);
            uint color=ImGui.GetColorU32(hovered?new Vector4(1,.15f,.2f,1):new Vector4(.9f,.9f,.95f,.9f));
            draw.AddLine(min+inset,max-inset,color,1.5f*scale);
            draw.AddLine(new Vector2(min.X+inset.X,max.Y-inset.Y),new Vector2(max.X-inset.X,min.Y+inset.Y),color,1.5f*scale);
            if(hovered)ImGui.SetTooltip(UiText.T("恢复界面并暂停播放","Restore UI and pause playback"));
        }
        ImGui.End();
    }
    private static void DrawStudioOpacity(float width,float rightWidth)
    {
        float after=ImGui.GetItemRectMax().X-ImGui.GetWindowPos().X+12;
        float limit=width-rightWidth-12;
        string label=UiText.T("播放时隐藏界面","Hide UI During Playback", "再生中にUIを隠す");
        float checkWidth=ImGui.GetFrameHeight()+ImGui.GetStyle().ItemInnerSpacing.X+ImGui.CalcTextSize(label).X;
        float gap=ImGui.GetStyle().ItemSpacing.X;
        float sliderWidth=Math.Min(300,limit-after-checkWidth-gap);
        if(sliderWidth<100)return;
        float groupWidth=sliderWidth+checkWidth+gap;
        float x=Math.Clamp((width-groupWidth)*.5f,after,limit-groupWidth);
        ImGui.SetCursorPos(new Vector2(x,6));ImGui.SetNextItemWidth(sliderWidth);
        float percent=(1-UiLayout.Current.StudioBackgroundOpacity)*100;
        if(ImGui.SliderFloat("##studio_background_opacity",ref percent,0,100,UiText.T("面板透明度 %.0f%%","Panel Transparency %.0f%%", "パネルの透明度 %.0f%%")))UiLayout.Current.StudioBackgroundOpacity=1-percent/100;
        if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("0% 不透明，100% 全透明；保留界面配置可保存。","0% opaque, 100% transparent. Use Keep UI Layout to save."));
        ImGui.SameLine();bool hide=UiLayout.Current.HideStudioUiDuringPlayback;
        if(ImGui.Checkbox(label,ref hide))UiLayout.Current.HideStudioUiDuringPlayback=hide;
        if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("播放时仅保留右上角恢复/暂停按钮；恢复原布局并暂停在当前镜头。","Keep only Restore/Pause at the upper right during playback; restore the layout and pause at the current shot."));
    }

	private void DrawPreviewTransport(Vector2 previewOrigin, Vector2 previewSize)
	{
		Vector2 barSize = new Vector2(128, 32);
		ImGui.SetNextWindowPos(previewOrigin + new Vector2((previewSize.X - barSize.X) * .5f, Math.Max(0, previewSize.Y - barSize.Y - 4)), ImGuiCond.Always);
		ImGui.SetNextWindowSize(barSize, ImGuiCond.Always);
		ImGui.SetNextWindowBgAlpha(.55f);
		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6, 4));
		const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoFocusOnAppearing;
		if (ImGui.Begin("##aaa_preview_transport", flags)) transport.DrawPreviewPlaybackControls();
		ImGui.End();
		ImGui.PopStyleVar();
	}

	private void DrawToolContents()
	{
		sceneObjectTools.Draw();
		ImGui.Separator();
		properties.DrawCameraWorkspaceTools(defaultOpen: false, includeActorTools: true);
		properties.DrawViewportPathVisibilityControls();
		window.HyWorld?.DrawDocked();
		properties.DrawWorldWorkspaceTools();
		properties.DrawActorParameterTools();
	}

	private void DrawFloatingTools(ref bool open, bool canDock)
	{
		if (!open) return;
		ImGui.SetNextWindowSize(new Vector2(380, 580), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowBgAlpha(UiLayout.Current.StudioBackgroundOpacity);
		UiLayout.RestoreWindow("tools");
		if (ImGui.Begin(UiText.T("AAA 工具##aaa_movable_tools", "AAA Tools##aaa_movable_tools", "AAA ツール##aaa_movable_tools"), ref open, ImGuiWindowFlags.HorizontalScrollbar))
		{
			UiLayout.ObserveWindow("tools");
			if (canDock && ImGui.Button(UiText.T("停靠左侧", "Dock Left", "左に固定"))) open = false;
			DrawToolContents();
		}
		ImGui.End();
	}

	private void DrawStudioEntityToolsSplitter(float entityHeight, float availableHeight, float minHeight)
	{
		Vector2 position = ImGui.GetCursorScreenPos();
		float width = Math.Max(1f, ImGui.GetContentRegionAvail().X - ResizeHandleSize - 4f);
		ImGui.InvisibleButton("##studio_entity_tools_resize", new Vector2(width, ResizeHandleSize));
		bool active = ImGui.IsItemActive(), hovered = ImGui.IsItemHovered();
		if (active)
			studioEntityFraction = Math.Clamp(entityHeight + ImGui.GetIO().MouseDelta.Y, minHeight, availableHeight - minHeight) / availableHeight;
		if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) studioEntityFraction = .45f;
		if (hovered || active) ImGui.SetTooltip(UiText.T("上下拖动调整实体列表与工具区域高度；双击恢复默认。", "Drag up/down to resize the entity list and tools. Double-click to reset."));
		var line = hovered || active ? new Vector4(.20f,.65f,1f,.85f) : new Vector4(.55f,.65f,.67f,.65f);
		ImGui.GetWindowDrawList().AddLine(position + new Vector2(0, ResizeHandleSize / 2), position + new Vector2(width, ResizeHandleSize / 2), ImGui.GetColorU32(line), 1f);
	}

	private void DrawStudioSideSplitter(string id, float current, float min, float max, bool leftSide)
	{
		Vector2 cursor = ImGui.GetCursorScreenPos();
		Vector2 position = cursor;
		float grip = ResizeHandleSize;
		float height = Math.Max(1f, ImGui.GetContentRegionAvail().Y);
		if (leftSide) position.X += Math.Max(0, ImGui.GetContentRegionAvail().X - grip);
		ImGui.SetCursorScreenPos(position);
		ImGui.InvisibleButton(id, new Vector2(grip, height));
		bool active = ImGui.IsItemActive(), hovered = ImGui.IsItemHovered();
		if (active)
		{
			float width = Math.Clamp(current + (leftSide ? ImGui.GetIO().MouseDelta.X : -ImGui.GetIO().MouseDelta.X), min, max);
			if (leftSide) studioLeftWidth = width; else studioRightWidth = width;
		}
		if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
		{
			if (leftSide) studioLeftWidth = -1f; else studioRightWidth = -1f;
		}
		if (hovered || active) ImGui.SetTooltip(UiText.T("按住左键左右拖动调整面板宽度；双击恢复默认。", "Drag left/right to resize this panel. Double-click to reset."));
		var draw = ImGui.GetWindowDrawList();
		var line = hovered || active ? new Vector4(.20f,.65f,1f,.85f) : new Vector4(.55f,.65f,.67f,.65f);
		draw.AddLine(position + new Vector2(grip / 2, 0), position + new Vector2(grip / 2, height), ImGui.GetColorU32(line), 1f);
		ImGui.SetCursorScreenPos(cursor);
	}

	private static void BeginStudioPanel(string name, Vector2 position, Vector2 size, ImGuiWindowFlags flags)
	{
		ImGui.SetNextWindowPos(position, ImGuiCond.Always);
		ImGui.SetNextWindowSize(size, ImGuiCond.Always);
		ImGui.SetNextWindowBgAlpha(UiLayout.Current.StudioBackgroundOpacity);
		ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
		ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
		ImGui.Begin(name, flags);
		ImGui.PopStyleVar(2);
	}

	private bool undoKeyDown;
	private bool redoKeyDown;

	internal void HandleUndoRedoShortcuts()
	{
		bool foreground = DirectorInput.IsGameForeground();
		bool z = foreground && DirectorInput.IsNativeKeyDown('Z');
		bool y = foreground && DirectorInput.IsNativeKeyDown('Y');
		bool pressedZ = (z && !undoKeyDown) || ImGui.IsKeyPressed(ImGuiKey.Z, repeat: false);
		bool pressedY = (y && !redoKeyDown) || ImGui.IsKeyPressed(ImGuiKey.Y, repeat: false);
		undoKeyDown = z;
		redoKeyDown = y;
		if (!foreground || (!pressedZ && !pressedY) || !DirectorInput.IsCtrlDown() || ImGui.GetIO().WantTextInput ||
			DirectorInput.IsGameTextInputActive()) return;

		bool redo = pressedY || DirectorInput.IsShiftDown();
		if (redo ? !controller.CanRedoTimelineEdit : !controller.CanUndoTimelineEdit) return;
		CancelBoneGizmo();
		if (redo) controller.RedoTimelineEdit();
		else controller.UndoTimelineEdit();
		ClearTimelineSelection();
	}

	private void ClearTimelineSelection()
	{
		state.ClearTimelineKeySelection();
		controller.ClearTimelineKeySelection();
	}
}

