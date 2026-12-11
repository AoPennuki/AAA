using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Game.Camera.NativeControl;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel(TimelineController controller, PluginWindow window, DirectorConsoleState state)
{
	private bool linkedGaze;
	private bool arcOffsetUndoRecorded;
	private bool workspaceToolsSeparated;
	private string? lastActorPanelId;
	private bool initializeActorFolds;
	private bool freeCameraStartFailed;
	private bool focusTargetViewFailed;
	private readonly CameraPresetPanel cameraPresets = new();
	private bool worldPanelActive;
	private int cameraDofReadFrame = -1;
	private bool cameraDofReadable;
	private readonly KtisisGazePositionEditor linkedGazeInput = new();
	private readonly KtisisGazePositionEditor torsoGazeInput = new();
	private readonly KtisisGazePositionEditor headGazeInput = new();
	private readonly KtisisGazePositionEditor eyesGazeInput = new();
	public void Draw(bool fullscreen = false)
	{
		workspaceToolsSeparated = fullscreen;
		DrawActorMirror(controller.SelectedActorWorkspaceEntry);
        if (state.IsSceneSelection)
        {
            lastActorPanelId = null;
            DrawSceneObjectProperties();
            return;
        }
		if (state.Selection == DirectorSelectionKind.World)
		{
			lastActorPanelId = null;
			// Weather controls live in the left workspace tools; the camera
			// inspector remains available while the world timeline is selected.
			DrawCamera(); return;
		}
		if (state.Selection == DirectorSelectionKind.Camera)
		{
			lastActorPanelId = null;
			DrawCamera();
			return;
		}
		if (!string.IsNullOrWhiteSpace(state.SelectedActorId) && !controller.EntityManager.IsSelected(state.SelectedActorId))
		{
			controller.SelectActorWorkspaceEntry(state.SelectedActorId);
		}
		string? actorPanelId = controller.SelectedActorWorkspaceEntry?.Id;
		initializeActorFolds = workspaceToolsSeparated && actorPanelId != lastActorPanelId;
		lastActorPanelId = actorPanelId;
        if (controller.SelectedActorWorkspaceEntry is { } editing && controller.IsMirrorActorPinned(editing))
        {
            DrawLiveActor(editing);
            return;
        }
        DrawActor();
	}

    private void DrawLiveActor(TimelineActorEntity actor)
    {
        ImGui.TextUnformatted(actor.DisplayName);
        var frame = controller.ReadRoomActorFrame(actor);
        if (frame == null)
        {
            ImGui.TextDisabled("等待同步数据和模型");
            return;
        }
        if (window.RelayMirror is { } relay && relay.ReadRootEditState(actor, includeDraft: true) is { } editable &&
            UiLayout.Header(UiText.T("编辑镜像变换", "Edit Mirror Transform", "ミラーの座標を編集"), initialOpen: false))
        {
            var position = editable.Position;
            if (ImGui.DragFloat3("位置", ref position, .01f, -100_000, 100_000, "%.3f"))
                relay.EditRoot(actor, "position", position);
            float yaw = editable.Yaw;
            if (ImGui.DragFloat("朝向 (弧度)", ref yaw, .01f, -MathF.PI, MathF.PI, "%.3f"))
                relay.EditRoot(actor, "yaw", yaw);
        }
        if (actor.UsesLocalPresentation && UiLayout.Header(UiText.T("本地定向 VFX", "Local Directed VFX"), initialOpen: false))
        {
            var target = controller.ReadLocalMirrorTarget(actor);
            ImGui.TextUnformatted(target?.DisplayName ?? UiText.T("Shift 单击镜像指定目标。", "Shift-click a mirror to set the target."));
            string path = controller.ManualActorVfxFrame.ResourcePath;
            if (ImGui.InputText(UiText.T("AVFX 资源路径", "AVFX Resource Path"), ref path))
                controller.ManualActorVfxFrame.ResourcePath = path;
            if (window.Button(UiText.T("预览本地 VFX", "Preview Local VFX"), target != null && !string.IsNullOrWhiteSpace(path)))
                controller.RequestLocalRoomTargetVfxPreview(actor,
                    new ActorVfxEventKeyframe { ResourcePath = path, TargetMode = ActorVfxTargetMode.CurrentTarget });
            if (controller.LocalTargetPreviewStatus is { } status) ImGui.TextWrapped(status);
        }
    }

    private void DrawReceivedActor(TimelineActorEntity? actor)
    {
        if (actor == null || !controller.IsMirrorActorPinned(actor)) return;
        var frame = controller.ReadRoomActorFrame(actor);
        if (UiLayout.Header(UiText.T("联机接收参数（只读）", "Received Gaze (Read Only)", "受信した視線（読み取り専用）"),
            initialOpen: false))
            DrawMirrorGazeParameters(frame?.Gaze);
        if (UiLayout.Header(UiText.T("接收动画 ID（只读）", "Received Animation IDs (Read Only)", "受信したアニメーションID（読み取り専用）"),
            initialOpen: false))
        {
            if (frame == null)
                ImGui.TextDisabled(UiText.T("等待动画数据", "Waiting for animation data", "アニメーションデータを待機中"));
            else
            {
                if (controller.ReadSelectedActorModelId(actor) is { } modelId)
                    ImGui.TextUnformatted(UiText.T("模型 ID", "Model ID", "モデル ID") + $"  {modelId}");
                bool hasActiveAnimation = false;
                foreach (var animation in frame.Animation)
                {
                    if (animation.ActionTimelineId == 0) continue;
                    ImGui.TextUnformatted($"S{animation.Slot}  ·  {animation.ActionTimelineId}");
                    hasActiveAnimation = true;
                }
                if (!hasActiveAnimation)
                    ImGui.TextDisabled(UiText.T("无活动动画 ID", "No active animation ID", "再生中のアニメーションIDなし"));
            }
        }
    }

    private static void DrawMirrorGazeParameters(IReadOnlyList<ActorGazeKeyframe>? channels)
    {
        if (!ImGui.BeginTable("##mirror_gaze_xyz", 5, ImGuiTableFlags.SizingStretchProp)) return;
        ImGui.TableSetupColumn(UiText.T("通道", "Channel", "チャンネル"));
        ImGui.TableSetupColumn("X");
        ImGui.TableSetupColumn("Y");
        ImGui.TableSetupColumn("Z");
        ImGui.TableSetupColumn(UiText.T("状态", "State", "状態"));
        ImGui.TableHeadersRow();
        DrawRow(ActorGazeChannel.Torso, UiText.T("上身", "Torso", "上半身"));
        DrawRow(ActorGazeChannel.Head, UiText.T("头部", "Head", "頭部"));
        DrawRow(ActorGazeChannel.Eyes, UiText.T("眼神", "Eyes", "視線"));
        ImGui.EndTable();

        void DrawRow(ActorGazeChannel channel, string label)
        {
            var sample = channels?.FirstOrDefault(value => value.Channel == channel);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(label);
            DrawValue(sample?.Target.X);
            DrawValue(sample?.Target.Y);
            DrawValue(sample?.Target.Z);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(sample == null ? "—" : sample.Enabled
                ? UiText.T("启用", "On", "オン")
                : UiText.T("关闭", "Off", "オフ"));
        }

        static void DrawValue(float? value)
        {
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "—");
        }
    }

	internal void DrawCameraSidebar()
	{
		ImGui.PushID("camera_sidebar");
		ImGui.PushTextWrapPos(0);
		if (UiLayout.Header(UiText.T("相机控制", "Camera Controls", "カメラ操作"), initialOpen: false))
			DrawCamera(compact: true);
		DrawCameraMotionPresets(compact: true);
		ImGui.PopTextWrapPos();
		ImGui.PopID();
	}

	private void DrawCamera(bool compact = false)
	{
		if (!compact) ImGui.TextUnformatted(UiText.T("相机", "Camera", "カメラ"));
		bool freeCamera = controller.IsCameraFreeCamEnabled;
		if (ImGui.Checkbox(UiText.T("自由相机", "Free Camera", "フリーカメラ"), ref freeCamera))
		{
			controller.SetCameraFreeCamEnabled(freeCamera);
			freeCameraStartFailed = freeCamera && !controller.IsCameraFreeCamEnabled;
		}
		if (freeCameraStartFailed) ImGui.TextWrapped(controller.CameraStatus);
		ImGui.Checkbox(UiText.T("显示相机轨迹", "Show Path", "軌跡を表示"), ref showCameraRoute);
		ImGui.SameLine();
		uint savedColor = controller.CameraTimeline.RouteColor;
		var rgba = ImGui.ColorConvertU32ToFloat4(savedColor);
		var rgb = new Vector3(rgba.X, rgba.Y, rgba.Z);
		if (ImGui.ColorEdit3(UiText.Hidden(UiText.T("轨迹颜色", "Path Color", "軌跡の色"), "camera_route_color"),
			ref rgb, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
			controller.CameraTimeline.RouteColor = ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, rgba.W));
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("轨迹颜色", "Path Color", "軌跡の色"));
		ImGui.SameLine();
		if (ImGui.SmallButton(UiText.T("默认##camera_route_color", "Default##camera_route_color")))
			controller.CameraTimeline.RouteColor = CameraTimeline.DefaultRouteColor;
		if (showCameraRoute)
		{
			DrawCameraRouteFrameControls();
			DrawTrajectoryCurveTool(controller.CameraTimeline.Keyframes, key => "camera:" + key.Id, controller.CanEditViewportCameraKey,
				controller.SetViewportCameraCurve, controller.ResampleViewportCamera);
		}
		if (UiLayout.Header(UiText.T("相机控件", "Camera Controls", "カメラ操作"), initialOpen: false))
		{
			if (ImGui.Checkbox(UiText.T("视口变换套件##camera_route", "Viewport Transform Handles##camera_route"), ref showCameraRouteHandles))
				CancelCameraRouteDrag();
			if (showCameraRouteHandles)
			{
				if (ImGui.Checkbox(UiText.T("移动##camera_route", "Move##camera_route"), ref moveCameraRouteNode)) CancelCameraRouteDrag();
				ImGui.SameLine();
				if (ImGui.Checkbox(UiText.T("旋转##camera_route", "Rotate##camera_route"), ref rotateCameraRouteNode)) CancelCameraRouteDrag();
			}
		if (ImGui.Button(UiText.T("还原默认##camera_top", "Restore Defaults##camera_top", "初期設定に戻す##camera_top"))) controller.RestoreCameraDefaults();
		ContinueCameraButtonRow(UiText.T("释放相机", "Release Camera", "カメラを解除"), compact);
		if (ImGui.Button(UiText.T("释放相机", "Release Camera", "カメラを解除"))) controller.ReleaseCameraControl();
		string focusLabel = controller.IsFocusTargetViewEnabled
			? UiText.T("退出焦点查看", "Exit Focus View", "フォーカス表示を終了")
			: UiText.T("焦点目标", "Focus Target", "フォーカスターゲット");
		ContinueCameraButtonRow(focusLabel, compact);
		if (ImGui.Button(UiText.Hidden(focusLabel, "camera_focus_view")))
			focusTargetViewFailed = !controller.ToggleFocusTargetView();
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(UiText.T("查看已选的 AAA 镜像，或使用游戏焦点和软目标。", "View the selected AAA mirror, or use the game focus and soft targets."));
		if (focusTargetViewFailed)
			ImGui.TextWrapped(UiText.T("当前相机无法启用焦点查看。", "Focus View is unavailable for the current camera.", "現在のカメラではフォーカス表示を使えません。"));
		window.DrawFreeCameraCharacterLock();
		bool recordDof = controller.SyncCameraDofWithRecording;
		if (ImGui.Checkbox(UiText.T("相机录制时同步记录景深", "Record DoF With Camera", "カメラ記録時に被写界深度も記録"), ref recordDof))
			controller.SyncCameraDofWithRecording = recordDof;
		if (controller.IsCameraFreeCamEnabled)
			ImGui.TextWrapped(UiText.T("按住左键或右键拖动转向，双键同按前进。移动、跳跃／上升和飞行／潜水下降使用游戏按键。Shift 加速，滚轮调速。", "Drag with either mouse button to turn, hold both to move forward. Uses game bindings for movement, jump/ascent, and flight/diving descent. Shift boosts speed and the wheel adjusts it.", "左右どちらかのマウスボタンを押しながらドラッグで回転、両方を押すと前進します。移動と上下移動はゲーム内のキー設定に従います。Shiftで加速、ホイールで速度調整。"));
		}
		if (!compact && !workspaceToolsSeparated) DrawCameraWorkspaceTools();
        ImGui.PushID("camera_inspector");
        if (UiLayout.Header(UiText.T("处理已有运镜", "Process Camera Keys", "既存のカメラキーを加工"), initialOpen: true))
            cameraPresets.Draw(controller, SelectCameraTrack, presets: false, vertical: true);
        DrawCameraKeyframes(compact);
        DrawGposeDofEditor(compact);
        DrawCameraMonitor();
        ImGui.PopID();
	}

    private void DrawCameraMonitor()
    {
		bool v4 = controller.LiveCameraMonitor;
		if (ImGui.Checkbox(UiText.T("实时监测当前相机参数", "Monitor current camera live"), ref v4))
		{
			controller.LiveCameraMonitor = v4;
		}
		DrawCameraReadOnlySnapshot(controller.ManualCameraFrame);
    }

	public void DrawCameraWorkspaceTools(bool defaultOpen = true, bool includeActorTools = false)
	{
		ImGui.SetNextItemOpen(defaultOpen, ImGuiCond.Appearing);
		if (UiLayout.Header(UiText.T("文件 / 同步 / 播放", "File / Sync / Playback", "ファイル・同期・再生"), ImGuiTreeNodeFlags.DefaultOpen))
		{
			bool v = controller.SyncCameraWithActorPlayback;
			if (ImGui.Checkbox(UiText.T("播放角色路径时同步相机轨道", "Sync camera track when playing actor path"), ref v))
			{
				controller.SyncCameraWithActorPlayback = v;
			}
			ImGui.SameLine();
			bool v2 = controller.SyncCameraWithActorRecording;
			if (ImGui.Checkbox(UiText.T("录制角色路径时同步录制相机", "Record camera while recording actor path"), ref v2))
			{
				controller.SyncCameraWithActorRecording = v2;
			}
			ImGui.SameLine();
			bool v3 = controller.SyncCameraLensWithActorRecording;
			if (ImGui.Checkbox(UiText.T("同步视野角/视野距离", "Sync FOV/Zoom Distance"), ref v3))
			{
				controller.SyncCameraLensWithActorRecording = v3;
			}
			if (controller.SyncCameraWithActorPlayback)
			{
				ImGui.TextDisabled(UiText.T("播放角色路径时会自动启用运镜，并按同一时间播放 .gcam。", "Camera mode is enabled automatically and .gcam plays at the same time when actor path playback starts."));
			}
			string value = controller.CameraPath;
			window.DrawPathInput(UiText.T("相机文件", "Camera File", "カメラファイル"), ref value, ".gcam");
			controller.CameraPath = value;
			if (window.Button(controller.IsCameraRecording ? UiText.T("正在录制...", "Recording...") : UiText.T("开始录制", "Start Recording", "記録を開始"), !controller.IsCameraRecording))
			{
				controller.StartCameraRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("停止录制", "Stop Recording", "記録を停止"), controller.IsCameraRecording))
			{
				controller.StopCameraRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("保存 .gcam", "Save .gcam"), TimelineMath.CameraDuration(controller.CameraTimeline) > 0f))
			{
				window.OpenSaveFile(UiText.T("保存相机时间轴", "Save Camera Timeline", "カメラタイムラインを保存"), ".gcam", controller.CameraPath, (string path) =>
				{
					controller.CameraPath = path;
					controller.SaveCamera();
				});
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("加载 .gcam", "Load .gcam")))
			{
				window.OpenLoadFile(UiText.T("加载相机时间轴", "Load Camera Timeline", "カメラタイムラインを開く"), ".gcam", controller.CameraPath, (string path) =>
				{
					controller.CameraPath = path;
					controller.LoadCamera();
				});
			}
			ImGui.SameLine();
			bool flag = controller.CameraTimeline.Keyframes.Count > 0 || TimelineMath.HasFovTrack(controller.CameraTimeline) || TimelineMath.HasDistanceTrack(controller.CameraTimeline);
			bool flag2 = controller.CameraTimeline.DofKeyframes.Count > 0;
			bool enabled = !controller.IsCameraPlaying && TimelineMath.CameraDuration(controller.CameraTimeline) > 0f &&
                ((flag && controller.IsCameraAvailable) || (flag2 && controller.IsGposeDofAvailable));
			if (window.Button(controller.IsCameraPlaying ? UiText.T("播放中...", "Playing...") : UiText.T("播放", "Play", "再生"), enabled))
			{
				controller.PlayCamera();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("停止播放", "Stop Playback", "再生を停止"), controller.IsCameraPlaying))
			{
				controller.StopCameraPlayback();
			}
		}
		if (includeActorTools) DrawActorWorkspaceTools(separated: true);
	}

	private void DrawCameraKeyframes(bool compact)
	{
		ImGui.SetNextItemOpen(isOpen: !compact && workspaceToolsSeparated, ImGuiCond.Appearing);
		if (!UiLayout.Header(UiText.T("相机关键帧", "Camera Keyframes", "カメラのキーフレーム"), !compact && workspaceToolsSeparated ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
		{
			return;
		}
		CameraKeyframe manualCameraFrame = controller.ManualCameraFrame;
		DrawCameraArrivalMode(manualCameraFrame, compact);
		Vector2 arcOffset = new Vector2(manualCameraFrame.ArcOffsetHorizontal, manualCameraFrame.ArcOffsetVertical);
		if (ImGui.DragFloat2(UiText.T("弧线偏移", "Arc Offset"), ref arcOffset, .01f, -10000, 10000, "%.3f"))
		{
			controller.SetCameraArcOffset(arcOffset.X, arcOffset.Y, !arcOffsetUndoRecorded);
			arcOffsetUndoRecorded = true;
		}
		if (ImGui.IsItemDeactivated()) arcOffsetUndoRecorded = false;
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("水平 / 垂直偏移：负值向左或向下，正值向右或向上。作用于上一帧到当前帧，起点终点不变；在两帧之间拖动时间轴预览。", "Horizontal / vertical offset: negative is left/down, positive is right/up. Applies to the incoming segment, keeping both endpoints fixed. Scrub between the keys to preview."));

		if (UiLayout.Header(UiText.T("相机参数", "Camera Parameters", "カメラパラメータ")))
		{
			bool flag3 = false;
			bool flag4 = false;
			float v5 = controller.CameraState.CurrentTime;
			if (ImGui.DragFloat(UiText.Hidden(UiText.T("时间", "Time", "時間"), "camera_time"), ref v5, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				controller.SetCameraCurrentTime(v5, evaluate: true);
			}
			Vector3 v6 = manualCameraFrame.Position;
			if (ImGui.DragFloat3(UiText.T("位置", "Position", "位置"), ref v6, 0.01f))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.LookAt += v6 - manualCameraFrame.Position;
				manualCameraFrame.Position = v6;
				flag3 = true;
			}
			Vector3 v7 = manualCameraFrame.LookAt;
			if (ImGui.DragFloat3(UiText.T("注视点", "Look At", "注視点"), ref v7, 0.01f))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.LookAt = v7;
				flag3 = true;
			}
			float v8 = manualCameraFrame.HorizontalRotation;
			if (ImGui.DragFloat(UiText.T("水平旋转", "Yaw"), ref v8, 0.001f, -100f, 100f, "%.4f"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.HorizontalRotation = v8;
				flag3 = true;
				flag4 = true;
			}
			float v9 = manualCameraFrame.VerticalRotation;
			if (ImGui.DragFloat(UiText.T("垂直旋转", "Pitch"), ref v9, 0.001f, -100f, 100f, "%.4f"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.VerticalRotation = v9;
				flag3 = true;
				flag4 = true;
			}
			float roll = manualCameraFrame.Roll;
			if (ImGui.DragFloat(UiText.T("镜头倾斜", "Roll", "ロール"), ref roll, 0.001f, -MathF.PI, MathF.PI, "%.4f"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.Roll = roll;
				flag3 = true;
			}
			float v10 = manualCameraFrame.Fov;
            if (ImGui.DragFloat(UiText.T("视野角 / FOV", "FOV", "画角"), ref v10, 0.001f, 0.01f, 3.13f, "%.4f"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.Fov = v10;
				flag3 = true;
			}
			float v11 = manualCameraFrame.Distance;
            if (ImGui.DragFloat(UiText.T("视野距离 / Zoom Distance", "Zoom Distance", "ズーム距離"), ref v11, 0.01f, 0.001f, 200f, "%.3f"))
			{
				controller.PauseLiveCameraMonitorForManualEdit();
				manualCameraFrame.Position += Vector3.Normalize(manualCameraFrame.LookAt - manualCameraFrame.Position) * (manualCameraFrame.Distance - v11);
				manualCameraFrame.Distance = v11;
				flag3 = true;
			}
			if (flag4)
			{
				manualCameraFrame.LookAt = manualCameraFrame.Position + DirectionFromYawPitch(manualCameraFrame.HorizontalRotation, manualCameraFrame.VerticalRotation) * CurrentLookAtDistance(manualCameraFrame);
			}
			if (flag3)
			{
				controller.ApplyManualCamera();
			}
		}
		bool captureCamera=controller.CaptureCameraKey,captureFocus=controller.CaptureCameraFocusKey,captureDistance=controller.CaptureCameraDistanceKey;
		if(ImGui.Checkbox(UiText.T("相机","Camera", "カメラ")+"##capture_camera",ref captureCamera))controller.CaptureCameraKey=captureCamera;
		if (!compact) ImGui.SameLine();if(ImGui.Checkbox(UiText.T("对焦","Focus")+"##capture_focus",ref captureFocus))controller.CaptureCameraFocusKey=captureFocus;
		if (!compact) ImGui.SameLine();if(ImGui.Checkbox(UiText.T("视距","Zoom")+"##capture_distance",ref captureDistance))controller.CaptureCameraDistanceKey=captureDistance;
		UiLayout.Current.CaptureCameraKey=captureCamera;UiLayout.Current.CaptureFocusKey=captureFocus;UiLayout.Current.CaptureDistanceKey=captureDistance;
		if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加"))) controller.AddCameraKeyframeGroup();
		if(ImGui.IsItemHovered())ImGui.SetTooltip(string.IsNullOrEmpty(controller.CameraKeyCaptureStatus)?UiText.T("按勾选通道同时添加；相同时间已有关键帧时更新该帧。","Capture checked channels together; update an existing key at the same time."):controller.CameraKeyCaptureStatus);
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("还原默认", "Restore Defaults", "初期設定に戻す"))) controller.RestoreCameraDefaults();
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("读取当前相机", "Read Current Camera", "現在のカメラを取得")))
		{
			controller.ReadCurrentCameraToManual();
		}
		if (!compact) ImGui.SameLine();
		if (window.Button(UiText.T("应用相机", "Apply Camera", "カメラに適用"), true))
		{
			controller.ApplyManualCamera();
		}
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖当前时间", "Overwrite Current Time")))
		{
			controller.OverwriteCameraKeyframeAtCurrentTime();
		}
		if (!compact) ImGui.SameLine();
		if (window.Button(UiText.T("删除选中关键帧", "Delete Selected Keyframe"), controller.CameraState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedCameraKeyframe();
		}
		if (ImGui.Button(UiText.T("添加视野角", "Add FOV")))
		{
			controller.AddCameraFovKeyframeAtCurrentTime();
		}
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖视野角", "Overwrite FOV")))
		{
			controller.OverwriteCameraFovKeyframeAtCurrentTime();
		}
		if (!compact) ImGui.SameLine();
		if (window.Button(UiText.T("删除视野角", "Delete FOV"), controller.CameraFovState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedCameraFovKeyframe();
		}
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("添加视野距离", "Add Zoom Distance")))
		{
			controller.AddCameraDistanceKeyframeAtCurrentTime();
		}
		if (!compact) ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖视野距离", "Overwrite Zoom Distance")))
		{
			controller.OverwriteCameraDistanceKeyframeAtCurrentTime();
		}
		if (!compact) ImGui.SameLine();
		if (window.Button(UiText.T("删除视野距离", "Delete Zoom Distance"), controller.CameraDistanceState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedCameraDistanceKeyframe();
		}
		if (!compact) ImGui.SameLine();
		if (window.Button(UiText.T("清空相机轨道", "Clear Camera Track", "カメラトラックを消去"), controller.CameraTimeline.Keyframes.Count > 0))
		{
			controller.ClearCameraTimeline();
			state.SelectedCameraKeyIndex = -1;
			state.SelectedCameraLensKeyIndex = -1;
			state.SelectedCameraFovKeyIndex = -1;
			state.SelectedCameraDistanceKeyIndex = -1;
		}
	}

	private void DrawCameraMotionPresets(bool compact = false)
	{
		if (!UiLayout.Header(UiText.T("相机运镜预设", "Camera Motion Presets", "カメラワークのプリセット"), compact ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen,
		    initialOpen: compact ? false : null))
		{
			return;
		}
		cameraPresets.Draw(controller, SelectCameraTrack, vertical: !compact);
	}

	private void SelectCameraTrack() => state.ActiveTimelineTrack = "camera";

	private static void SetCameraFieldWidth(string label, bool compact, float width = 120)
	{
		float fit = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(label).X - ImGui.GetStyle().ItemInnerSpacing.X;
		ImGui.SetNextItemWidth(compact ? Math.Max(40, Math.Min(width, fit)) : width);
	}

	private static void ContinueCameraButtonRow(string label, bool compact)
	{
		float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
		float nextRight = ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X +
			ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
		if (!compact || nextRight <= right) ImGui.SameLine();
	}

	private void DrawCameraArrivalMode(CameraKeyframe frame, bool compact)
	{
		string label = UiText.T("到达当前帧的运镜", "Motion Into This Key");
		SetCameraFieldWidth(label, compact, 180);
		if (ImGui.BeginCombo(label, CameraKindLabel(frame.Kind)))
		{
			DrawCameraKindOption(frame, CameraKeyframeKind.Smooth, UiText.T("直线运镜", "Linear", "リニア"));
			DrawCameraKindOption(frame, CameraKeyframeKind.Cut, UiText.T("切镜", "Cut", "カット"));
			DrawCameraKindOption(frame, CameraKeyframeKind.OrbitLeft, UiText.T("左环绕", "Orbit Left"));
			DrawCameraKindOption(frame, CameraKeyframeKind.OrbitRight, UiText.T("右环绕", "Orbit Right"));
			DrawCameraKindOption(frame, CameraKeyframeKind.OrbitUp, UiText.T("向上环绕", "Orbit Up"));
			DrawCameraKindOption(frame, CameraKeyframeKind.OrbitDown, UiText.T("向下环绕", "Orbit Down"));
			ImGui.EndCombo();
		}
		if (!compact) ImGui.SameLine();
		ImGui.TextDisabled(UiText.T("该类型作用于上一帧到当前帧。", "Applies from the previous key into this key."));
	}

	private void DrawCameraKindOption(CameraKeyframe frame, CameraKeyframeKind kind, string label)
	{
		if (ImGui.Selectable(label, frame.Kind == kind))
		{
			controller.PauseLiveCameraMonitorForManualEdit();
			frame.Kind = kind;
			frame.Interpolation = ((kind == CameraKeyframeKind.Cut) ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth);
		}
	}

	private static string CameraKindLabel(CameraKeyframeKind kind)
	{
		return kind switch
		{
			CameraKeyframeKind.Cut => UiText.T("切镜", "Cut", "カット"), 
			CameraKeyframeKind.OrbitLeft => UiText.T("左环绕", "Orbit Left"), 
			CameraKeyframeKind.OrbitRight => UiText.T("右环绕", "Orbit Right"), 
			CameraKeyframeKind.OrbitUp => UiText.T("向上环绕", "Orbit Up"), 
			CameraKeyframeKind.OrbitDown => UiText.T("向下环绕", "Orbit Down"), 
			CameraKeyframeKind.Recorded => UiText.T("录制运镜", "Recorded Motion"), 
			_ => UiText.T("直线运镜", "Linear", "リニア"), 
		};
	}

	private void DrawCameraReadOnlySnapshot(CameraKeyframe frame)
	{
		Vector3 value = frame.LookAt - frame.Position;
		value = ((!(value.LengthSquared() > 1E-06f)) ? Vector3.Zero : Vector3.Normalize(value));
		ImU8String text = new ImU8String(25, 7);
		text.AppendFormatted(UiText.T("实时相机", "Live Camera", "カメラのリアルタイム表示"));
		text.AppendLiteral(": Pos(");
		text.AppendFormatted(frame.Position.X, "F3");
		text.AppendLiteral(", ");
		text.AppendFormatted(frame.Position.Y, "F3");
		text.AppendLiteral(", ");
		text.AppendFormatted(frame.Position.Z, "F3");
		text.AppendLiteral(")  ");
		text.AppendLiteral("LookAt(");
		text.AppendFormatted(frame.LookAt.X, "F3");
		text.AppendLiteral(", ");
		text.AppendFormatted(frame.LookAt.Y, "F3");
		text.AppendLiteral(", ");
		text.AppendFormatted(frame.LookAt.Z, "F3");
		text.AppendLiteral(")");
		ImGui.TextUnformatted(text);
		ImU8String text2 = new ImU8String(20, 6);
		text2.AppendFormatted(UiText.T("方向", "Direction", "方向"));
		text2.AppendLiteral("(");
		text2.AppendFormatted(value.X, "F4");
		text2.AppendLiteral(", ");
		text2.AppendFormatted(value.Y, "F4");
		text2.AppendLiteral(", ");
		text2.AppendFormatted(value.Z, "F4");
		text2.AppendLiteral(")  ");
		text2.AppendLiteral("Yaw ");
		text2.AppendFormatted(frame.HorizontalRotation, "F4");
		text2.AppendLiteral("  Pitch ");
		text2.AppendFormatted(frame.VerticalRotation, "F4");
		ImGui.TextUnformatted(text2);
		ImU8String text3 = new ImU8String(4, 4);
		text3.AppendFormatted(UiText.T("视野角", "FOV", "画角"));
		text3.AppendLiteral(" ");
		text3.AppendFormatted(frame.Fov, "F4");
		text3.AppendLiteral("  ");
		text3.AppendFormatted(UiText.T("视野距离", "Zoom Distance", "ズーム距離"));
		text3.AppendLiteral(" ");
		text3.AppendFormatted(frame.Distance, "F3");
		ImGui.TextUnformatted(text3);
	}

	private void DrawNativeCameraSnapshot()
	{
		if (UiLayout.Header(UiText.T("原生相机诊断", "Native Camera Diagnostics")))
		{
			NativeCameraSnapshot cameraSnapshot = controller.CameraSnapshot;
			ImGui.TextWrapped(cameraSnapshot.Status);
			ImU8String text = new ImU8String(31, 3);
			text.AppendLiteral("CameraManager ");
			text.AppendFormatted(cameraSnapshot.CameraManager);
			text.AppendLiteral("  World ");
			text.AppendFormatted(cameraSnapshot.WorldCamera);
			text.AppendLiteral("  Active ");
			text.AppendFormatted(cameraSnapshot.ActiveCamera);
			ImGui.TextUnformatted(text);
			ImU8String text2 = new ImU8String(14, 2);
			text2.AppendLiteral("Menu ");
			text2.AppendFormatted(cameraSnapshot.MenuCamera);
			text2.AppendLiteral("  Render ");
			text2.AppendFormatted(cameraSnapshot.RenderCamera);
			ImGui.TextUnformatted(text2);
			if (cameraSnapshot.World != null)
			{
				DrawNativeGameCamera("WorldCamera", cameraSnapshot.World);
			}
			if (cameraSnapshot.Active != null && (object)cameraSnapshot.Active != cameraSnapshot.World)
			{
				DrawNativeGameCamera("ActiveCamera", cameraSnapshot.Active);
			}
			if (cameraSnapshot.Render != null)
			{
				DrawNativeSceneCamera("RenderCamera", cameraSnapshot.Render);
			}
		}
	}

	private static void DrawNativeGameCamera(string label, NativeGameCameraSnapshot camera)
	{
		ImGui.Separator();
		ImGui.TextUnformatted(label);
		ImU8String text = new ImU8String(4, 4);
		text.AppendFormatted(UiText.T("位置候选", "Position Candidate"));
		text.AppendLiteral(" ");
		text.AppendFormatted(Format(camera.PositionCandidate));
		text.AppendLiteral("  ");
		text.AppendFormatted(UiText.T("注视候选", "LookAt Candidate"));
		text.AppendLiteral(" ");
		text.AppendFormatted(Format(camera.LookAtCandidate));
		ImGui.TextUnformatted(text);
		ImU8String text2 = new ImU8String(18, 3);
		text2.AppendLiteral("DirH ");
		text2.AppendFormatted(camera.DirH, "F4");
		text2.AppendLiteral("  DirV ");
		text2.AppendFormatted(camera.DirV, "F4");
		text2.AppendLiteral("  FoV ");
		text2.AppendFormatted(camera.FoV, "F4");
		ImGui.TextUnformatted(text2);
		ImU8String text3 = new ImU8String(30, 4);
		text3.AppendLiteral("Distance ");
		text3.AppendFormatted(camera.Distance, "F3");
		text3.AppendLiteral("  Interp ");
		text3.AppendFormatted(camera.InterpDistance, "F3");
		text3.AppendLiteral("  Min ");
		text3.AppendFormatted(camera.MinDistance, "F3");
		text3.AppendLiteral("  Max ");
		text3.AppendFormatted(camera.MaxDistance, "F3");
		ImGui.TextUnformatted(text3);
		ImU8String text4 = new ImU8String(18, 1);
		text4.AppendLiteral("ShouldResetAngles ");
		text4.AppendFormatted(camera.ShouldResetAngles);
		ImGui.TextUnformatted(text4);
	}

	private static void DrawNativeSceneCamera(string label, NativeSceneCameraSnapshot camera)
	{
		ImGui.Separator();
		ImGui.TextUnformatted(label);
		ImU8String text = new ImU8String(18, 2);
		text.AppendLiteral("Position ");
		text.AppendFormatted(Format(camera.Position));
		text.AppendLiteral("  LookAt ");
		text.AppendFormatted(Format(camera.LookAt));
		ImGui.TextUnformatted(text);
		ImU8String text2 = new ImU8String(9, 1);
		text2.AppendLiteral("Rotation ");
		text2.AppendFormatted(Format(camera.Rotation));
		ImGui.TextUnformatted(text2);
	}

	private static string Format(Vector3 value)
	{
		return $"({value.X:F3}, {value.Y:F3}, {value.Z:F3})";
	}

	private static string Format(Vector4 value)
	{
		return $"({value.X:F4}, {value.Y:F4}, {value.Z:F4}, {value.W:F4})";
	}

	private static float CurrentLookAtDistance(CameraKeyframe frame)
	{
		float num = Vector3.Distance(frame.Position, frame.LookAt);
		if (num > 0.001f)
		{
			return num;
		}
		if (!(MathF.Abs(frame.Distance) > 0.001f))
		{
			return 8f;
		}
		return MathF.Abs(frame.Distance);
	}

	private static Vector3 DirectionFromYawPitch(float yaw, float pitch)
	{
		return new Vector3((0f - MathF.Sin(yaw)) * MathF.Cos(pitch), MathF.Sin(pitch), (0f - MathF.Cos(yaw)) * MathF.Cos(pitch));
	}

	private void DrawCameraPointerDiagnostics()
	{
		if (!UiLayout.Header(UiText.T("相机地址校验", "Camera Address Check")))
		{
			return;
		}
		ImGui.TextDisabled(UiText.T("相机指针来自 FFXIVClientStructs；输入状态通过 InputManager 公开成员函数读取。", "Camera pointers come from FFXIVClientStructs; input state uses the public InputManager member function."));
		IReadOnlyList<CameraPointerDiagnostic> cameraPointerDiagnostics = controller.CameraPointerDiagnostics;
		if (cameraPointerDiagnostics.Count == 0)
		{
			ImGui.TextDisabled(UiText.T("当前相机后端没有可显示的地址诊断。", "The current camera backend has no address diagnostics to display."));
			return;
		}
		if (!ImGui.BeginChild("camera_pointer_diagnostics", new Vector2(0f, 190f), border: true, ImGuiWindowFlags.HorizontalScrollbar))
		{
			ImGui.EndChild();
			return;
		}
		ImGui.TextUnformatted(UiText.T("状态   名称            地址                  vtable/首指针          角色", "Status   Name            Address               vtable/first ptr      Role"));
		ImGui.Separator();
		foreach (CameraPointerDiagnostic item in cameraPointerDiagnostics)
		{
			ImGui.TextColored(item.IsValid ? new Vector4(0.35f, 1f, 0.45f, 1f) : new Vector4(1f, 0.35f, 0.35f, 1f), item.IsValid ? UiText.T("有效", "Valid") : UiText.T("无效", "Invalid"));
			ImGui.SameLine(58f);
			ImGui.TextUnformatted(item.Name);
			ImGui.SameLine(178f);
			ImGui.TextUnformatted(item.AddressText);
			ImGui.SameLine(350f);
			ImGui.TextUnformatted(item.VTableText);
			ImGui.SameLine(525f);
			ImGui.TextUnformatted(item.Role);
			ImU8String text = new ImU8String(2, 2);
			text.AppendFormatted(UiText.T("来源", "Source"));
			text.AppendLiteral(": ");
			text.AppendFormatted(item.Source);
			ImGui.TextDisabled(text);
			ImU8String text2 = new ImU8String(2, 2);
			text2.AppendFormatted(UiText.T("备注", "Note"));
			text2.AppendLiteral(": ");
			text2.AppendFormatted(item.Note);
			ImGui.TextDisabled(text2);
			ImGui.Spacing();
		}
		ImGui.EndChild();
	}

	private void SetActorFoldDefault(bool open)
	{
		ImGui.SetNextItemOpen(open,ImGuiCond.Once);
	}

	public bool DrawActorWorkspaceTools(bool separated = false)
	{
		var selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry == null) return false;
		if (separated) ImGui.SetNextItemOpen(false, ImGuiCond.Appearing);
		else SetActorFoldDefault(false);
		if (UiLayout.Header(UiText.T("文件 / 同步 / 实体", "File / Sync / Entity", "ファイル・同期・対象"), separated ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen))
		{
			ImGui.TextWrapped(controller.ActorStatus);
			if (!string.IsNullOrWhiteSpace(controller.ActorRecordingStatus))
			{
				ImGui.TextWrapped(controller.ActorRecordingStatus);
			}
			string value = controller.ActorPath;
			window.DrawPathInput(UiText.T("角色轨迹文件", "Actor Path File"), ref value, ".gactor");
			controller.ActorPath = value;
			if (ImGui.Button(UiText.T("保存到实体", "Save To Entity")))
			{
				controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("删除实体", "Delete Entity")))
			{
				controller.RemoveSelectedActorWorkspaceEntry();
				state.SelectedActorId = controller.SelectedActorWorkspaceEntry?.Id;
				if (state.SelectedActorId == null)
				{
					state.Selection = DirectorSelectionKind.Camera;
				}
				return false;
			}
			bool v = controller.SyncActorAnimationWithActorPlayback;
			if (ImGui.Checkbox(UiText.T("播放路径同步动画 ID", "Sync animation ID on path playback"), ref v))
			{
				controller.SyncActorAnimationWithActorPlayback = v;
			}
			ImGui.SameLine();
			bool v2 = controller.SyncActorAnimationWithActorRecording;
			if (ImGui.Checkbox(UiText.T("录制路径同步动画 ID", "Sync animation ID on path recording"), ref v2))
			{
				controller.SyncActorAnimationWithActorRecording = v2;
			}
			ImGui.SameLine();
			bool v3 = controller.SyncActorGazeWithActorRecording;
			if (ImGui.Checkbox(UiText.T("同步录制上身/头部/眼神", "Record Torso/Head/Eyes"), ref v3))
			{
				controller.SyncActorGazeWithActorRecording = v3;
			}
			bool rootDiagnostics = controller.RootRecordingDiagnosticsEnabled;
			bool rootRecordingActive = controller.IsActorRecording || controller.IsActorWorkspaceRecording;
			if (rootRecordingActive) ImGui.BeginDisabled();
			if (ImGui.Checkbox(UiText.T("根位移诊断", "Root Motion Diagnostics"), ref rootDiagnostics))
				controller.RootRecordingDiagnosticsEnabled = rootDiagnostics;
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip(UiText.T("在开始根位移录制前设置。停止时报告读取成功率、最大采样间隔、筛帧数量、来源变化、根录制路径耗时，以及完整插件 Update 的 p95/p99 和线程分配。完整 Update 包含骨骼预览与采集状态更新，但不包含骨骼 Hook 回调本身和游戏总帧耗时。",
					"Set before root recording. On stop, reports read success, maximum sample gap, smart-filter counts, source changes, root-path timing, and full plugin Update p95/p99 and thread allocations. Full Update includes bone preview and capture-status work, but excludes the bone Hook callback itself and total game-frame time.",
					"根移動の記録開始前に設定します。停止時に読み取り成功率、最大サンプル間隔、フィルター数、ソース変更、根記録経路の時間、およびプラグイン Update 全体の p95/p99 とスレッド割り当てを表示します。Update 全体には骨プレビューと記録状態の更新が含まれますが、骨 Hook コールバック自体とゲーム全体のフレーム時間は含みません。"));
			if (rootRecordingActive) ImGui.EndDisabled();
			if (window.Button(controller.IsActorRecording ? UiText.T("正在录制角色...", "Recording Actor...") : UiText.T("开始录制角色", "Start Actor Record"), !controller.IsActorRecording))
			{
				controller.LoadSelectedWorkspaceEntryToEditors();
				controller.StartActorRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("停止录制", "Stop Recording", "記録を停止"), controller.IsActorRecording))
			{
				controller.StopActorRecord();
				controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
			}
			ImGui.SameLine();
			if (window.Button(controller.IsActorWorkspaceRecording ? UiText.T("同步录制中...", "Sync Recording...") : UiText.T("同步录制全部实体", "Record All Entities"), !controller.IsActorWorkspaceRecording && controller.ActorWorkspaceEntries.Count > 0))
			{
				controller.StartActorWorkspaceRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("同步录制选中实体", "Record Selected Entities"), !controller.IsActorWorkspaceRecording && controller.SelectedActorWorkspaceEntries.Count > 0))
			{
				controller.StartSelectedActorWorkspaceRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("停止同步录制", "Stop Sync Record"), controller.IsActorWorkspaceRecording))
			{
				controller.StopActorWorkspaceRecord();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("保存 .gactor", "Save .gactor"), controller.ActorTimeline.Keyframes.Count > 0))
			{
				window.OpenSaveFile(UiText.T("保存角色轨迹", "Save Actor Path"), ".gactor", controller.ActorPath, (string path) =>
				{
					controller.ActorPath = path;
					controller.SaveActor();
				});
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("加载 .gactor", "Load .gactor")))
			{
				window.OpenLoadFile(UiText.T("加载角色轨迹", "Load Actor Path"), ".gactor", controller.ActorPath, (string path) =>
				{
					controller.ActorPath = path;
					controller.LoadActor();
					controller.CaptureCurrentRootToSelectedWorkspaceEntry();
				});
			}
		}
		return true;
	}

	private void DrawActor()
	{
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry == null)
		{
			ImGui.TextDisabled(UiText.T("请在左侧点击 + 新建目标，从场景单位列表添加一个时间轴实体。", "Click + New Target on the left to add a timeline entity from scene units."));
			return;
		}
		ImU8String text = new ImU8String(2, 2);
		text.AppendFormatted(UiText.T("角色", "Actor", "キャラクター"));
		text.AppendLiteral(": ");
		text.AppendFormatted(selectedActorWorkspaceEntry.DisplayName);
		ImGui.TextUnformatted(text);
		ImGui.SameLine();
		ImU8String text2 = new ImU8String(2, 2);
		text2.AppendFormatted(UiText.T("绑定", "Binding", "割り当て"));
		text2.AppendLiteral(": ");
		text2.AppendFormatted(string.IsNullOrWhiteSpace(selectedActorWorkspaceEntry.Binding.Name) ? UiText.T("未绑定", "Unbound", "未割り当て") : selectedActorWorkspaceEntry.Binding.Name);
		ImGui.TextUnformatted(text2);
        ImGui.SameLine();
        bool actorFreeCamera=controller.IsCameraFreeCamEnabled;
        if(ImGui.Checkbox(UiText.Hidden(UiText.T("自由相机","Free Camera", "フリーカメラ"),"actor_header_free_camera"),ref actorFreeCamera))
            window.TryUiAction(()=>controller.SetCameraFreeCamEnabled(actorFreeCamera));
        if(!string.IsNullOrEmpty(controller.ActorBindingModeStatus))ImGui.TextDisabled(controller.ActorBindingModeStatus);
		if (!workspaceToolsSeparated && !DrawActorWorkspaceTools()) return;
		DrawAppearanceEditor();
		SetActorFoldDefault(true);
		if (UiLayout.Header(UiText.T("根位移关键帧", "Root Motion Keyframes", "ルート移動キー"),initialOpen:true))
		{
			DrawRootSceneOptions();
			float v5 = controller.ActorWorkspaceState.CurrentTime;
			if (ImGui.DragFloat(UiText.T("角色时间", "Actor Time", "キャラクターの時刻"), ref v5, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
			{
				controller.SetActorWorkspaceCurrentTime(v5, evaluate: true);
			}
			ActorRootKeyframe manualActorFrame = controller.ManualActorFrame;
			Vector3 v6 = manualActorFrame.Position;
			if (ImGui.DragFloat3(UiText.T("根位移位置", "Root Position", "ルート位置"), ref v6, 0.01f))
			{
				manualActorFrame.Position = v6;
				controller.ApplyManualActor();
			}
			Quaternion fullRotation = manualActorFrame.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, manualActorFrame.Rotation);
			Vector3 euler = RootRotationToEulerDegrees(fullRotation);
			if (ImGui.DragFloat3(UiText.T("根位移旋转 XYZ (度)", "Root Rotation XYZ (Degrees)", "ルート回転 XYZ（度）"), ref euler, 0.1f, 0f, 0f, "%.2f"))
			{
				const float radians = MathF.PI / 180f;
				manualActorFrame.ModelRotation = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(euler.Y * radians, euler.X * radians, euler.Z * radians));
				manualActorFrame.Rotation = euler.Y * radians;
				controller.ApplyManualActor();
			}
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("平滑移动", "Smooth", "スムーズ"), "root_smooth"), manualActorFrame.Interpolation == KeyframeInterpolationMode.Smooth))
			{
				manualActorFrame.Interpolation = KeyframeInterpolationMode.Smooth;
			}
			ImGui.SameLine();
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("切换", "Cut", "カット"), "root_cut"), manualActorFrame.Interpolation == KeyframeInterpolationMode.Cut))
			{
				manualActorFrame.Interpolation = KeyframeInterpolationMode.Cut;
			}
			if (ImGui.Button(UiText.T("添加", "Add", "追加") + "##actor_root_add"))
			{
				controller.AddActorKeyframeAtCurrentTime();
				controller.CaptureCurrentRootToSelectedWorkspaceEntry();
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##actor_root_reset")) controller.ResetCurrentActorRoot();
			ImGui.SameLine();
			if (window.Button(UiText.T("删除", "Delete", "削除") + "##actor_root_delete", controller.ActorState.SelectedKeyframeId != null))
			{
				controller.DeleteSelectedActorKeyframe();
				controller.CaptureCurrentRootToSelectedWorkspaceEntry();
			}
		}
		DrawActorAnimationEditor();
		DrawBlendAnimationFold();
		DrawActorVfxEditor();
		if (Plugin.BoneEditingVisible && !workspaceToolsSeparated) DrawActorBoneEditor(selectedActorWorkspaceEntry);
		DrawActorLipEditor();
		DrawGposePoseEditors();
		DrawNativeEyeEditor();
	}

	private void DrawActorAnimationEditor()
	{
		SetActorFoldDefault(true);
		if (!UiLayout.Header(UiText.T("动画 ID 事件", "Animation ID Events", "アニメーションイベント")))
		{
			return;
		}
		ActorAnimationKeyframe manualActorAnimationFrame = controller.ManualActorAnimationFrame;
		DrawAnimationSlotSelector(manualActorAnimationFrame);
		var observed = controller.ReadSelectedActorLiveAnimation(manualActorAnimationFrame.Slot);
		string liveId = observed switch
		{
			null => "—",
			0 => UiText.T("无活动动画", "No active animation", "再生中のアニメーションなし"),
			_ => observed.Value.ToString()
		};
		ImGui.TextUnformatted(UiText.T("实时动画 ID（只读）", "Live Animation ID (Read Only)", "再生中のアニメーションID（読み取り専用）") + "  " + liveId);
		BrioOriginalAnimationSelector.Draw(manualActorAnimationFrame, () => controller.PlayManualActorAnimationLoop(),modelId:controller.TryGetActorAppearance(out var animationAppearance)?animationAppearance.ModelCharaId:-1);
		ImGui.SameLine();
		ImGui.SetNextItemWidth(Math.Max(60f, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(UiText.T("动画 ID", "Animation ID", "アニメーションID")).X - ImGui.GetStyle().ItemInnerSpacing.X));
		int data = manualActorAnimationFrame.ActionTimelineId;
		if (ImGui.InputInt(UiText.T("动画 ID", "Animation ID", "アニメーションID"), ref data))
		{
			manualActorAnimationFrame.ActionTimelineId = (ushort)Math.Clamp(data, 0, 65535);
		}
		float v8 = manualActorAnimationFrame.Speed;
		if (ImGui.DragFloat(UiText.T("动画速度", "Animation Speed", "アニメーション速度"), ref v8, 0.001f, 0f, 8f, "%.3f"))
		{
			manualActorAnimationFrame.Speed = Math.Clamp(v8, 0f, 8f);
		}
		if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加") + "##actor_animation_add"))
		{
			controller.AddActorAnimationKeyframeAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("重置##base_animation", "Reset##base_animation", "リセット##base_animation"))) controller.ResetManualActorAnimation();
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("播放动画", "Play Animation", "アニメーション再生"))) controller.PlayManualActorAnimationLoop();
        if(controller.AnimationScrubWarning.Length>0)ImGui.TextWrapped(controller.AnimationScrubWarning);
		if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("默认循环播放当前角色的动画；点击重置结束。","Loop this actor's animation until Reset is pressed."));
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖事件", "Overwrite Event", "イベントを上書き")))
		{
			controller.OverwriteActorAnimationKeyframeAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (window.Button(UiText.T("删除事件", "Delete Event", "イベントを削除"), controller.ActorAnimationState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedActorAnimationKeyframe();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
	}

	private void DrawActorLipEditor()
	{
		SetActorFoldDefault(false);
		if (!UiLayout.Header(UiText.T("口型关键帧", "Lip Keyframes", "口パクのキー"), workspaceToolsSeparated ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen)) return;
		ActorLipKeyframe manualActorLipFrame = controller.ManualActorLipFrame;
		float v9 = controller.ActorLipState.CurrentTime;
		if (ImGui.DragFloat(UiText.T("口型时间", "Lip Time"), ref v9, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
		{
			controller.SetActorLipCurrentTime(v9, trigger: false);
		}
		DrawLipPresetSelector(manualActorLipFrame);
		float v10 = manualActorLipFrame.Speed;
		if (ImGui.DragFloat(UiText.T("口型速度", "Lip Speed"), ref v10, 0.01f, 0.01f, 10f, "%.2f"))
		{
			manualActorLipFrame.Speed = Math.Max(0.01f, v10);
		}
		ImGui.TextDisabled((ActorLipPresets.ResolveActionTimelineId(manualActorLipFrame.Preset, manualActorLipFrame.ActionTimelineId) == 0 && manualActorLipFrame.Preset != "None") ? UiText.T("该口型预设尚未映射到底层 ActionTimeline，会保存但暂不硬触发。", "This lip preset is not mapped to an ActionTimeline yet; it is saved but not force-triggered.") : (UiText.T("口型预设", "Lip Preset") + ": " + manualActorLipFrame.Preset));
		if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加") + "##actor_lip_add"))
		{
			controller.AddActorLipKeyframeAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("读取口型", "Read Lip")))
		{
			controller.ReadCurrentActorLipToManual();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("触发口型", "Trigger Lip")))
		{
			controller.ApplyManualActorLip();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖口型", "Overwrite Lip")))
		{
			controller.OverwriteActorLipKeyframeAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (window.Button(UiText.T("删除口型", "Delete Lip"), controller.ActorLipState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedActorLipKeyframe();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
	}

	private void DrawGposePoseEditors()
	{
		SetActorFoldDefault(false);
		if (!UiLayout.Header(UiText.T("上身 / 头部 / 眼神参数", "Torso / Head / Gaze Parameters", "上半身・頭・視線の設定"), workspaceToolsSeparated ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen)) return;
		if (!controller.IsGPosing)
		{
			ImGui.TextDisabled(UiText.T("普通场景使用相同的头部、上身和眼神参数，可实时控制、录制和回放。", "The same head, torso and gaze parameters can be controlled, recorded and played in normal scenes."));
		}
		ImGui.TextWrapped(controller.ActorGazeStatus);
		bool gazeReadable = controller.TryReadLiveGaze(out var liveGaze);
        bool clickGaze = UiLayout.Current.ClickModelToGaze;
        if (ImGui.Checkbox(UiText.T("点击 Brio 模型设为注视目标", "Click Brio Model to Look At",
            "Brio モデルをクリックして注視") + "###aaa_click_model_to_gaze", ref clickGaze))
            UiLayout.Current.ClickModelToGaze = clickGaze;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("选中要控制视线的演员，再单击另一名 AAA 生成的角色。", "Select the actor looking, then click another spawned actor."));
        int gazeSlot=gazeReadable?controller.GetLiveGazeTargetSlot(liveGaze):0;
        string gazeLabel=gazeSlot>0?$"{gazeSlot} | {controller.ActorWorkspaceEntries[gazeSlot-1].DisplayName}":UiText.T("无目标", "No Target", "ターゲットなし");
        if(ImGui.BeginCombo(UiText.T("注视目标", "Look At Actor"),gazeLabel))
        {
            if(ImGui.Selectable(UiText.T("无目标", "No Target", "ターゲットなし"),gazeSlot==0))controller.ReleaseLiveGaze();
            for(int i=0;i<controller.ActorWorkspaceEntries.Count;i++)
            {
                var target=controller.ActorWorkspaceEntries[i];
                if(target.Id==controller.SelectedActorWorkspaceEntry?.Id)continue;
                if(ImGui.Selectable($"{i+1} | {target.DisplayName}##gaze_target_{target.Id}",gazeSlot==i+1))controller.FollowActorGazeTarget(i+1);
            }
            ImGui.EndCombo();
        }
		if (!workspaceToolsSeparated)
		{
			if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##gaze_reset")) controller.ReleaseLiveGaze();
			ImGui.SameLine();
		}
		ImGui.BeginDisabled(!gazeReadable);
		if (ImGui.Button((workspaceToolsSeparated ? UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加") : UiText.T("记录关键帧", "Record Keyframe")) + "##gaze_record")) controller.AddLiveGazeKeyframes(liveGaze);
		ImGui.EndDisabled();
		if (workspaceToolsSeparated)
		{
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##gaze_reset")) controller.ReleaseLiveGaze();
		}
		ImGui.BeginDisabled(controller.IsActorRecording || controller.IsActorAnimationRecording || controller.IsActorWorkspaceRecording);
		bool syncEyelids = controller.SyncEyelidsWithGaze;
		if (ImGui.Checkbox(UiText.T("同步记录眼睑", "Record Eyelids Together"), ref syncEyelids)) controller.SyncEyelidsWithGaze = syncEyelids;
		ImGui.EndDisabled();
		{
			bool poseBlocked = controller.IsActorGazePoseBlocked;
			if (!gazeReadable) ImGui.TextDisabled("等待角色原生注视参数；控件保留。");
			if (poseBlocked) ImGui.TextDisabled(UiText.T("Ktisis 姿态模式中可读取和记录参数，退出姿态模式后可控制注视。", "Parameters can be read and captured while Ktisis is posing; exit pose mode to control gaze."));
			ImGui.BeginDisabled(poseBlocked || !gazeReadable);
			ImGui.Checkbox(UiText.T("联动上身 / 头部 / 眼神", "Link torso / head / eyes"), ref linkedGaze);
			if (linkedGaze)
			{
				bool enabled = (liveGaze.ControlledChannels & 7u) == 7u;
				Vector3 target = liveGaze.TorsoTarget;
				bool changed = ImGui.Checkbox(UiText.T("合并注视", "Linked gaze"), ref enabled);
				if (changed && enabled) controller.TryGetDefaultGazeTarget(out target);
				ImGui.SameLine(); ImGui.BeginDisabled(!enabled || liveGaze.TorsoFollowCamera);
				changed |= linkedGazeInput.DrawPosition("ktisis_linked", ref target); ImGui.EndDisabled();
				if (changed) { SetLinkedGaze(liveGaze, enabled, target, false); controller.TryApplyLiveGaze(liveGaze); }
				ImGui.SameLine();
				if (ImGui.Button((liveGaze.TorsoFollowCamera ? "停止跟随" : "跟随相机") + "##linked_follow"))
				{ SetLinkedGaze(liveGaze, true, target, !liveGaze.TorsoFollowCamera); controller.TryApplyLiveGaze(liveGaze); }
			}
			else
			{
			bool torso = (liveGaze.ControlledChannels & 1u) != 0; Vector3 torsoTarget = liveGaze.TorsoTarget;
			bool torsoChanged = ImGui.Checkbox("上身##ktisis_live", ref torso);
			if (torsoChanged && torso) controller.TryGetDefaultGazeTarget(out torsoTarget);
			ImGui.SameLine(); ImGui.BeginDisabled(!torso || liveGaze.TorsoFollowCamera); torsoChanged |= torsoGazeInput.DrawPosition("ktisis_torso", ref torsoTarget); ImGui.EndDisabled();
			if (torsoChanged) { liveGaze.TorsoEnabled = torso; liveGaze.TorsoTarget = torsoTarget; liveGaze.TorsoNativeMode = torso ? 3u : 0u; liveGaze.TorsoNativeTargetId = 0; liveGaze.TorsoFollowCamera = false; liveGaze.Channels = 1u; controller.TryApplyLiveGaze(liveGaze); }
			ImGui.SameLine(); if (ImGui.Button((liveGaze.TorsoFollowCamera ? "停止跟随" : "跟随相机") + "##torso_follow")) { liveGaze.TorsoFollowCamera = !liveGaze.TorsoFollowCamera; liveGaze.TorsoEnabled = true; liveGaze.TorsoNativeMode = 3; liveGaze.Channels = 1u; controller.TryApplyLiveGaze(liveGaze); }
			bool head = (liveGaze.ControlledChannels & 2u) != 0; Vector3 headTarget = liveGaze.HeadTarget;
			bool headChanged = ImGui.Checkbox("头部##ktisis_live", ref head);
			if (headChanged && head) controller.TryGetDefaultGazeTarget(out headTarget);
			ImGui.SameLine(); ImGui.BeginDisabled(!head || liveGaze.HeadFollowCamera); headChanged |= headGazeInput.DrawPosition("ktisis_head", ref headTarget); ImGui.EndDisabled();
			if (headChanged) { liveGaze.HeadEnabled = head; liveGaze.HeadTarget = headTarget; liveGaze.HeadNativeMode = head ? 3u : 0u; liveGaze.HeadNativeTargetId = 0; liveGaze.HeadFollowCamera = false; liveGaze.Channels = 2u; controller.TryApplyLiveGaze(liveGaze); }
			ImGui.SameLine(); if (ImGui.Button((liveGaze.HeadFollowCamera ? "停止跟随" : "跟随相机") + "##head_follow")) { liveGaze.HeadFollowCamera = !liveGaze.HeadFollowCamera; liveGaze.HeadEnabled = true; liveGaze.HeadNativeMode = 3; liveGaze.Channels = 2u; controller.TryApplyLiveGaze(liveGaze); }
			bool eyes = (liveGaze.ControlledChannels & 4u) != 0; Vector3 eyesTarget = liveGaze.EyesTarget;
			bool eyesChanged = ImGui.Checkbox("眼神##ktisis_live", ref eyes);
			if (eyesChanged && eyes) controller.TryGetDefaultGazeTarget(out eyesTarget);
			ImGui.SameLine(); ImGui.BeginDisabled(!eyes || liveGaze.EyesFollowCamera); eyesChanged |= eyesGazeInput.DrawPosition("ktisis_eyes", ref eyesTarget); ImGui.EndDisabled();
			if (eyesChanged) { liveGaze.EyesEnabled = eyes; liveGaze.EyesTarget = eyesTarget; liveGaze.EyesNativeMode = eyes ? 3u : 0u; liveGaze.EyesNativeTargetId = 0; liveGaze.EyesFollowCamera = false; liveGaze.Channels = 4u; controller.TryApplyLiveGaze(liveGaze); }
			ImGui.SameLine(); if (ImGui.Button((liveGaze.EyesFollowCamera ? "停止跟随" : "跟随相机") + "##eyes_follow")) { liveGaze.EyesFollowCamera = !liveGaze.EyesFollowCamera; liveGaze.EyesEnabled = true; liveGaze.EyesNativeMode = 3; liveGaze.Channels = 4u; controller.TryApplyLiveGaze(liveGaze); }
 			}
			ImGui.EndDisabled();
		}
		ActorGazeKeyframe manualActorGazeFrame = controller.ManualActorGazeFrame;
		float v = controller.ActorGazeState.CurrentTime;
		if (ImGui.DragFloat(UiText.T("注视时间", "Gaze Time"), ref v, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
		{
			controller.SetActorGazeCurrentTime(v, preview: true);
		}
		if (controller.ActorGazeState.SelectedKeyframeId != null && UiLayout.Header(UiText.T("编辑选中的参数关键帧", "Edit Selected Parameter Keyframe")))
		{
			DrawGazeModeRadio(ActorGazeEditMode.Torso, UiText.T("上身", "Torso", "上半身"));
			ImGui.SameLine();
			DrawGazeModeRadio(ActorGazeEditMode.Head, UiText.T("头部", "Head", "頭"));
			ImGui.SameLine();
			DrawGazeModeRadio(ActorGazeEditMode.HeadAndTorso, UiText.T("头部 + 上身", "Head + Torso", "頭・上半身"));
			ImGui.SameLine();
			DrawGazeModeRadio(ActorGazeEditMode.Eyes, UiText.T("眼神", "Eyes", "視線"));
			bool v2 = manualActorGazeFrame.Enabled;
			if (ImGui.Checkbox(UiText.T("启用该通道", "Enable Channel"), ref v2))
			{
				manualActorGazeFrame.Enabled = v2;
				controller.ApplyManualActorGaze();
			}
			Vector3 v3 = manualActorGazeFrame.Target;
			if (ImGui.DragFloat3(UiText.T("世界目标点", "World Target"), ref v3, 0.01f))
			{
				manualActorGazeFrame.Target = v3;
				manualActorGazeFrame.NativeMode = 3; manualActorGazeFrame.NativeTargetId = 0;
				controller.ApplyManualActorGaze();
			}
			if (ImGui.Button(UiText.T("目标设为当前相机", "Target Current Camera")))
			{
				manualActorGazeFrame.Target = controller.ManualCameraFrame.Position;
				controller.ApplyManualActorGaze();
			}
			ImGui.SameLine();
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("线性", "Linear", "リニア"), "gpose_pose_smooth"), manualActorGazeFrame.Interpolation == KeyframeInterpolationMode.Smooth))
			{
				manualActorGazeFrame.Interpolation = KeyframeInterpolationMode.Smooth;
				controller.ApplyManualActorGaze();
			}
			ImGui.SameLine();
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("瞬切", "Cut", "カット"), "gpose_pose_cut"), manualActorGazeFrame.Interpolation == KeyframeInterpolationMode.Cut))
			{
				manualActorGazeFrame.Interpolation = KeyframeInterpolationMode.Cut;
				controller.ApplyManualActorGaze();
			}
			float v4 = controller.ActorAnimationTimeline.EyeLeadSeconds;
			if (ImGui.DragFloat(UiText.T("注视提前量", "Gaze Lead"), ref v4, 0.01f, 0f, 1f, "%.2fs"))
			{
				controller.ActorAnimationTimeline.EyeLeadSeconds = Math.Clamp(v4, 0f, 1f);
			}
			if (ImGui.Button(UiText.T("读取当前参数", "Read Current Parameters")))
			{
				controller.ReadCurrentActorGazeToManual();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("预览参数", "Preview Parameters"), true))
			{
				controller.ApplyManualActorGaze();
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("添加参数关键帧", "Add Parameter Keyframe")))
			{
				controller.AddActorGazeKeyframeAtCurrentTime();
				controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
			}
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("覆盖参数关键帧", "Overwrite Parameter Keyframe")))
			{
				controller.OverwriteActorGazeKeyframeAtCurrentTime();
				controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
			}
			ImGui.SameLine();
			if (window.Button(UiText.T("删除参数关键帧", "Delete Parameter Keyframe"), controller.ActorGazeState.SelectedKeyframeId != null))
			{
				controller.DeleteSelectedActorGazeKeyframe();
				controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
			}
		}
	}

	private void DrawNativeEyeEditor()
	{
		SetActorFoldDefault(false);
		if (!UiLayout.Header(UiText.T("眼睑开闭", "Eyelid Opening", "まぶたの開き"), workspaceToolsSeparated ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen)) return;
		ImGui.TextDisabled(UiText.T("原生眼开度按 AAA 演员分别读取与播放。", "Native eye opening is read and played per AAA actor."));
		bool eyeReadable = controller.ReadNativeEye();
		ImGui.TextWrapped(controller.NativeEyeStatus);
		ImGui.BeginDisabled(!eyeReadable);
		var nativeEye = controller.ManualNativeEye;
		float tracking = nativeEye.TrackingIntensity ?? (nativeEye.Tracking ? 1f : 0f);
		if (ImGui.SliderFloat(UiText.T("眼睑跟踪强度", "Eyelid Tracking Intensity"), ref tracking, 0, 100, "%.0f")) { nativeEye.TrackingIntensity = tracking; nativeEye.Tracking = tracking > 0f; controller.ApplyNativeEye(); }
		bool manualOpening = nativeEye.ManualOpening;
		if (ImGui.Checkbox(UiText.T("调整眼睛开闭程度", "Manual Eye Opening"), ref manualOpening)) { nativeEye.ManualOpening = manualOpening; controller.ApplyNativeEye(); }
		float leftOpening = nativeEye.LeftOpening;
		if (ImGui.SliderFloat(UiText.T("左眼开度", "Left Eye Opening"), ref leftOpening, 0, 100, "%.0f")) { nativeEye.LeftOpening = leftOpening; nativeEye.ManualOpening = true; controller.ApplyNativeEye(); }
		float rightOpening = nativeEye.RightOpening;
		if (ImGui.SliderFloat(UiText.T("右眼开度", "Right Eye Opening"), ref rightOpening, 0, 100, "%.0f")) { nativeEye.RightOpening = rightOpening; nativeEye.ManualOpening = true; controller.ApplyNativeEye(); }
		if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加") + "##eyelid_add")) controller.AddNativeEyeKeyframe();
		ImGui.SameLine();
		if (workspaceToolsSeparated)
		{
			if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##eyelid_reset")) controller.ResetNativeEyeTracking();
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("读取当前眼开度", "Read Current Eye Opening"))) controller.ReadNativeEye();
		}
		else
		{
			if (ImGui.Button(UiText.T("读取当前眼开度", "Read Current Eye Opening"))) controller.ReadNativeEye();
			ImGui.SameLine();
			if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##eyelid_reset")) controller.ResetNativeEyeTracking();
		}
		ImGui.EndDisabled();
		ImGui.Separator();
		float eyeTime = controller.NativeEyeState.CurrentTime;
		if (ImGui.DragFloat(UiText.T("眼开度时间", "Eye Opening Time"), ref eyeTime, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
			controller.SetNativeEyeCurrentTime(eyeTime, preview: true);

	}

	private static void SetLinkedGaze(ActorGazePose pose, bool enabled, Vector3 target, bool followCamera)
	{
		pose.Channels = 7;
		pose.TorsoEnabled = pose.HeadEnabled = pose.EyesEnabled = enabled;
		pose.TorsoTarget = pose.HeadTarget = pose.EyesTarget = target;
		pose.TorsoNativeMode = pose.HeadNativeMode = pose.EyesNativeMode = enabled ? 3u : 0u;
		pose.TorsoNativeTargetId = pose.HeadNativeTargetId = pose.EyesNativeTargetId = 0;
		pose.TorsoFollowCamera = pose.HeadFollowCamera = pose.EyesFollowCamera = enabled && followCamera;
	}

	private void DrawGazeModeRadio(ActorGazeEditMode mode, string label)
	{
		if (ImGui.RadioButton(UiText.Hidden(label, "gaze_mode_" + mode), controller.ActorGazeEditMode == mode))
		{
			controller.ActorGazeEditMode = mode;
			controller.ApplyManualActorGaze();
		}
	}
	private static Vector3 RootRotationToEulerDegrees(Quaternion q)
	{
		if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) || q.LengthSquared() < 0.000001f) return Vector3.Zero;
		q = Quaternion.Normalize(q);
		float pitch = MathF.Asin(Math.Clamp(2f * (q.W * q.X - q.Y * q.Z), -1f, 1f));
		float yaw = MathF.Atan2(2f * (q.W * q.Y + q.X * q.Z), 1f - 2f * (q.X * q.X + q.Y * q.Y));
		float roll = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.X * q.X + q.Z * q.Z));
		return new Vector3(pitch, yaw, roll) * (180f / MathF.PI);
	}

	private static bool DrawQuaternionEditor(string label, ref Quaternion value)
	{
		Vector4 v = new Vector4(value.X, value.Y, value.Z, value.W);
		if (!ImGui.DragFloat4(label, ref v, 0.001f, -1f, 1f, "%.4f"))
		{
			return false;
		}
		Quaternion value2 = new Quaternion(v.X, v.Y, v.Z, v.W);
		value = ((value2.LengthSquared() > 1E-06f) ? Quaternion.Normalize(value2) : Quaternion.Identity);
		return true;
	}

	private void DrawLipPresetSelector(ActorLipKeyframe lip)
	{
		string text = ActorLipPresets.NormalizeName(lip.Preset);
		if (!ImGui.BeginCombo(UiText.T("口型预设", "Lip Preset"), text))
		{
			return;
		}
		foreach (ActorLipPreset item in ActorLipPresets.All)
		{
			bool flag = string.Equals(text, item.Name, StringComparison.Ordinal);
			if (ImGui.Selectable((item.ActionTimelineId == 0 && item.Name != "None") ? (item.Name + " *") : item.Name, flag))
			{
				controller.SetManualActorLipPreset(item.Name);
			}
			if (flag)
			{
				ImGui.SetItemDefaultFocus();
			}
		}
		ImGui.EndCombo();
	}

	private void DrawAnimationSlotSelector(ActorAnimationKeyframe anim)
	{
		string text = UiText.T(ActorAnimationSlots.ShortLabelCn(anim.Slot), ActorAnimationSlots.ShortLabelEn(anim.Slot), ActorAnimationSlots.ShortLabelJp(anim.Slot));
		if (!ImGui.BeginCombo(UiText.T("动画分区 / 槽位", "Animation Partition / Slot", "アニメーションスロット"), text))
		{
			return;
		}
		foreach (uint visibleAnimationSlot in GetVisibleAnimationSlots(anim.Slot))
		{
			bool flag = anim.Slot == visibleAnimationSlot;
			if (ImGui.Selectable(UiText.T(ActorAnimationSlots.ShortLabelCn(visibleAnimationSlot), ActorAnimationSlots.ShortLabelEn(visibleAnimationSlot), ActorAnimationSlots.ShortLabelJp(visibleAnimationSlot)), flag))
			{
				anim.Slot = visibleAnimationSlot;
			}
			if (flag)
			{
				ImGui.SetItemDefaultFocus();
			}
		}
		ImGui.EndCombo();
	}

	private List<uint> GetVisibleAnimationSlots(uint currentSlot)
	{
		return (from slot in ActorAnimationSlots.DefaultVisiblePartitions.Append(currentSlot).Concat(from key in controller.ActorAnimationTimeline.Keyframes
				where key.Slot != 0 && key.Slot != 7 && key.ActionTimelineId != 0
				select key.Slot).Distinct()
			orderby slot
			select slot).ToList();
	}

	private void DrawGposeDofEditor(bool compact)
	{
		ImGui.SetNextItemOpen(isOpen: !compact && workspaceToolsSeparated, ImGuiCond.Appearing);
		if (UiLayout.Header(UiText.T("景深 / 对焦轨道", "Depth of Field / Focus Track"), !compact && workspaceToolsSeparated ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
		{
			int frame = ImGui.GetFrameCount();
			if (cameraDofReadFrame != frame)
			{
				cameraDofReadFrame = frame;
				cameraDofReadable = controller.ReadCurrentCameraDofToManual();
			}
			ImGui.TextWrapped(controller.CameraDofStatus);
			if (!controller.IsGposeDofAvailable)
			{
				ImGui.TextDisabled(UiText.T("当前场景的景深管理器尚未就绪；可用时支持普通场景与 GPose，停止后恢复原值。", "The scene depth-of-field manager is unavailable. World scenes and GPose are supported when available; stop restores the original values."));
			}
			CameraDofKeyframe manualCameraDofFrame = controller.ManualCameraDofFrame;
			float v = controller.CameraDofState.CurrentTime;
			if (ImGui.DragFloat(UiText.T("景深时间", "DoF Time"), ref v, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
			{
				controller.SetCameraDofCurrentTime(v, preview: true);
			}
			ImGui.BeginDisabled(!cameraDofReadable);
			bool v2 = manualCameraDofFrame.Enabled;
			if (ImGui.Checkbox(UiText.T("启用景深", "Enable Depth of Field"), ref v2))
			{
				manualCameraDofFrame.Enabled = v2;
				controller.ApplyManualCameraDof();
			}
			if (!compact) ImGui.SameLine();
			float v3 = manualCameraDofFrame.FocusDistance;
			if (ImGui.DragFloat(UiText.T("焦点距离", "Focus Distance", "焦点距離"), ref v3, 0.05f, 0f, 1000f, "%.2f"))
			{
				manualCameraDofFrame.FocusDistance = Math.Clamp(v3, 0f, 1000f);
				// GPose ignores a manually entered focal distance while autofocus is active.
				manualCameraDofFrame.ManualFocus = true;
				// The 7.58 source pipeline uses a positive focus override separately
				// from the manual DoF flag; otherwise it replaces this value.
				manualCameraDofFrame.FocusDistanceOverride = manualCameraDofFrame.FocusDistance > 0f;
				controller.ApplyManualCameraDof();
			}
			bool manualFocus = manualCameraDofFrame.ManualFocus ?? false;
			if (ImGui.Checkbox(UiText.T("手动对焦", "Manual Focus"), ref manualFocus))
			{
				manualCameraDofFrame.ManualFocus = manualFocus;
				// Return control to autofocus when leaving manual mode. A previous
				// manual distance also enabled the separate native override flag.
				if (!manualFocus) manualCameraDofFrame.FocusDistanceOverride = false;
				controller.ApplyManualCameraDof();
			}
			float aperture = manualCameraDofFrame.FNumber ?? 0.7f;
			if (ImGui.DragFloat(UiText.T("光圈 F 值", "Aperture F Number"), ref aperture, 0.01f, 0.01f, 128f, "%.2f"))
			{
				manualCameraDofFrame.FNumber = aperture;
				controller.ApplyManualCameraDof();
			}
			void DrawNativeDofFloat(string label, float? current, Action<float> assign)
			{
				if (!current.HasValue) { ImGui.TextDisabled(label + ": —"); return; }
				float value = current.Value;
				if (ImGui.DragFloat(label, ref value, .01f, 0f, 0f, "%.4f")) { assign(value); controller.ApplyManualCameraDof(); }
			}
			DrawNativeDofFloat(UiText.T("景深效果遮罩率", "DoF Effect Mask Rate"), manualCameraDofFrame.EffectMaskRate, value => manualCameraDofFrame.EffectMaskRate = value);
			if (UiLayout.Tree(UiText.T("景深原生参数", "Native DoF Parameters")))
			{
				bool updated = manualCameraDofFrame.UpdatedRendering ?? false;
				if (ImGui.Checkbox(UiText.T("启用更新景深", "Updated DoF"), ref updated)) { manualCameraDofFrame.UpdatedRendering = updated; controller.ApplyManualCameraDof(); }
				bool focusOverride = manualCameraDofFrame.FocusDistanceOverride ?? false;
				if (ImGui.Checkbox(UiText.T("覆盖焦点距离", "Override Focus Distance"), ref focusOverride)) { manualCameraDofFrame.FocusDistanceOverride = focusOverride; controller.ApplyManualCameraDof(); }
				DrawNativeDofFloat(UiText.T("近景焦距", "Near Focus Distance"), manualCameraDofFrame.NearFocusDistance, value => manualCameraDofFrame.NearFocusDistance = value);
				DrawNativeDofFloat(UiText.T("远景焦距", "Far Focus Distance"), manualCameraDofFrame.FarFocusDistance, value => manualCameraDofFrame.FarFocusDistance = value);
				DrawNativeDofFloat(UiText.T("远景模糊距离", "Far Blur Distance"), manualCameraDofFrame.FarBlurDistance, value => manualCameraDofFrame.FarBlurDistance = value);
				DrawNativeDofFloat(UiText.T("近景模糊率", "Near Blur Rate"), manualCameraDofFrame.NearBlurRate, value => manualCameraDofFrame.NearBlurRate = value);
				DrawNativeDofFloat(UiText.T("远景模糊率", "Far Blur Rate"), manualCameraDofFrame.FarBlurRate, value => manualCameraDofFrame.FarBlurRate = value);
				ImGui.TreePop();
			}
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("平滑", "Smooth", "スムーズ"), "dof_smooth"), manualCameraDofFrame.Interpolation == KeyframeInterpolationMode.Smooth))
			{
				manualCameraDofFrame.Interpolation = KeyframeInterpolationMode.Smooth;
			}
			if (!compact) ImGui.SameLine();
			if (ImGui.RadioButton(UiText.Hidden(UiText.T("切换", "Cut", "カット"), "dof_cut"), manualCameraDofFrame.Interpolation == KeyframeInterpolationMode.Cut))
			{
				manualCameraDofFrame.Interpolation = KeyframeInterpolationMode.Cut;
			}
			if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加")))
            {
                controller.BeginTimelineEdit();
                controller.AddCameraDofKeyframeAtCurrentTime();
            }
            if (!compact) ImGui.SameLine();
            if (window.Button(UiText.T("重置", "Reset", "リセット"), controller.IsGposeDofAvailable))
                controller.ResetCameraDofToCurrentDefaults();
            if (!compact) ImGui.SameLine();
            if (window.Button(UiText.T("读取当前景深", "Read Current DoF"), controller.IsGposeDofAvailable))
                controller.ReadCurrentCameraDofToManual(refresh: true);
            if (!compact) ImGui.SameLine();
			if (ImGui.Button(UiText.T("覆盖当前时间", "Overwrite at Current Time")))
			{
				controller.OverwriteCameraDofKeyframeAtCurrentTime();
			}
			ImGui.EndDisabled();
			if (!compact) ImGui.SameLine();
			if (window.Button(UiText.T("删除景深关键帧", "Delete DoF Keyframe"), controller.CameraDofState.SelectedKeyframeId != null))
			{
				controller.DeleteSelectedCameraDofKeyframe();
			}
			if (!compact) ImGui.SameLine();
			if (window.Button(UiText.T("清空景深轨道", "Clear DoF Track"), controller.CameraTimeline.DofKeyframes.Count > 0))
			{
				controller.ClearCameraDofTrack();
			}
		}
	}

	private void DrawActorVfxEditor()
	{
		ImGui.Separator();
		SetActorFoldDefault(false);
		if (!UiLayout.Header(UiText.T("角色 VFX 事件", "Actor VFX Events")))
		{
			return;
		}
		ImGui.TextWrapped(controller.ActorVfxStatus);
		ImGui.TextDisabled(UiText.T("数字 ID 只用于整理和显示；实际播放必须填写游戏资源中的 .avfx 路径。", "The numeric ID is only a label; playback requires an in-game .avfx resource path."));
		ActorVfxEventKeyframe manualActorVfxFrame = controller.ManualActorVfxFrame;
		float v = controller.ActorVfxState.CurrentTime;
		if (ImGui.DragFloat(UiText.T("VFX 时间", "VFX Time"), ref v, 0.01f, 0f, Math.Max(9999f, controller.DirectorDuration), "%.3fs"))
		{
			controller.SetActorVfxCurrentTime(v);
		}
		int data = (int)manualActorVfxFrame.DisplayId;
		if (ImGui.InputInt(UiText.T("VFX 标签 ID", "VFX Label ID"), ref data))
		{
			manualActorVfxFrame.DisplayId = (uint)Math.Max(0, data);
		}
		string buf = manualActorVfxFrame.ResourcePath;
		if (ImGui.InputText(UiText.T("AVFX 资源路径", "AVFX Resource Path"), ref buf))
		{
			manualActorVfxFrame.ResourcePath = buf;
		}
		bool flag = manualActorVfxFrame.TargetMode == ActorVfxTargetMode.CurrentTarget;
		if (ImGui.RadioButton(UiText.T("绑定角色自身", "Bound Actor"), !flag))
		{
			manualActorVfxFrame.TargetMode = ActorVfxTargetMode.Self;
		}
		ImGui.SameLine();
		bool localMirror = controller.SelectedActorWorkspaceEntry?.UsesLocalPresentation == true;
		string targetLabel = localMirror ? UiText.T("角色到 AAA 目标", "Actor to AAA Target") :
			UiText.T("角色到当前目标", "Actor to Current Target");
		if (ImGui.RadioButton(targetLabel, flag))
		{
			manualActorVfxFrame.TargetMode = ActorVfxTargetMode.CurrentTarget;
		}
		if (window.Button(UiText.T("测试播放 VFX", "Test VFX"), !string.IsNullOrWhiteSpace(manualActorVfxFrame.ResourcePath)))
		{
			controller.PlayManualActorVfx();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("新建 VFX 事件", "New VFX Event")))
		{
			controller.PrepareNewActorVfxEvent();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("添加 VFX 事件", "Add VFX Event")))
		{
			controller.AddActorVfxEventAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("覆盖当前时间 VFX", "Overwrite VFX at Current Time")))
		{
			controller.OverwriteActorVfxEventAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.SameLine();
		if (window.Button(UiText.T("删除 VFX 事件", "Delete VFX Event"), controller.ActorVfxState.SelectedKeyframeId != null))
		{
			controller.DeleteSelectedActorVfxEvent();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
		}
		ImGui.Text(UiText.T($"VFX 事件数：{controller.ActorAnimationTimeline.VfxEvents.Count}", $"VFX Events: {controller.ActorAnimationTimeline.VfxEvents.Count}"));
		if (ImGui.BeginChild("actor_vfx_event_list", new Vector2(0f, 130f), border: true))
		{
			for (int i = 0; i < controller.ActorAnimationTimeline.VfxEvents.Count; i++)
			{
				ActorVfxEventKeyframe actorVfxEventKeyframe = controller.ActorAnimationTimeline.VfxEvents[i];
				bool selected = controller.ActorVfxState.SelectedKeyframeId == actorVfxEventKeyframe.Id;
				if (ImGui.Selectable(string.IsNullOrWhiteSpace(actorVfxEventKeyframe.ResourcePath) ? UiText.T($"{i + 1:000}  {actorVfxEventKeyframe.Time:0.000}s  <未填写 AVFX>", $"{i + 1:000}  {actorVfxEventKeyframe.Time:0.000}s  <empty AVFX>") : $"{i + 1:000}  {actorVfxEventKeyframe.Time:0.000}s  #{actorVfxEventKeyframe.DisplayId}  {actorVfxEventKeyframe.ResourcePath}", selected))
				{
					controller.SelectActorVfxKeyframe(i, preview: false);
				}
			}
		}
		ImGui.EndChild();
	}
}
