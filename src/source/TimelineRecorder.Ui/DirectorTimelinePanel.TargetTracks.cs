using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
	private bool isolatedTracks, cameraTrackScope;
	private bool WorldTrackScope => state.Selection == DirectorSelectionKind.World;
    private bool SceneGroupTrackScope => WorldTrackScope || state.IsSceneSelection;
    private bool SceneObjectTrackScope => state.IsSceneSelection;
    private bool FixedTrackScope => WorldTrackScope || SceneObjectTrackScope || state.BoneWorkspace;
	private string? currentTrackScope;
	private readonly List<TimelineActorEntity> scopedActors = new(1);
	private readonly Dictionary<string, DirectorTrackLayout> targetLayouts = new(StringComparer.Ordinal);
	private IReadOnlyList<TimelineActorEntity> VisibleActorEntries => isolatedTracks ? scopedActors : controller.ActorWorkspaceEntries;
	private bool ShowActorOverview => isolatedTracks && state.ActorTrackOverview && !cameraTrackScope && !FixedTrackScope;
	private float VisibleTrackHeight => TrackRowsHeight + ReferenceAudioRowHeight + TrackSummaryHeight;
	private float TrackRowsHeight => state.BoneWorkspace ? 186f * VisualScale : SceneGroupTrackScope ? (controller.SelectedScenePart == null ? 270f : 310f) * VisualScale : SceneObjectTrackScope ? (HasSceneCueLane ? 150f : 110f) * VisualScale : !isolatedTracks ? 450f : ShowActorOverview ? Math.Max(100f, 62f + controller.ActorWorkspaceEntries.Count * 40f) * VisualScale : trackLayout.ContentHeight;

	private void UpdateTrackScope(bool fullscreen)
	{
		isolatedTracks = true;
		var actor = state.Selection == DirectorSelectionKind.Actor ? controller.SelectedActorWorkspaceEntry : null;
		cameraTrackScope = actor == null;
		scopedActors.Clear();
		if (actor != null) scopedActors.Add(actor);
		string scope = state.BoneWorkspace ? "bone-workspace:" + actor?.Id : SceneGroupTrackScope ? "scene" : SceneObjectTrackScope ? state.Selection + ":" + controller.SelectedSceneObjectId : ShowActorOverview ? "overview" : actor?.Id ?? "camera";
		if (scope == currentTrackScope) return;
		nextContextRead=0;
		currentTrackScope = scope;
		if (!targetLayouts.TryGetValue(FixedTrackScope ? "fixed" : scope, out var layout))
		{
			targetLayouts[FixedTrackScope ? "fixed" : scope] = layout = new();
			if(UiLayout.Current.TrackOrders.TryGetValue(cameraTrackScope?"camera":"actor",out var order))layout.RestoreManualOrder(order);
		}
		trackLayout = layout;
		foreach (string stale in targetLayouts.Keys.Where(k => k != "camera" && k != "overview" && k != "fixed" && !controller.ActorWorkspaceEntries.Any(a => a.Id == k)).ToArray()) targetLayouts.Remove(stale);
		ClearTimelineSelection();
		summaryKeyContext = null;
        poseSummarySources.Clear();
        poseSummaryTimes.Clear();
		keyHits.Clear();
		rootKeys.Clear(); animationKeys.Clear(); blendKeys.Clear(); lipKeys.Clear(); gazeKeys.Clear(); nativeEyeKeys.Clear(); vfxKeys.Clear();
		raceKeys.Clear();
		pressedTrack = null; isTrackDragging = false; canvasInteractionId = 0;
		ClearKeyframeDrag();
		ClearTimelineKeyGroupGesture();
		state.IsBoxSelecting = state.IsTimelineScrubbing = false;
		state.ActiveTimelineTrack = state.BoneWorkspace ? ActorBoneLanes.Body : SceneObjectTrackScope
            ? controller.SelectedScenePart == null ? "scene-transform" : TimelineController.ScenePartLane
            : WorldTrackScope ? (state.ActiveTimelineTrack == "environment" ? "environment" : "world") : cameraTrackScope ? "camera" : "anim";
	}

	private string ActorKeyToken(string actorId, string lane, string keyId) => isolatedTracks ? Timeline.TimelineKeyReference.Actor(actorId, lane, keyId) : lane + ":" + keyId;

	private void RefreshTrackLayout()
	{
		if (state.BoneWorkspace) return;
		trackLayout.Scale = VisualScale;
		trackLayout.SetSpecialExpanded(state.ExpandedSpecialActorIds.Contains(controller.SelectedActorWorkspaceEntry?.Id ?? "legacy"));
		if (isolatedTracks) trackLayout.RefreshScoped(controller, scopedActors, cameraTrackScope);
		else trackLayout.Refresh(controller);
	}

	private void DrawActorOverview(Vector2 origin, float duration, float pixelsPerSecond)
	{
		var actors = controller.ActorWorkspaceEntries;
		for (int i = 0; i < actors.Count; i++)
		{
			var actor = actors[i];
			float y = (62f + i * 40f) * VisualScale;
			DrawTrackBase(origin, y, (i + 1) + " " + actor.DisplayName, pixelsPerSecond);
			ImGui.SetCursorScreenPos(new Vector2(StickyLabelX(origin) + 2 * VisualScale, origin.Y + y - 16 * VisualScale));
			if (ImGui.InvisibleButton("actor_overview_" + actor.Id, new Vector2(TrackLabelWidth - 8 * VisualScale, 32 * VisualScale)))
			{
				controller.SelectActorWorkspaceEntry(actor.Id);
				state.Selection = DirectorSelectionKind.Actor;
				state.SelectedActorId = actor.Id;
				state.ActorTrackOverview = false;
			}
			if (ImGui.IsItemHovered())
			{
				ImGui.SetTooltip(UiText.T("点击打开该角色轨道；右键清理、复制或粘贴。", "Click to open this actor's tracks; right-click to clear, copy or paste."));
				if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
				{
					controller.SelectActorWorkspaceEntry(actor.Id);
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = actor.Id;
					state.ActorTrackOverview = false;
				}
			}
			DrawTrackContextMenu("actor", actor.Id, "overview_" + actor.Id);
		}
	}

	private void DrawTrackContextMenu(string track, string? actorId, string id)
	{
		if (!ImGui.BeginPopupContextItem("track_context_" + id)) return;
		if (ImGui.MenuItem(UiText.T("清理", "Clear", "消去"))) { controller.ClearTimelineTrack(track, actorId); ClearTimelineSelection(); }
		if (ImGui.MenuItem(UiText.T("复制", "Copy", "コピー"))) controller.CopyTimelineTrack(track, actorId);
		ImGui.BeginDisabled(!controller.CanPasteTimelineTrack(track));
		if (ImGui.MenuItem(UiText.T("粘贴", "Paste", "貼り付け"))) { controller.PasteTimelineTrack(track, actorId); ClearTimelineSelection(); }
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("替换此轨道，保留复制时的时间位置；可撤销。", "Replace this track at the copied times; undo is available."));
		ImGui.EndDisabled();
		if ((track is "actor" or "base_anim") && actorId != null)
		{
			ImGui.Separator();
			transport.DrawActorProjectMenu(actorId);
		}
		if (!string.IsNullOrWhiteSpace(controller.TimelineKeyClipboardStatus)) ImGui.TextWrapped(controller.TimelineKeyClipboardStatus);
		ImGui.EndPopup();
	}

	private void DrawAnimationSpeedMenu(string token, string id)
	{
		if (!ImGui.BeginPopupContextItem("animation_speed_" + id)) return;
		var actor = controller.SelectedActorWorkspaceEntry;
		var key = actor?.AnimationTimeline.Keyframes.FirstOrDefault(k => ActorKeyToken(actor.Id, "anim", k.Id) == token);
		if (actor != null && key != null)
		{
			float speed = key.Speed;
			bool changed = ImGui.DragFloat(UiText.T("播放速度", "Playback Speed", "再生速度"), ref speed, .001f, 0f, 8f, "%.3f");
			if (ImGui.IsItemActivated()) controller.BeginTimelineEdit();
			if (changed) controller.SetAnimationKeyframeSpeed(actor.Id, key.Id, Math.Clamp(speed, 0, 8), recordUndo: false);
			ImGui.TextDisabled(UiText.T("0.000 = 暂停", "0.000 = Pause"));
		}
		ImGui.EndPopup();
	}
}
