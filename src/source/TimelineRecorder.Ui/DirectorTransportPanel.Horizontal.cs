using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTransportPanel
{
	internal bool IsFullscreenLayout { get; private set; }
	private float rowRight;
	private bool rowHasItem;
	private string? pendingSceneImportPath;
	private bool openSceneImportOptions;
	private string sceneImportError = string.Empty;
	private SceneProjectSections sceneImportSections;

	public void DrawProjectControls(bool inline = false, string? supportSurface = null)
	{
		if (inline) ImGui.SameLine();
		if (ImGui.Button(UiText.T("保存场景工程", "Save Scene Project", "シーンを保存")))
			window.OpenSaveFile(UiText.T("保存 AAA 场景工程", "Save AAA Scene Project", "AAAシーンを保存"), ".gaaa", controller.SceneProjectPath, path => { controller.SceneProjectPath = path; controller.SaveSceneProject(); });
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("导入场景工程", "Import Scene Project", "シーンを読み込む")))
			window.OpenLoadFile(UiText.T("导入 AAA 场景工程", "Import AAA Scene Project", "AAAシーンを読み込む"), ".gaaa", controller.SceneProjectPath, path =>
			{
				pendingSceneImportPath = path;
				sceneImportError = string.Empty;
				sceneImportSections = SceneProjectSections.All;
				openSceneImportOptions = true;
			});
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("按演员列表顺序导入，1号位为主角。", "Import by actor-list order; slot 1 is the protagonist."));
		ImGui.SameLine();
		if (ImGui.Button(UiText.T("导入 .chara", "Import .chara", ".charaを読み込む")))
			OpenCharacterImport(controller.SelectedActorWorkspaceEntry?.Id);
		ImGui.SameLine();
		if(ImGui.Button(UiText.T("保留界面配置","Keep UI Layout", "レイアウトを保存")))UiLayout.Save();
		if(ImGui.IsItemHovered())ImGui.SetTooltip(string.IsNullOrEmpty(UiLayout.Status)?UiText.T("保存当前面板尺寸、位置、折叠和轨道视图，下次启动恢复。","Save panel sizes, positions, folds and track view for the next session."):UiLayout.Status);
		if (supportSurface != null)
		{
			ImGui.SameLine();
			window.DrawSupportButtons(supportSurface);
		}
		if (!string.IsNullOrWhiteSpace(controller.SceneProjectStatusCn))
		{
			ImGui.SameLine(); ImGui.TextDisabled(UiText.T("工程状态", "Project Status", "プロジェクトの状態"));
			if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T(controller.SceneProjectStatusCn, controller.SceneProjectStatusEn));
		}
		DrawSceneImportOptions();
	}

	private void DrawSceneImportOptions()
	{
		string popup = UiText.T("选择导入内容", "Choose What to Import", "読み込む項目を選択") + "###scene_import_options";
		if (openSceneImportOptions)
		{
			openSceneImportOptions = false;
			ImGui.OpenPopup(popup);
		}
		if (!ImGui.BeginPopupModal(popup, ImGuiWindowFlags.AlwaysAutoResize)) return;
		if (pendingSceneImportPath is { } path)
		{
			ImGui.TextUnformatted(System.IO.Path.GetFileName(path));
			Toggle(SceneProjectSections.Camera, UiText.T("相机轨道", "Camera Tracks", "カメラトラック"));
			Toggle(SceneProjectSections.Actors, UiText.T("角色、外观与角色轨道", "Actors, Appearance and Tracks", "キャラクター・外見・トラック"));
			Toggle(SceneProjectSections.World, UiText.T("天气与时间", "Weather and Time", "天候と時刻"));
			Toggle(SceneProjectSections.Objects, UiText.T("世界物体", "World Objects", "ワールドオブジェクト"));
			Toggle(SceneProjectSections.Effects, "VFX");
			Toggle(SceneProjectSections.Lights, UiText.T("灯光", "Lighting", "照明"));
			Toggle(SceneProjectSections.Audio, UiText.T("参考音频", "Reference Audio", "参照音声"));
			Toggle(SceneProjectSections.Director, UiText.T("导演设置", "Director Settings", "ディレクター設定"));
			if (sceneImportError.Length > 0) ImGui.TextWrapped(sceneImportError);
			ImGui.BeginDisabled(sceneImportSections == SceneProjectSections.None);
			if (ImGui.Button(UiText.T("导入", "Import", "読み込む")))
			{
				try
				{
					controller.LoadSceneProject(path, sceneImportSections);
					pendingSceneImportPath = null;
					ImGui.CloseCurrentPopup();
				}
				catch (Exception error) { sceneImportError = error.Message; }
			}
			ImGui.EndDisabled();
			ImGui.SameLine();
		}
		if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル")))
		{
			pendingSceneImportPath = null;
			ImGui.CloseCurrentPopup();
		}
		ImGui.EndPopup();

		void Toggle(SceneProjectSections section, string label)
		{
			bool selected = sceneImportSections.HasFlag(section);
			if (ImGui.Checkbox(label, ref selected))
				sceneImportSections = selected ? sceneImportSections | section : sceneImportSections & ~section;
		}
	}

	public void DrawTimelineControls(bool fullscreen = false)
	{
		IsFullscreenLayout = fullscreen;
		BeginRow();
		bool hasContent = controller.DirectorDuration > 0 || controller.CameraTimeline.Keyframes.Count > 0
			|| controller.ActorTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(controller.ActorAnimationTimeline)
			|| controller.ActorWorkspaceEntries.Any(a => a.RootTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(a.AnimationTimeline));
		bool camera = controller.EnableExperimentalCameraHooks;
		if (RowCheckbox(UiText.T("运镜", "Camera Motion", "カメラワーク"), ref camera)) controller.EnableExperimentalCameraHooks = camera;
		if (RowButton(controller.IsDirectorPlaying ? UiText.T("播放中", "Playing", "再生中") : UiText.T("播放", "Play", "再生"), !controller.IsDirectorPlaying && (hasContent||controller.IsPlaybackPaused))) controller.PlayDirector();
		if (RowButton(UiText.T("暂停", "Pause", "一時停止"))) controller.PausePlayback();
		if (RowButton(UiText.T("重置动画", "Reset Animation", "アニメーションをリセット"))) controller.PausePlaybackAndResetAnimations();
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("重置角色动画，保留当前时间和自由相机。", "Reset actor animation while keeping the current playhead and FreeCam.", "現在時刻とフリーカメラを維持してアニメーションをリセットします。"));
		DrawReferenceAudioControls();
		if (RowButton(UiText.T("播放全部角色", "Play All Actors", "全キャラクターを再生"), !controller.IsActorWorkspacePlaying && controller.CanPlayActorWorkspace)) controller.PlayActorWorkspace();
		if (RowButton(UiText.T("播放选中角色", "Play Selected Actors", "選択したキャラクターを再生"), !controller.IsActorWorkspacePlaying && controller.SelectedActorWorkspaceEntries.Count > 0)) controller.PlaySelectedActorWorkspace();
		if (RowButton(controller.IsCameraRecording ? UiText.T("停止录相机", "Stop Camera Record", "カメラ記録を停止") : UiText.T("录制相机", "Record Camera", "カメラを記録")))
		{
			if (controller.IsCameraRecording) controller.StopCameraRecord(); else controller.StartCameraRecordFromDirectorCurrentTime();
		}
		if (RowButton(controller.IsActorWorkspaceRecording ? UiText.T("停止录角色", "Stop Actor Record") : UiText.T("录制全部角色", "Record All Actors", "全キャラクターを記録"), controller.IsActorWorkspaceRecording || controller.ActorWorkspaceEntries.Count > 0))
		{
			if (controller.IsActorWorkspaceRecording) controller.StopActorWorkspaceRecord(); else controller.StartActorWorkspaceRecord();
		}
		if (RowButton(UiText.T("录制选中角色", "Record Selected Actors", "選択したキャラクターを記録"), !controller.IsActorWorkspaceRecording && controller.SelectedActorWorkspaceEntries.Count > 0)) controller.StartSelectedActorWorkspaceRecord();
		if (RowButton(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加"),
			state.ActiveTimelineTrack != ActorBoneLanes.Rendered && (!fullscreen || !state.ActorTrackOverview))) AddKeyframeForActiveTrack();
		if (state.ActiveTimelineTrack == "environment" && ImGui.IsItemHovered())
			ImGui.SetTooltip(environmentKeyStatus ?? UiText.T("记录当前环境编辑器设置。", "Record the current Environment Editor settings."));
		if (RowButton(UiText.T("删除选中帧", "Delete Selected Keys", "選択したキーを削除"), state.SelectedTimelineKeys.Count > 0)) { controller.DeleteTimelineKeyframes(state.SelectedTimelineKeys); ClearSelection(); }
		if (RowHistoryIconButton("transport_undo", true, UiText.T("撤销", "Undo", "元に戻す"), controller.CanUndoTimelineEdit)) { controller.UndoTimelineEdit(); ClearSelection(); }
		if (RowHistoryIconButton("transport_redo", false, UiText.T("重做", "Redo", "やり直す"), controller.CanRedoTimelineEdit)) { controller.RedoTimelineEdit(); ClearSelection(); }
		DrawGridControl();
		bool loop = controller.LoopDirectorPlayback;
		if (RowCheckbox(UiText.T("整体循环", "Loop All", "全体をループ"), ref loop)) controller.LoopDirectorPlayback = loop;
		bool resetAtEnd = controller.ResetAnimationOnDirectorEnd;
		if (RowCheckbox(UiText.T("结束时重置动画", "Reset Animation at End"), ref resetAtEnd))
			controller.ResetAnimationOnDirectorEnd = resetAtEnd;
		bool settings = state.ShowTimelineSettings;
		if (RowCheckbox(UiText.T("轨道设置", "Track Settings", "トラック設定"), ref settings)) state.ShowTimelineSettings = settings;
		if (fullscreen)
		{
			if (RowButton(UiText.T("清理当前轨道", "Clear Current Track", "現在のトラックを消去"), !state.ActorTrackOverview && controller.HasAnyTimelineKeyframes)) ClearCurrentTimelineTrack();
			if (RowButton(UiText.T("清空全部轨道", "Clear All Tracks", "全トラックを消去"), controller.HasNonWorldTimelineKeyframes || controller.ReferenceAudio != null)) { controller.ClearAllTimelineTracks(); ClearSelection(); }
			if (RowButton(UiText.T("自动排序", "Auto Order", "自動整列"))) state.RequestAutomaticTrackOrder = true;
		}

		DrawTimelineSeekRow(fullscreen);
		window.DrawCameraRecordingWarning();
	}

	public void DrawBoneTimelineControls()
	{
		IsFullscreenLayout = true;
		BeginRow();
		bool hasActor = controller.SelectedActorWorkspaceEntry != null;
		if (RowButton(UiText.T("播放场景", "Play Scene", "シーンを再生"), (controller.HasAnyTimelineKeyframes || controller.ReferenceAudioWaveform != null) && !controller.IsDirectorPlaying))
			controller.PlayDirector();
		if (RowButton(controller.IsNativeBoneRecording
				? UiText.T("停止原始骨骼录制", "Stop Raw Bone Record", "原始ボーン記録を停止")
				: UiText.T("录制原始骨骼", "Record Raw Bones", "原始ボーンを記録"),
			controller.IsNativeBoneRecording || controller.CanRecordNativeBoneTrack))
		{
			if (controller.IsNativeBoneRecording) controller.StopNativeBoneRecordNonBlocking();
			else controller.StartNativeBoneRecord();
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(UiText.T("逐帧记录当前所有有效骨骼的最终 P/R/S 参数。", "Capture the final P/R/S values of every valid bone each update."));
		if (RowButton(UiText.T("暂停", "Pause", "一時停止"))) controller.PausePlayback();
		if (RowButton(UiText.T("重置动画", "Reset Animation", "アニメーションをリセット"))) controller.PausePlaybackAndResetAnimations();
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("重置角色动画，保留当前时间和自由相机。", "Reset actor animation while keeping the current playhead and FreeCam.", "現在時刻とフリーカメラを維持してアニメーションをリセットします。"));
		DrawReferenceAudioControls();
		if (RowButton(UiText.T("记录身体套组", "Key Body Set"), hasActor) && controller.AddSelectedBonePoseKeys())
			state.ActiveTimelineTrack = ActorBoneLanes.Body;
		if (RowButton(UiText.T("记录面部套组", "Key Face Set"), hasActor) &&
			controller.AddSelectedFaceControlKeys(KeyframeInterpolationMode.Smooth))
			state.ActiveTimelineTrack = ActorBoneLanes.Face;
		if (RowButton(UiText.T("删除选中套组", "Delete Selected Sets"), state.SelectedTimelineKeys.Count > 0))
		{
			controller.DeleteTimelineKeyframes(state.SelectedTimelineKeys);
			ClearSelection();
		}
		bool hasPoseKeys = controller.ActorAnimationTimeline.BoneTracks.Any(track => track.Keyframes.Count > 0);
		if (RowButton(UiText.T("清理姿态关键帧", "Clear Pose Keys", "ポーズキーを消去"), hasActor && hasPoseKeys))
		{
			controller.ClearTimelineTrack(ActorBoneLanes.All, controller.SelectedActorWorkspaceEntry!.Id);
			ClearSelection();
		}
		if (RowHistoryIconButton("bone_undo", true, UiText.T("撤销", "Undo", "元に戻す"), controller.CanUndoTimelineEdit))
		{
			controller.UndoTimelineEdit();
			ClearSelection();
		}
		if (RowHistoryIconButton("bone_redo", false, UiText.T("重做", "Redo", "やり直す"), controller.CanRedoTimelineEdit))
		{
			controller.RedoTimelineEdit();
			ClearSelection();
		}
		DrawGridControl();
		DrawTimelineSeekRow(fullscreen: true);
	}

	private void DrawTimelineSeekRow(bool fullscreen)
	{
		if (!fullscreen) BeginRow();
		float duration = Math.Max(1f, controller.DirectorViewDuration);
		float time = Math.Clamp(controller.DirectorCurrentTime, 0, duration);
		float timeLabelWidth = ImGui.CalcTextSize(UiText.T("总时间", "Time", "時間")).X + ImGui.GetStyle().ItemInnerSpacing.X;
		float speedWidth = 70 + ImGui.CalcTextSize(UiText.T("播放速度", "Speed", "速度")).X + ImGui.GetStyle().ItemInnerSpacing.X;
		float reserved = timeLabelWidth + (fullscreen ? 0 : 84) + speedWidth + ImGui.GetStyle().ItemSpacing.X * 3 + 4;
		float remaining = fullscreen && rowHasItem ? rowRight - ImGui.GetItemRectMax().X - ImGui.GetStyle().ItemSpacing.X : ImGui.GetContentRegionAvail().X;
		if (fullscreen && remaining < reserved + 100f) { BeginRow(); remaining = ImGui.GetContentRegionAvail().X; }
		float seekWidth = Math.Max(100f, remaining - reserved);
		NextItem(seekWidth + timeLabelWidth); ImGui.SetNextItemWidth(seekWidth);
		if (ImGui.SliderFloat(UiText.T("总时间", "Time", "時間"), ref time, 0, duration, "%.3fs")) controller.SetDirectorCurrentTime(time <= .05f ? 0 : time, true);
		if (!fullscreen)
		{
			NextItem(84); ImGui.SetNextItemWidth(84); float exact = controller.DirectorCurrentTime;
			if (ImGui.InputFloat("##director_time_exact", ref exact, 0, 0, "%.3f")) controller.SetDirectorCurrentTime(Math.Clamp(exact, 0, duration), true);
		}
		NextItem(speedWidth); ImGui.SetNextItemWidth(70); float speed = controller.PlaybackSpeed;
		if (ImGui.InputFloat(UiText.T("播放速度", "Speed", "速度"), ref speed, 0, 0, "%.2fx")) controller.PlaybackSpeed = Math.Clamp(speed, .05f, 4f);
	}

	public void DrawPreviewPlaybackControls()
	{
		if (DirectorPlaybackIcons.Button("preview_from_start", DirectorPlaybackIcon.FromStart, UiText.T("从头播放", "Play From Start", "先頭から再生"), controller.HasAnyTimelineKeyframes))
		{ controller.SetDirectorCurrentTime(0, true); controller.PlayDirector(); }
		ImGui.SameLine(0, 4);
		if (DirectorPlaybackIcons.Button("preview_play", DirectorPlaybackIcon.Play, UiText.T("从当前时间播放", "Play From Current", "現在位置から再生"), !controller.IsDirectorPlaying && (controller.HasAnyTimelineKeyframes||controller.IsPlaybackPaused))) controller.PlayDirector();
		ImGui.SameLine(0, 4);
		if (DirectorPlaybackIcons.Button("preview_stop", DirectorPlaybackIcon.Stop,
			UiText.T("暂停播放并重置动画（保留自由相机）", "Pause and reset animation; keep FreeCam", "再生停止・アニメーションをリセット（フリーカメラは維持）"))) controller.PausePlaybackAndResetAnimations();
		ImGui.SameLine(0, 4);
		if (DirectorPlaybackIcons.Button("preview_record", DirectorPlaybackIcon.Record, controller.IsActorWorkspaceRecording ? UiText.T("停止录制", "Stop Recording", "記録を停止") : UiText.T("录制全部角色", "Record All Actors", "全キャラクターを記録"), controller.IsActorWorkspaceRecording || controller.ActorWorkspaceEntries.Count > 0, controller.IsActorWorkspaceRecording))
		{
			if (controller.IsActorWorkspaceRecording) controller.StopActorWorkspaceRecord();
			else window.TryUiAction(controller.StartActorWorkspaceRecord);
		}
	}
	internal void OpenCharacterImport(string? actorId)
	{
		string path = string.IsNullOrEmpty(controller.CharacterAppearancePath) ? System.IO.Path.Combine(controller.CharacterLibrary.DirectoryPath, "appearance.chara") : controller.CharacterAppearancePath;
		window.OpenLoadFile(UiText.T("导入角色外观", "Import Character Appearance"), ".chara", path, file =>
		{
			string? target = actorId ?? controller.SpawnVirtualActor()?.Id;
			if (target != null) controller.ImportCharacterAppearance(file, Brio.Game.Actor.Appearance.AppearanceImportOptions.All, target);
		});
	}
	private void DrawGridControl()
	{
		NextItem(90); ImGui.SetNextItemWidth(90);
		if (ImGui.BeginCombo("##timeline_grid", "GRID " + state.Grid.Label))
		{
			foreach (var choice in TimelineGrid.Choices)
			{
				string label = choice.Division<=0 ? UiText.T("OFF · 自由拖动", "OFF · Free")
					: UiText.T($"{choice.Label} 格 / 60秒 · {choice.Step():0.#####}秒 / 格", $"{choice.Label} cells / 60s · {choice.Step():0.#####}s / cell");
				if (ImGui.Selectable(label, choice == state.Grid)) state.Grid = choice;
			}
			ImGui.EndCombo();
		}
		if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("拖动接近网格时吸附；OFF 为自由拖动。","Snap while dragging near grid lines; OFF allows free movement."));
	}

	public void DrawTimelineSettings()
	{
		BeginRow();
		bool preserve = controller.CameraRecordPreserveDirectorOffset;
		if (RowCheckbox(UiText.T("保留相机时间偏移", "Keep Camera Time Offset"), ref preserve))
			controller.CameraRecordPreserveDirectorOffset = preserve;
		DrawTrackSpeed(UiText.T("镜头速度", "Camera Speed", "カメラ速度"), "timeline_camera_speed_value",
			controller.SyncPlaybackSpeedWithCamera, controller.CameraPlaybackSpeed,
			enabled => controller.SyncPlaybackSpeedWithCamera = enabled, speed => controller.CameraPlaybackSpeed = speed);
		DrawTrackSpeed(UiText.T("轨迹速度", "Root Speed", "ルート速度"), "timeline_root_speed_value",
			controller.SyncPlaybackSpeedWithActorRoot, controller.ActorRootPlaybackSpeed,
			enabled => controller.SyncPlaybackSpeedWithActorRoot = enabled, speed => controller.ActorRootPlaybackSpeed = speed);
		DrawTrackSpeed(UiText.T("动画速度", "Animation Speed", "アニメーション速度"), "timeline_animation_speed_value",
			controller.SyncPlaybackSpeedWithActorAnimation, controller.ActorAnimationPlaybackSpeed,
			enabled => controller.SyncPlaybackSpeedWithActorAnimation = enabled, speed => controller.ActorAnimationPlaybackSpeed = speed);

		string moveLabel = UiText.T("移动秒数", "Move Seconds");
		NextItem(150 + ImGui.CalcTextSize(moveLabel).X + ImGui.GetStyle().ItemInnerSpacing.X);
		ImGui.SetNextItemWidth(150);
		float delta = state.MoveSelectedKeyframesDelta;
		if (ImGui.DragFloat(moveLabel, ref delta, .01f, -9999, 9999, "%.3fs")) state.MoveSelectedKeyframesDelta = delta;
		if (RowButton(UiText.T("移动选中", "Move Selected"), state.SelectedTimelineKeys.Count > 0 && Math.Abs(delta) > .0001f))
		{
			controller.MoveTimelineKeyframes(state.SelectedTimelineKeys, delta);
			state.MoveSelectedKeyframesDelta = 0;
		}
	}

	private void DrawTrackSpeed(string label, string id, bool enabled, float speed, Action<bool> setEnabled, Action<float> setSpeed)
	{
		const float fieldWidth = 54, gap = 4;
		NextItem(ImGui.CalcTextSize(label).X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + gap + fieldWidth);
		if (ImGui.Checkbox(label, ref enabled)) setEnabled(enabled);
		ImGui.SameLine(0, gap);
		ImGui.SetNextItemWidth(fieldWidth);
		if (ImGui.InputFloat("##" + id, ref speed, 0, 0, "%.2f")) setSpeed(Math.Clamp(speed, .05f, 4f));
	}

	private void BeginRow() { rowRight = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X; rowHasItem = false; }
	private void NextItem(float width)
	{
		if (rowHasItem && ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= rowRight) ImGui.SameLine();
		rowHasItem = true;
	}
	private bool RowButton(string label, bool enabled = true)
	{
		NextItem(ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2);
		return window.Button(label, enabled);
	}
	private bool RowHistoryIconButton(string id, bool undo, string tooltip, bool enabled)
	{
		NextItem(28f);
		return DirectorTimelinePanel.HistoryIconButton(id, undo, tooltip, enabled);
	}
	private bool RowCheckbox(string label, ref bool value)
	{
		NextItem(ImGui.CalcTextSize(label).X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
		return ImGui.Checkbox(label, ref value);
	}
	private void ClearSelection() { state.ClearTimelineKeySelection(); controller.ClearTimelineKeySelection(); }
}
