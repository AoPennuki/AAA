using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel(TimelineController controller, DirectorConsoleState state, DirectorTransportPanel transport)
{
	private readonly record struct TimelineKeyHit(string Id, Vector2 Min, Vector2 Max, float DirectorTime,
		bool IsRoute = false, bool IsOverview = false)
	{
		public bool Contains(Vector2 point)
		{
			return DirectorTimelinePanel.Contains(point, Min, Max);
		}

		public bool Intersects(Vector2 min, Vector2 max)
		{
			if (Min.X <= max.X && Max.X >= min.X && Min.Y <= max.Y)
			{
				return Max.Y >= min.Y;
			}
			return false;
		}
	}

	private bool fullscreenBackground;
	private uint draggedKeyframeWidget;
	private string? draggedBoneMarker;
	private TimelineController.PoseMarkerDrag? poseMarkerDrag;
	private const float BasePixelsPerSecond = 160f;

	private float VisualScale => isolatedTracks ? Math.Clamp(state.TimelineScale, .5f, 2.5f) : 1f;
	private float TrackLabelWidth => 170f * VisualScale;

	private const float TimelineRightPadding = 80f;

	private const float TimelineZeroSnapPixels = 8f;

	private readonly List<TimelineKeyHit> keyHits = new List<TimelineKeyHit>();

	private uint canvasInteractionId;
	private DirectorTrackLayout trackLayout = new();
	private readonly DirectorTrackKeys<ActorRootKeyframe> rootKeys = new();
	private readonly DirectorTrackKeys<ActorAnimationKeyframe> animationKeys = new();
	private readonly DirectorTrackKeys<ActorAnimationKeyframe> blendKeys = new();
	private readonly DirectorTrackKeys<ActorLipKeyframe> lipKeys = new();
	private readonly DirectorTrackKeys<ActorGazeKeyframe> gazeKeys = new();
	private readonly DirectorTrackKeys<NativeEyeKeyframe> nativeEyeKeys = new();
	private readonly DirectorTrackKeys<ActorVfxEventKeyframe> vfxKeys = new();
	private DirectorTrackLayout? observedLayout;
	private int observedLayoutRevision=-1;
	private string? pressedTrack;
	private Vector2 trackPressPosition;
	private double trackPressTime;
	private bool isTrackDragging;
	private bool scrollCanvasPending = true;
	private float observedCanvasScroll, previousScrollScale;

	public void Draw(bool fullscreen = false)
	{
        fullscreenBackground=fullscreen;
		UpdateTrackScope(fullscreen);
		RefreshAnimationEnds();
		bool controlsOpen = fullscreen || UiLayout.Header(UiText.T("统一时间轴", "Unified Timeline", "統合タイムライン"), ImGuiTreeNodeFlags.DefaultOpen);
		if (controlsOpen)
		{
			if (state.BoneWorkspace) transport.DrawBoneTimelineControls();
			else
			{
				transport.DrawTimelineControls(fullscreen: fullscreen);
				if (state.ShowTimelineSettings) transport.DrawTimelineSettings();
			}
		}
		if (state.RequestAutomaticTrackOrder) { trackLayout.UseAutomaticOrder(); state.RequestAutomaticTrackOrder = false; }
		if (fullscreen || controlsOpen)
		{
			// ImGui 1.88 forwards a child's unhandled wheel to the first scrollable ancestor.
            // A hidden scroll range consumes that step here even on the first wheel event.
            // Reset the wrapper before layout. The inner canvas keeps both of its real scrollbars.
            float canvasHeight = Math.Clamp(ImGui.GetContentRegionAvail().Y, 1f, 470f);
            ImGui.SetNextWindowContentSize(new Vector2(0, canvasHeight + 2 * ImGui.GetStyle().WindowPadding.Y + 1));
            ImGuiP.SetNextWindowScroll(new Vector2(-1, 0));
            if (ImGui.BeginChild("director_timeline_scroll_body", new Vector2(0, canvasHeight),
                false, ImGuiWindowFlags.NoScrollbar))
			{
			if (pressedTrack == null && !state.IsKeyframeDragging && !state.IsBoxSelecting && !state.IsTimelineScrubbing)
				RefreshTrackLayout();
			float num = Math.Max(1f, controller.DirectorViewDuration);
			if(animationEnds.Count>0)num=Math.Max(num,animationEnds.Max(m=>m.Time)+1);
			float pixelsPerSecond = GetPixelsPerSecond();
			float num2 = Math.Max(ImGui.GetContentRegionAvail().X, TrackLabelWidth + num * pixelsPerSecond + 80f);
			keyHits.Clear();
			if (ImGui.BeginChild("director_timeline", new Vector2(0f, canvasHeight), border: true, ImGuiWindowFlags.HorizontalScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
			{
				if (previousScrollScale != pixelsPerSecond)
				{
					previousScrollScale = pixelsPerSecond;
					scrollCanvasPending = true;
				}
				float canvasScroll = ImGui.GetScrollX();
				if (!scrollCanvasPending && Math.Abs(canvasScroll - observedCanvasScroll) > .01f)
				{
					state.TimelineScrollSeconds = canvasScroll / pixelsPerSecond;
				}
				observedCanvasScroll = canvasScroll;
				if (scrollCanvasPending) { ImGui.SetScrollX(state.TimelineScrollSeconds * pixelsPerSecond); scrollCanvasPending = false; }
				HandleMouseWheelScroll(mainTimeline: true);
				pixelsPerSecond = GetPixelsPerSecond();
				trackLayout.Scale = VisualScale;
				num2 = Math.Max(ImGui.GetContentRegionAvail().X, TrackLabelWidth + num * pixelsPerSecond + 80f);
				ImGui.SetWindowFontScale(VisualScale);
				ScrollToSummaryDestination();
				Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
				DrawRuler(cursorScreenPos, num2, num, pixelsPerSecond);
				DrawReferenceAudioRow(cursorScreenPos, pixelsPerSecond);
				var trackOrigin = cursorScreenPos + new Vector2(0, ReferenceAudioRowHeight);
				DrawTrackSummaries(trackOrigin, num, pixelsPerSecond);
				trackOrigin.Y += TrackSummaryHeight;
				if (state.BoneWorkspace) DrawActorBoneTracks(trackOrigin, num, pixelsPerSecond);
				else if (SceneGroupTrackScope) DrawSceneTrackGroup(trackOrigin, num, pixelsPerSecond);
				else if (SceneObjectTrackScope) DrawSceneObjectTracks(trackOrigin, num, pixelsPerSecond);
				else if (ShowActorOverview) DrawActorOverview(trackOrigin, num, pixelsPerSecond);
				else
				{
					if (!isolatedTracks || cameraTrackScope)
					{
						DrawCameraTrack(trackOrigin, num, pixelsPerSecond);
						DrawCameraLensTrack(trackOrigin, num, pixelsPerSecond);
						DrawCameraDofTrack(trackOrigin, num, pixelsPerSecond);
					}
					if (!isolatedTracks || !cameraTrackScope)
					{
						DrawActorRootTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorAnimationTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorBlendTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorLipTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorGazeTrack(trackOrigin, num, pixelsPerSecond);
						DrawNativeEyeTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorVfxTrack(trackOrigin, num, pixelsPerSecond);
						DrawActorParameterTracks(trackOrigin, num, pixelsPerSecond);
						DrawActorRaceTrack(trackOrigin, num, pixelsPerSecond);
						if (Plugin.BoneEditingVisible) DrawActorBoneTracks(trackOrigin, num, pixelsPerSecond);
					}
				}
				ContinueKeyframeDrag(pixelsPerSecond);
				DrawTimelineKeyGroups(cursorScreenPos, pixelsPerSecond);
				DrawAnimationEnds(trackOrigin,num,pixelsPerSecond);
				if (pressedTrack == null) HandleBoxSelectAndScrub(cursorScreenPos, num2, num, pixelsPerSecond);
				DrawKeyframeTimePopup();
				if (!ShowActorOverview && !FixedTrackScope) HandleTrackReorder(trackOrigin);
				ImGui.SetCursorScreenPos(new Vector2(cursorScreenPos.X, cursorScreenPos.Y + VisibleTrackHeight));
				ImGui.Dummy(new Vector2(num2, 1f));

				ImGui.SetWindowFontScale(1f);
			}
			ImGui.EndChild();

			}
			ImGui.EndChild();
		}
		HandleKeyframeDragRelease();
		UiLayout.Current.GridDivision=state.Grid.Division;UiLayout.Current.TimelineZoom=state.TimelineZoom;UiLayout.Current.TimelineScale=state.TimelineScale;UiLayout.Current.TimelineScrollSeconds=state.TimelineScrollSeconds;
		if(!ShowActorOverview&&!FixedTrackScope&&(observedLayout!=trackLayout||observedLayoutRevision!=trackLayout.Revision))
		{
			observedLayout=trackLayout;observedLayoutRevision=trackLayout.Revision;
			string scope=cameraTrackScope?"camera":"actor";var order=trackLayout.CaptureManualOrder();
			if(order!=null)UiLayout.Current.TrackOrders[scope]=order;else UiLayout.Current.TrackOrders.Remove(scope);
		}
		ApplySummaryNavigation();
		if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
		{
			ClearTimelineKeyGroupGesture();
			canvasInteractionId = 0u;
			state.IsBoxSelecting = false;
			state.IsTimelineScrubbing = false;
		}
	}

	internal static bool HistoryIconButton(string id, bool undo, string tooltip, bool enabled)
	{
		if (!enabled)
		{
			ImGui.BeginDisabled();
		}
		ImU8String label = new ImU8String(2, 1);
		label.AppendLiteral("##");
		label.AppendFormatted(id);
		bool flag = ImGui.Button(label, new Vector2(28f, 22f));
		Vector2 itemRectMin = ImGui.GetItemRectMin();
		Vector2 itemRectMax = ImGui.GetItemRectMax();
		float num = (itemRectMin.Y + itemRectMax.Y) * 0.5f;
		ImGuiStylePtr style;
		Vector4 col;
		if (!enabled)
		{
			style = ImGui.GetStyle();
			col = style.Colors[1];
		}
		else
		{
			style = ImGui.GetStyle();
			col = style.Colors[0];
		}
		uint colorU = ImGui.GetColorU32(col);
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		if (undo)
		{
			Vector2 p = new Vector2(itemRectMin.X + 6f, num - 1f);
			windowDrawList.AddLine(p, new Vector2(itemRectMin.X + 11f, num - 5f), colorU, 2f);
			windowDrawList.AddLine(p, new Vector2(itemRectMin.X + 11f, num + 3f), colorU, 2f);
			windowDrawList.AddLine(p, new Vector2(itemRectMin.X + 15f, num - 1f), colorU, 2f);
			windowDrawList.AddLine(new Vector2(itemRectMin.X + 15f, num - 1f), new Vector2(itemRectMax.X - 7f, num + 2f), colorU, 2f);
			windowDrawList.AddLine(new Vector2(itemRectMax.X - 7f, num + 2f), new Vector2(itemRectMax.X - 8f, num + 7f), colorU, 2f);
		}
		else
		{
			Vector2 p2 = new Vector2(itemRectMax.X - 6f, num - 1f);
			windowDrawList.AddLine(p2, new Vector2(itemRectMax.X - 11f, num - 5f), colorU, 2f);
			windowDrawList.AddLine(p2, new Vector2(itemRectMax.X - 11f, num + 3f), colorU, 2f);
			windowDrawList.AddLine(p2, new Vector2(itemRectMax.X - 15f, num - 1f), colorU, 2f);
			windowDrawList.AddLine(new Vector2(itemRectMax.X - 15f, num - 1f), new Vector2(itemRectMin.X + 7f, num + 2f), colorU, 2f);
			windowDrawList.AddLine(new Vector2(itemRectMin.X + 7f, num + 2f), new Vector2(itemRectMin.X + 8f, num + 7f), colorU, 2f);
		}
		if (!enabled)
		{
			ImGui.EndDisabled();
		}
		if (ImGui.IsItemHovered())
		{
			ImGui.BeginTooltip();
			ImGui.TextUnformatted(tooltip);
			ImGui.EndTooltip();
		}
		return enabled & flag;
	}

	private void DrawRuler(Vector2 origin, float width, float duration, float pixelsPerSecond)
	{
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		float num = origin.X + TrackLabelWidth;
		float num2 = StickyLabelX(origin);
		float x = num2 + TrackLabelWidth;
		float x2 = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X;
		uint colorU = ImGui.GetColorU32(ImGuiCol.TextDisabled);
		uint colorU2 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.14f));
		windowDrawList.PushClipRect(new Vector2(x, origin.Y), new Vector2(x2, origin.Y + VisibleTrackHeight), intersectWithCurrentClipRect: true);
		float tick=ChooseTick(duration,state.TimelineZoom);
		float firstTick=Math.Max(0,MathF.Floor((x-num)/pixelsPerSecond/tick)*tick);
		float lastTick=Math.Min(duration,(x2-num)/pixelsPerSecond+tick);
		for (float num3 = firstTick; num3 <= lastTick + 0.001f; num3 += tick)
		{
			float num4 = num + num3 * pixelsPerSecond;
			windowDrawList.AddLine(new Vector2(num4, origin.Y + (28f * VisualScale)), new Vector2(num4, origin.Y + VisibleTrackHeight - 8f * VisualScale), colorU2, 1f);
			Vector2 pos = new Vector2(num4 - (8f * VisualScale), origin.Y + (8f * VisualScale));
			ImU8String text = new ImU8String(1, 1);
			text.AppendFormatted(num3, "0.#");
			text.AppendLiteral("s");
			windowDrawList.AddText(pos, colorU, text);
		}
		DrawSnapGrid(windowDrawList,origin,num,x,x2,duration,pixelsPerSecond);
		float num5 = num + Math.Clamp(controller.DirectorCurrentTime, 0f, duration) * pixelsPerSecond;
		uint colorU3 = ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 1f));
		windowDrawList.AddLine(new Vector2(num5, origin.Y + (24f * VisualScale)), new Vector2(num5, origin.Y + VisibleTrackHeight - 4f * VisualScale), colorU3, 2f);
		Vector2 pos2 = new Vector2(num5 + (4f * VisualScale), origin.Y + (28f * VisualScale));
		ImU8String text2 = new ImU8String(1, 1);
		text2.AppendFormatted(controller.DirectorCurrentTime, "0.000");
		text2.AppendLiteral("s");
		windowDrawList.AddText(pos2, colorU3, text2);
		windowDrawList.PopClipRect();
		windowDrawList.AddRectFilled(new Vector2(num2, origin.Y), new Vector2(num2 + TrackLabelWidth, origin.Y + (30f * VisualScale)), StickyLabelBackground());
		windowDrawList.AddText(new Vector2(num2 + (8f * VisualScale), origin.Y + (8f * VisualScale)), colorU, UiText.T("轨道", "Track", "トラック"));
		DrawTrackHeaderControls(new Vector2(num2, origin.Y));
	}

	private static (float? Previous, float? Next) NeighborTimes<T>(IReadOnlyList<T> keys, int index,
		Func<T, float> time, Func<T, bool> included = null)
	{
		int previous = index - 1, next = index + 1;
		if (included != null)
		{
			while (previous >= 0 && !included(keys[previous])) previous--;
			while (next < keys.Count && !included(keys[next])) next++;
		}
		return (previous >= 0 ? time(keys[previous]) : null, next < keys.Count ? time(keys[next]) : null);
	}

	private void DrawCameraTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("camera"), UiText.T("相机", "Camera", "カメラ"), pixelsPerSecond, "camera", "camera_main");
		if (controller.IsCameraRecording)
		{
			var keys = controller.CameraTimeline.Keyframes;
			if (keys.Count == 0) return;
			float row = origin.Y + trackLayout.Y("camera");
			float left = StickyLabelX(origin) + TrackLabelWidth;
			float start = origin.X + TrackLabelWidth + controller.ToDirectorCameraTime(keys[0].Time) * pixelsPerSecond;
			float end = origin.X + TrackLabelWidth + controller.ToDirectorCameraTime(keys[^1].Time) * pixelsPerSecond;
			var draw = ImGui.GetWindowDrawList();
			draw.PushClipRect(new(left, row - 5 * VisualScale),
				new(ImGui.GetWindowPos().X + ImGui.GetWindowSize().X, row + 5 * VisualScale), true);
			draw.AddRectFilled(new(start, row - 3 * VisualScale),
				new(Math.Max(start + 2, end), row + 3 * VisualScale), ImGui.GetColorU32(ImGuiCol.PlotHistogram));
			draw.PopClipRect();
			return;
		}
		for (int i = 0; i < controller.CameraTimeline.Keyframes.Count; i++)
		{
			CameraKeyframe key = controller.CameraTimeline.Keyframes[i];
			string token = TimelineKeyId("camera", key.Id);
			DrawKey(token, "camera", i, token, origin, trackLayout.Y("camera"), key.Time, i == state.SelectedCameraKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraKeyIndex = i;
				controller.SelectCameraKeyframe(i, controller.CameraState.PreviewOnSelect);
			}, hitNeighbors: NeighborTimes(controller.CameraTimeline.Keyframes, i, static item => item.Time));
		}
	}

	private void DrawCameraLensTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		float row = trackLayout.Y("lens");
		float offset = 10f * VisualScale;
		const float keyHalfHeight = 8f;
		DrawTrackBase(origin, row, UiText.T("相机FOV/视距", "Camera FOV/Zoom", "画角・ズーム"), pixelsPerSecond, "lens", "camera_lens_main");
		if (controller.IsCameraRecording) return;
		for (int i = 0; i < controller.CameraTimeline.FovKeyframes.Count; i++)
		{
			CameraLensKeyframe key = controller.CameraTimeline.FovKeyframes[i];
			string token = TimelineKeyId("fov", key.Id);
			DrawKey(token, "fov", i, token, origin, row - offset, key.Time, i == state.SelectedCameraFovKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraFovKeyIndex = i;
				state.SelectedCameraDistanceKeyIndex = -1;
				controller.SelectCameraFovKeyframe(i, controller.CameraFovState.PreviewOnSelect);
			}, halfHeight: keyHalfHeight, hitNeighbors: NeighborTimes(controller.CameraTimeline.FovKeyframes, i, static item => item.Time));
		}
		for (int i2 = 0; i2 < controller.CameraTimeline.DistanceKeyframes.Count; i2++)
		{
			CameraLensKeyframe key2 = controller.CameraTimeline.DistanceKeyframes[i2];
			string token2 = TimelineKeyId("distance", key2.Id);
			DrawKey(token2, "distance", i2, token2, origin, row + offset, key2.Time, i2 == state.SelectedCameraDistanceKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraDistanceKeyIndex = i2;
				state.SelectedCameraFovKeyIndex = -1;
				controller.SelectCameraDistanceKeyframe(i2, controller.CameraDistanceState.PreviewOnSelect);
			}, halfHeight: keyHalfHeight, hitNeighbors: NeighborTimes(controller.CameraTimeline.DistanceKeyframes, i2, static item => item.Time));
		}
	}

	private void DrawActorRootTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("root"), UiText.T("角色根位移", "Actor Root", "ルート移動"), pixelsPerSecond, "root", "actor_root_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = rootKeys.Refresh(VisibleActorEntries, static entry => entry.RootTimeline.Keyframes, static key => key.Time);
			for (int num = 0; num < list.Count; num++)
			{
				var item = list[num];
				string token = ActorKeyToken(item.Entry.Id, "root", item.Key.Id);
				DrawKey(token, "root", num, token, origin, trackLayout.Y("root"), item.Key.Time, singleSelected: false, duration, pixelsPerSecond, () =>
				{
					state.SelectedActorRootKeyIndex = item.Index;
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SelectActorKeyframe(item.Index, controller.ActorState.PreviewOnSelect && !HasMixedPoseSelection(token));
				}, hitNeighbors: NeighborTimes(list, num, static row => row.Time), rootInterpolation: item.Key.Interpolation);
			}
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorRootKeyframe> list2 = (controller.IsActorRecording ? controller.ActorTimeline.Keyframes : (selectedActorWorkspaceEntry?.RootTimeline.Keyframes ?? controller.ActorTimeline.Keyframes));
		for (int i = 0; i < list2.Count; i++)
		{
			ActorRootKeyframe key = list2[i];
			string token2 = TimelineKeyId("root", key.Id);
			DrawKey(token2, "root", i, token2, origin, trackLayout.Y("root"), key.Time, i == state.SelectedActorRootKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedActorRootKeyIndex = i;
				controller.SelectActorKeyframe(i, controller.ActorState.PreviewOnSelect && !HasMixedPoseSelection(token2));
			}, hitNeighbors: NeighborTimes(list2, i, static item => item.Time), rootInterpolation: key.Interpolation);
		}
	}

	private void DrawActorAnimationTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("anim"), UiText.T("角色动画事件总", "Actor Animation Event Summary", "アニメーションイベント一覧"), pixelsPerSecond, "anim", "actor_anim_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = animationKeys.RefreshFiltered(VisibleActorEntries, static entry => entry.AnimationTimeline.Keyframes, static key => key.Time, static key => !key.Blend);
			for (int num = 0; num < list.Count; num++)
			{
				var item = list[num];
				string token = ActorKeyToken(item.Entry.Id, "anim", item.Key.Id);
				DrawKey(token, "anim", num, token, origin, trackLayout.Y("anim"), item.Key.Time, singleSelected: false, duration, pixelsPerSecond, () =>
				{
					state.SelectedActorAnimationKeyIndex = item.Index;
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SelectActorAnimationKeyframe(item.Index, controller.ActorAnimationState.PreviewOnSelect);
					controller.SetDirectorCurrentTime(item.Key.Time, evaluate: false);
				}, hitNeighbors: NeighborTimes(list, num, static row => row.Time));
			}
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorAnimationKeyframe> list2 = (controller.IsActorAnimationRecording ? controller.ActorAnimationTimeline.Keyframes : (selectedActorWorkspaceEntry?.AnimationTimeline.Keyframes ?? controller.ActorAnimationTimeline.Keyframes));
		for (int i = 0; i < list2.Count; i++)
		{
			ActorAnimationKeyframe key = list2[i];
			if (key.Blend) continue;
			string token2 = TimelineKeyId("anim", key.Id);
			DrawKey(token2, "anim", i, token2, origin, trackLayout.Y("anim"), key.Time, i == state.SelectedActorAnimationKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedActorAnimationKeyIndex = i;
				controller.SelectActorAnimationKeyframe(i, controller.ActorAnimationState.PreviewOnSelect);
				controller.SetDirectorCurrentTime(key.Time, evaluate: false);
			}, hitNeighbors: NeighborTimes(list2, i, static item => item.Time, static item => !item.Blend));
		}
	}

	private void DrawActorLipTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("lip"), UiText.T("角色口型", "Actor Lip", "口パク"), pixelsPerSecond, "lip", "actor_lip_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = lipKeys.Refresh(VisibleActorEntries, static entry => entry.AnimationTimeline.LipKeyframes, static key => key.Time);
			for (int num = 0; num < list.Count; num++)
			{
				var item = list[num];
				string token = ActorKeyToken(item.Entry.Id, "lip", item.Key.Id);
				DrawKey(token, "lip", num, token, origin, trackLayout.Y("lip"), item.Key.Time, singleSelected: false, duration, pixelsPerSecond, () =>
				{
					state.SelectedActorLipKeyIndex = item.Index;
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SelectActorLipKeyframe(item.Index, controller.ActorLipState.PreviewOnSelect);
					controller.SetDirectorCurrentTime(item.Key.Time, evaluate: false);
				}, hitNeighbors: NeighborTimes(list, num, static row => row.Time));
			}
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorLipKeyframe> list2 = (controller.IsActorAnimationRecording ? controller.ActorAnimationTimeline.LipKeyframes : (selectedActorWorkspaceEntry?.AnimationTimeline.LipKeyframes ?? controller.ActorAnimationTimeline.LipKeyframes));
		for (int i = 0; i < list2.Count; i++)
		{
			ActorLipKeyframe key = list2[i];
			string token2 = TimelineKeyId("lip", key.Id);
			DrawKey(token2, "lip", i, token2, origin, trackLayout.Y("lip"), key.Time, i == state.SelectedActorLipKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedActorLipKeyIndex = i;
				controller.SelectActorLipKeyframe(i, controller.ActorLipState.PreviewOnSelect);
				controller.SetDirectorCurrentTime(key.Time, evaluate: false);
			}, hitNeighbors: NeighborTimes(list2, i, static item => item.Time));
		}
	}

	private void DrawActorGazeTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("gaze"), UiText.T("角色头部/眼神", "Actor Head/Eye", "頭・視線"), pixelsPerSecond, "gaze", "actor_gaze_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = gazeKeys.Refresh(VisibleActorEntries, static entry => entry.AnimationTimeline.GazeKeyframes, static key => key.Time);
			for (int num = 0; num < list.Count; num++)
			{
				var item = list[num];
				string token = ActorKeyToken(item.Entry.Id, "gaze", item.Key.Id);
				DrawKey($"actor_workspace_gaze_key_{item.Entry.Id}_{item.Index}", "gaze", num, token, origin, trackLayout.Y("gaze"), item.Key.Time, singleSelected: false, duration, pixelsPerSecond, () =>
				{
					state.SelectedActorGazeKeyIndex = item.Index;
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SelectActorGazeKeyframe(item.Index, controller.ActorGazeState.PreviewOnSelect);
					controller.SetDirectorCurrentTime(item.Key.Time, evaluate: false);
				});
			}
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorGazeKeyframe> list2 = (controller.IsActorAnimationRecording ? controller.ActorAnimationTimeline.GazeKeyframes : (selectedActorWorkspaceEntry?.AnimationTimeline.GazeKeyframes ?? controller.ActorAnimationTimeline.GazeKeyframes));
		for (int i = 0; i < list2.Count; i++)
		{
			ActorGazeKeyframe key = list2[i];
			string token2 = TimelineKeyId("gaze", key.Id);
			DrawKey($"actor_gaze_key_{i}", "gaze", i, token2, origin, trackLayout.Y("gaze"), key.Time, i == state.SelectedActorGazeKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedActorGazeKeyIndex = i;
				controller.SelectActorGazeKeyframe(i, controller.ActorGazeState.PreviewOnSelect);
				controller.SetDirectorCurrentTime(key.Time, evaluate: false);
			});
		}
	}

	private void DrawNativeEyeTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("native_eye"), UiText.T("原生眼开度", "Native Eye Opening", "標準のまぶたの開き"), pixelsPerSecond, "native_eye", "native_eye_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = nativeEyeKeys.Refresh(VisibleActorEntries, static entry => entry.AnimationTimeline.NativeEyeKeyframes, static key => key.Time);
			for (int i = 0; i < list.Count; i++)
			{
				var item=list[i]; string token=ActorKeyToken(item.Entry.Id, "native_eye", item.Key.Id);
				DrawKey($"native_eye_{item.Entry.Id}_{item.Key.Id}", "native_eye", i, token, origin, trackLayout.Y("native_eye"), item.Key.Time, false, duration, pixelsPerSecond, () =>
				{
					state.Selection=DirectorSelectionKind.Actor; state.SelectedActorId=item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SetNativeEyeCurrentTime(item.Key.Time, preview:true);
				});
			}
			return;
		}
		var keys=controller.ActorAnimationTimeline.NativeEyeKeyframes;
		for (int i=0; i<keys.Count; i++)
		{
			var key=keys[i]; string token=TimelineKeyId("native_eye", key.Id);
			DrawKey($"native_eye_{key.Id}", "native_eye", i, token, origin, trackLayout.Y("native_eye"), key.Time, false, duration, pixelsPerSecond,
				() => controller.SetNativeEyeCurrentTime(key.Time, preview:true));
		}
	}

	private void DrawActorAnimationPartitionTracks(float duration, float pixelsPerSecond)
	{
		ImGui.SetNextItemOpen(isOpen: false, ImGuiCond.Appearing);
		if (!UiLayout.Header(UiText.T("动画分区轨道", "Animation Partition Tracks", "スロット別トラック")))
		{
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorAnimationKeyframe> list = (controller.IsActorAnimationRecording ? controller.ActorAnimationTimeline.Keyframes : (selectedActorWorkspaceEntry?.AnimationTimeline.Keyframes ?? controller.ActorAnimationTimeline.Keyframes));
		List<uint> visibleAnimationPartitionSlots = GetVisibleAnimationPartitionSlots(list);
		float num = Math.Max(ImGui.GetContentRegionAvail().X, TrackLabelWidth + duration * pixelsPerSecond + 80f);
		float num2 = 34f;
		float num3 = 38f + (float)visibleAnimationPartitionSlots.Count * num2;
		if (!ImGui.BeginChild("actor_animation_partition_tracks", new Vector2(0f, Math.Min(280f, num3 + 24f)), border: true, ImGuiWindowFlags.HorizontalScrollbar))
		{
			ImGui.EndChild();
			return;
		}
		HandleMouseWheelScroll();
		keyHits.Clear();
		Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
		DrawPartitionRuler(cursorScreenPos, num, duration, pixelsPerSecond, num3);
		for (int i = 0; i < visibleAnimationPartitionSlots.Count; i++)
		{
			uint slot = visibleAnimationPartitionSlots[i];
			float yOffset = 58f + (float)i * num2;
			DrawTrackBase(cursorScreenPos, yOffset, UiText.T(ActorAnimationSlots.ShortLabelCn(slot), ActorAnimationSlots.ShortLabelEn(slot), ActorAnimationSlots.ShortLabelJp(slot)), pixelsPerSecond, "anim", $"actor_anim_slot_{slot}", () =>
			{
				controller.SetManualActorAnimationSlot(slot);
			});
			for (int keyIndex = 0; keyIndex < list.Count; keyIndex++)
			{
				ActorAnimationKeyframe key = list[keyIndex];
				if (key.Slot == slot)
				{
					string token = TimelineKeyId("anim", key.Id);
					DrawKey($"actor_anim_slot_{slot}_{keyIndex}", "anim", keyIndex, token, cursorScreenPos, yOffset, key.Time, keyIndex == state.SelectedActorAnimationKeyIndex, duration, pixelsPerSecond, () =>
					{
						state.SelectedActorAnimationKeyIndex = keyIndex;
						controller.SelectActorAnimationKeyframe(keyIndex, controller.ActorAnimationState.PreviewOnSelect);
						controller.SetDirectorCurrentTime(key.Time, evaluate: false);
					});
				}
			}
		}
		HandleActorAnimationPartitionBlankClick(cursorScreenPos, num, duration, pixelsPerSecond, visibleAnimationPartitionSlots, num2, num3);
		ImGui.SetCursorScreenPos(new Vector2(cursorScreenPos.X, cursorScreenPos.Y + num3));
		ImGui.Dummy(new Vector2(num, 1f));
		ImGui.EndChild();
	}

	private void DrawCameraLensPartitionTracks(float duration, float pixelsPerSecond)
	{
		ImGui.SetNextItemOpen(isOpen: false, ImGuiCond.Appearing);
		if (!UiLayout.Header(UiText.T("相机FOV/视距轨道", "Camera FOV/Zoom Tracks", "画角・ズームトラック")))
		{
			return;
		}
		float num = Math.Max(ImGui.GetContentRegionAvail().X, TrackLabelWidth + duration * pixelsPerSecond + 80f);
		float num2 = 38f;
		float num3 = 38f + 2f * num2;
		if (!ImGui.BeginChild("camera_lens_partition_tracks", new Vector2(0f, num3 + 24f), border: true, ImGuiWindowFlags.HorizontalScrollbar))
		{
			ImGui.EndChild();
			return;
		}
		HandleMouseWheelScroll();
		keyHits.Clear();
		Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
		DrawPartitionRuler(cursorScreenPos, num, duration, pixelsPerSecond, num3);
		DrawTrackBase(cursorScreenPos, 50f, "FOV", pixelsPerSecond, "fov", "camera_fov_partition");
		for (int i = 0; i < controller.CameraTimeline.FovKeyframes.Count; i++)
		{
			CameraLensKeyframe key = controller.CameraTimeline.FovKeyframes[i];
			string token = TimelineKeyId("fov", key.Id);
			DrawKey(token, "fov", i, token, cursorScreenPos, 50f, key.Time, i == state.SelectedCameraFovKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraFovKeyIndex = i;
				state.SelectedCameraDistanceKeyIndex = -1;
				controller.SelectCameraFovKeyframe(i, controller.CameraFovState.PreviewOnSelect);
			}, hitNeighbors: NeighborTimes(controller.CameraTimeline.FovKeyframes, i, static item => item.Time));
		}
		DrawTrackBase(cursorScreenPos, 88f, UiText.T("视距 / Zoom", "Zoom Distance", "ズーム距離"), pixelsPerSecond, "distance", "camera_distance_partition");
		for (int i2 = 0; i2 < controller.CameraTimeline.DistanceKeyframes.Count; i2++)
		{
			CameraLensKeyframe key2 = controller.CameraTimeline.DistanceKeyframes[i2];
			string token2 = TimelineKeyId("distance", key2.Id);
			DrawKey(token2, "distance", i2, token2, cursorScreenPos, 88f, key2.Time, i2 == state.SelectedCameraDistanceKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraDistanceKeyIndex = i2;
				state.SelectedCameraFovKeyIndex = -1;
				controller.SelectCameraDistanceKeyframe(i2, controller.CameraDistanceState.PreviewOnSelect);
			}, hitNeighbors: NeighborTimes(controller.CameraTimeline.DistanceKeyframes, i2, static item => item.Time));
		}
		HandleCameraLensPartitionBlankClick(cursorScreenPos, num, duration, pixelsPerSecond, num3);
		ImGui.SetCursorScreenPos(new Vector2(cursorScreenPos.X, cursorScreenPos.Y + num3));
		ImGui.Dummy(new Vector2(num, 1f));
		ImGui.EndChild();
	}

	private static List<uint> GetVisibleAnimationPartitionSlots(IReadOnlyCollection<ActorAnimationKeyframe> keys)
	{
		return (from slot in ActorAnimationSlots.DefaultVisiblePartitions.Where((uint slot) => slot != 7).Concat(from key in keys
				where key.Slot != 0 && key.Slot != 7 && key.ActionTimelineId != 0
				select key.Slot).Distinct()
			orderby slot
			select slot).ToList();
	}

	private void DrawPartitionRuler(Vector2 origin, float width, float duration, float pixelsPerSecond, float contentHeight)
	{
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		float num = origin.X + TrackLabelWidth;
		float num2 = StickyLabelX(origin);
		float x = num2 + TrackLabelWidth;
		float x2 = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X;
		uint colorU = ImGui.GetColorU32(ImGuiCol.TextDisabled);
		uint colorU2 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.14f));
		windowDrawList.PushClipRect(new Vector2(x, origin.Y), new Vector2(x2, origin.Y + contentHeight), intersectWithCurrentClipRect: true);
		float tick=ChooseTick(duration,state.TimelineZoom);
		float firstTick=Math.Max(0,MathF.Floor((x-num)/pixelsPerSecond/tick)*tick);
		float lastTick=Math.Min(duration,(x2-num)/pixelsPerSecond+tick);
		for (float num3 = firstTick; num3 <= lastTick + 0.001f; num3 += tick)
		{
			float num4 = num + num3 * pixelsPerSecond;
			windowDrawList.AddLine(new Vector2(num4, origin.Y + 28f), new Vector2(num4, origin.Y + contentHeight - 8f), colorU2, 1f);
			Vector2 pos = new Vector2(num4 - 8f, origin.Y + 8f);
			ImU8String text = new ImU8String(1, 1);
			text.AppendFormatted(num3, "0.#");
			text.AppendLiteral("s");
			windowDrawList.AddText(pos, colorU, text);
		}
		float x3 = num + Math.Clamp(controller.DirectorCurrentTime, 0f, duration) * pixelsPerSecond;
		uint colorU3 = ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 1f));
		windowDrawList.AddLine(new Vector2(x3, origin.Y + 24f), new Vector2(x3, origin.Y + contentHeight - 4f), colorU3, 2f);
		windowDrawList.PopClipRect();
		windowDrawList.AddRectFilled(new Vector2(num2, origin.Y), new Vector2(num2 + TrackLabelWidth, origin.Y + 30f), StickyLabelBackground());
		windowDrawList.AddText(new Vector2(num2 + 8f, origin.Y + 8f), colorU, UiText.T("分区", "Partition"));
	}

	private void DrawTrackBase(Vector2 origin, float yOffset, string label, float pixelsPerSecond, string? track = null, string? hitId = null, Action? onActivate = null, SceneObjectEntry? laneEntry = null)
	{
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		float num = origin.Y + yOffset;
		float num2 = origin.X + TrackLabelWidth;
		float num3 = StickyLabelX(origin);
		uint colorU = ImGui.GetColorU32(ImGuiCol.Text);
		int num4;
		uint colorU2;
		if (track != null)
		{
			num4 = (TrackMatchesActive(track) ? 1 : 0);
			if (num4 != 0)
			{
				colorU2 = ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 0.75f));
				goto IL_0085;
			}
		}
		else
		{
			num4 = 0;
		}
		colorU2 = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.25f));
		goto IL_0085;
		IL_0085:
		uint col = colorU2;
		windowDrawList.PushClipRect(new Vector2(num3 + TrackLabelWidth, num - (2f * VisualScale)), new Vector2(ImGui.GetWindowPos().X + ImGui.GetWindowSize().X, num + (2f * VisualScale)), intersectWithCurrentClipRect: true);
		windowDrawList.AddLine(new Vector2(num2, num), new Vector2(num2 + Math.Max(1f, controller.DirectorViewDuration) * pixelsPerSecond, num), col, 1f);
		windowDrawList.PopClipRect();
		windowDrawList.AddRectFilled(new Vector2(num3, num - (18f * VisualScale)), new Vector2(num3 + TrackLabelWidth, num + (18f * VisualScale)), StickyLabelBackground());
		if (num4 != 0)
		{
			windowDrawList.AddRectFilled(new Vector2(num3 + (2f * VisualScale), num - (16f * VisualScale)), new Vector2(num3 + TrackLabelWidth - (6f * VisualScale), num + (16f * VisualScale)), ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 0.16f)), (3f * VisualScale));
		}
		windowDrawList.AddText(new Vector2(num3 + (8f * VisualScale), num - (8f * VisualScale)), colorU, label);
		if (track == null)
		{
			return;
		}
		ImGui.SetCursorScreenPos(new Vector2(num3 + (2f * VisualScale), num - (16f * VisualScale)));
		ImU8String strId = new ImU8String(13, 2);
		strId.AppendLiteral("track_label_");
		strId.AppendFormatted(hitId ?? track);
		
		if (ImGui.InvisibleButton(strId, new Vector2((TrackLabelWidth - (WorldTrackScope?8f:26f) * VisualScale), (32f * VisualScale))))
		{
			state.ActiveTimelineTrack = track;
			onActivate?.Invoke();
			if (!DirectorInput.IsShiftDown() && !DirectorInput.IsCtrlDown())
			{
				ClearTimelineSelection();
			}
		}
		if (track is "world" or "environment")
		{
			if (ImGui.BeginPopupContextItem(track + "_track_menu"))
			{
				if (ImGui.MenuItem(UiText.T("清理", "Clear", "消去"))) controller.ClearWorldLane(track == "environment");
				ImGui.EndPopup();
			}
		}
		else if ((laneEntry ?? (SceneObjectTrackScope && !SceneGroupTrackScope ? controller.SelectedSceneObject : null)) is { } sceneEntry)
        {
            DrawSceneObjectTrackMenu(sceneEntry, track);
        }
		else if (isolatedTracks && !SceneGroupTrackScope)
		{
			if (!FixedTrackScope && !cameraTrackScope && track != "special" && ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
			{
				state.ActorTrackOverview = true;
				pressedTrack = null;
			}
			DrawTrackContextMenu(track == "anim" ? "base_anim" : track, cameraTrackScope ? null : controller.SelectedActorWorkspaceEntry?.Id, hitId ?? track);
		}
		if (!FixedTrackScope && hitId != null && hitId.EndsWith("_main", StringComparison.Ordinal) && ImGui.IsItemActivated())
		{
			pressedTrack = track;
			trackPressPosition = ImGui.GetIO().MousePos;
			trackPressTime = ImGui.GetTime();
			isTrackDragging = false;
		}
        var playbackEntry = laneEntry ?? (SceneObjectTrackScope && !SceneGroupTrackScope ? controller.SelectedSceneObject : null);
        if (track != "world" && (playbackEntry != null || !SceneGroupTrackScope && !SceneObjectTrackScope &&
            isolatedTracks && (cameraTrackScope || controller.SelectedActorWorkspaceEntry != null)))
        {
            // Compact dash: neutral while enabled, red while muted; editing stays available.
            Vector2 buttonPosition=new(num3+TrackLabelWidth-24*VisualScale,num-9*VisualScale);
            Vector2 buttonSize=new(18*VisualScale);
            ImGui.SetCursorScreenPos(buttonPosition);
            bool enabled=playbackEntry != null
                ? !playbackEntry.DisabledTracks.Contains(track)
                : cameraTrackScope ? controller.IsCameraTrackEnabled(track) : controller.IsActorTrackEnabled(controller.SelectedActorWorkspaceEntry.Id,track);
            if (ImGui.InvisibleButton("##lane_enabled_" + (hitId ?? track), buttonSize))
            {
                enabled = !enabled;
                if (playbackEntry != null)
                    controller.SetSceneObjectTrackEnabled(playbackEntry.Id, track, enabled);
                else if (cameraTrackScope) controller.SetCameraTrackEnabled(track, enabled);
                else controller.SetActorTrackEnabled(controller.SelectedActorWorkspaceEntry.Id, track, enabled);
            }
            if(ImGui.IsItemHovered()||ImGui.IsItemActive())windowDrawList.AddRectFilled(buttonPosition,buttonPosition+buttonSize,ImGui.GetColorU32(ImGui.IsItemActive()?ImGuiCol.ButtonActive:ImGuiCol.ButtonHovered),3*VisualScale);
            uint toggleColor=ImGui.GetColorU32(enabled?new Vector4(.75f,.75f,.78f,1):new Vector4(1,.23f,.28f,1));
            Vector2 center=buttonPosition+buttonSize*.5f;
            windowDrawList.AddLine(center-new Vector2(4*VisualScale,0),center+new Vector2(4*VisualScale,0),toggleColor,1.5f*VisualScale);
            if (ImGui.IsItemHovered())
            {
                bool animationTrack = !cameraTrackScope && track is "anim" or "blend" or "lip";
                ImGui.SetTooltip(enabled
                    ? UiText.T("停用播放，仍可编辑关键帧。", "Disable playback; keyframes remain editable.")
                    : animationTrack
                        ? UiText.T("自动播放已停用。拖动播放头可预览支持的动作。", "Playback disabled. Drag the playhead to preview supported animations.")
                        : UiText.T("启用此轨道。", "Enable this track."));
            }
        }
	}

	private void DrawKey(string id, string track, int index, string token, Vector2 origin, float yOffset, float time, bool singleSelected, float duration, float pixelsPerSecond, Action onClick, IReadOnlyList<string>? group = null, SceneObjectEntry? sceneEntry = null, float halfHeight = 14f, bool paintOnly = false, (float? Previous, float? Next)? hitNeighbors = null,
		KeyframeInterpolationMode? rootInterpolation = null)
	{
		float directorTime = controller.ToDirectorTrackTime(track, time);
		float num = origin.X + TrackLabelWidth + Math.Clamp(directorTime, 0f, duration) * pixelsPerSecond;
		float num2 = origin.Y + yOffset;
		float num3 = StickyLabelX(origin) + TrackLabelWidth;
		if (num + (8f * VisualScale) <= num3 || num - (8f * VisualScale) >= ImGui.GetWindowPos().X + ImGui.GetWindowSize().X)
		{
			return;
		}
        bool selected=singleSelected||state.SelectedTimelineKeys.Contains(token);
        bool muted=sceneEntry != null ? sceneEntry.DisabledTracks.Contains(track) :
            SceneObjectTrackScope && !SceneGroupTrackScope ? controller.SelectedSceneObject?.DisabledTracks.Contains(track) == true :
            !SceneGroupTrackScope&&(cameraTrackScope?!controller.IsCameraTrackEnabled(track):controller.SelectedActorWorkspaceEntry is {} mutedActor&&!controller.IsActorTrackEnabled(mutedActor.Id,track));
		uint colorU = muted?ImGui.GetColorU32(new Vector4(.48f,.48f,.50f,.85f)):ImGui.GetColorU32(selected ? ImGuiCol.PlotHistogramHovered : ImGuiCol.PlotHistogram);
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		Vector2 vector = new Vector2(Math.Max(num - (8f * VisualScale), num3), num2 - (halfHeight * VisualScale));
		Vector2 vector2 = new Vector2(num + (8f * VisualScale), num2 + (halfHeight * VisualScale));
		windowDrawList.PushClipRect(new Vector2(num3, num2 - (16f * VisualScale)), new Vector2(ImGui.GetWindowPos().X + ImGui.GetWindowSize().X, num2 + (16f * VisualScale)), intersectWithCurrentClipRect: true);
		// Restore the R30/R37 readable 16px ROOT KEY BOXES.
		// The R38 root-specific diamond width was reduced to as little as 0.5px
		// for dense tracks, making a real key almost impossible to locate or click.
		windowDrawList.AddRectFilled(vector, vector2, colorU, 3f * VisualScale);
		if (rootInterpolation == KeyframeInterpolationMode.Cut)
		{
			// Keep the meaning of an explicit hard cut without replacing
			// the entire grab box with a tiny, different shape.
			windowDrawList.AddLine(new(num, vector.Y + 2f * VisualScale),
				new(num, vector2.Y - 2f * VisualScale),
				ImGui.GetColorU32(new Vector4(1f, .74f, .2f, 1f)), 2f * VisualScale);
		}
		if (muted && selected)
			windowDrawList.AddRect(vector, vector2,
				ImGui.GetColorU32(new Vector4(.35f, .75f, 1, 1)),
				3 * VisualScale, ImDrawFlags.None, 1.5f * VisualScale);
		windowDrawList.PopClipRect();
		if (group == null) keyHits.Add(new TimelineKeyHit(token, vector, vector2, directorTime, IsRoute: track is "root" or "camera"));
		else foreach (string member in group) keyHits.Add(new TimelineKeyHit(member, vector, vector2, directorTime));
        if (paintOnly) return;
		// Preserve the drawn marks and box selection. Split overlapping mouse targets at their midpoints.
		var hitMin = vector;
		float hitRight = vector2.X;
		// Keep the full root grab area for dense recordings. When adjacent raw
		// times share one ruler coordinate, give each key one side of the box.
		if (hitNeighbors is { } neighbors)
		{
			if (neighbors.Previous is { } previous && previous < time && SplitHitWith(previous))
				hitMin.X = Math.Max(hitMin.X, NeighborMidpoint(previous));
			if (neighbors.Next is { } next && next > time && SplitHitWith(next))
				hitRight = Math.Min(hitRight, NeighborMidpoint(next));
		}
		float hitWidth = hitNeighbors.HasValue ? hitRight - hitMin.X : Math.Max(1f, hitRight - hitMin.X);
		if (hitWidth <= 0) return;
		ImGui.SetCursorScreenPos(hitMin);
		ImGui.InvisibleButton(id, new Vector2(hitWidth, 2f * halfHeight * VisualScale));
		bool activated = ImGui.IsItemActivated();
		bool active = ImGui.IsItemActive();
		if (rootInterpolation is { } kind && ImGui.IsItemHovered())
			ImGui.SetTooltip($"{directorTime:0.000}s  " + (kind == KeyframeInterpolationMode.Cut
				? UiText.T("切换", "Cut", "切り替え") : UiText.T("平滑移动", "Smooth", "滑らかに移動")));
		ImGui.SetItemAllowOverlap();
		DrawKeyContextMenu(token,id,track,directorTime,group,sceneEntry?.Id, ActorBoneLanes.IsLane(track) || track == "root" || TimelineController.IsCameraKeyLane(track) ? time : null);
		if (active && !OwnsTimelineGroupPointer && !state.IsKeyframeDragging && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 3f * VisualScale))
			BeginKeyframeDrag(ImGui.GetID(id), track, index, token, directorTime, SelectAtDirectorTime, group);
		if (!activated || OwnsTimelineGroupPointer)
		{
			return;
		}
		bool flag2 = DirectorInput.IsShiftDown();
		bool flag3 = DirectorInput.IsCtrlDown();
		state.ActiveTimelineTrack = track;
		if (flag2 && state.LastTimelineSelectionTrack == (sceneEntry == null ? track : track + ":" + sceneEntry.Id) && state.LastTimelineSelectionIndex >= 0)
		{
			var range = sceneEntry == null
				? GetTrackRangeTokens(track, state.LastTimelineSelectionIndex, index)
				: SceneObjectRangeTokens(track, Math.Min(state.LastTimelineSelectionIndex, index),
					Math.Max(state.LastTimelineSelectionIndex, index), sceneEntry);
			foreach (string trackRangeToken in range)
			{
				state.SelectedTimelineKeys.Add(trackRangeToken);
			}
		}
		else if (flag2)
		{
			AddSelection();
		}
		else if (flag3)
		{
			ToggleTimelineKey(token, group);
		}
		else
		{
			// A press on a selected key is also the start of a group drag.
			// Retain the box/range selection until dragging has consumed it.
			if (!state.SelectedTimelineKeys.Contains(token))
			{
				state.ClearTimelineKeySelection();
				controller.ClearTimelineKeySelection();
				AddSelection();
			}
		}
		state.LastTimelineSelectionTrack = sceneEntry == null ? track : track + ":" + sceneEntry.Id;
		state.LastTimelineSelectionIndex = index;
		SelectAtDirectorTime();
		if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
		{
			editKeyTime = editKeyAnchor = directorTime;
			editTimeKeys.Clear();editTimeKeys.UnionWith(state.SelectedTimelineKeys);
			ImGui.OpenPopup("timeline_key_time");
		}
		float NeighborMidpoint(float neighbor)
		{
			float neighborTime = Math.Clamp(controller.ToDirectorTrackTime(track, neighbor), 0f, duration);
			float neighborX = origin.X + TrackLabelWidth + neighborTime * pixelsPerSecond;
			return (num + neighborX) * .5f;
		}

		void AddSelection()
		{
			if (group == null) state.SelectedTimelineKeys.Add(token);
			else state.SelectedTimelineKeys.UnionWith(group);
		}

		bool SplitHitWith(float neighbor) => rootInterpolation == null ||
			controller.ToDirectorTrackTime(track, neighbor) == directorTime;

		void SelectAtDirectorTime()
		{
			onClick();
			if (ActorBoneLanes.IsLane(track) || track == "root")
			{
				if (controller.IsActorRecording || controller.IsActorWorkspaceRecording) return;
				if (HasMixedPoseSelection(token) && controller.PreviewPoseMarker(state.SelectedTimelineKeys, token, directorTime)) return;
			}
			if (ActorBoneLanes.IsLane(track)) controller.SeekActorBoneKey(time);
			else if (track == "root") controller.SetActorRootKeyCursor(time);
			else if (TimelineController.IsCameraKeyLane(track)) controller.SetCameraCurrentTime(time, evaluate: false);
			else controller.SetDirectorCurrentTime(directorTime, evaluate: sceneEntry != null || SceneObjectTrackScope && !SceneGroupTrackScope);
		}
	}

	private bool HasMixedPoseSelection(string token) => state.SelectedTimelineKeys.Contains(token) &&
		TimelineController.IsPoseKeySelection(state.SelectedTimelineKeys, out bool hasRoots) && hasRoots;

	private void BeginKeyframeDrag(uint widget, string track, int index, string token, float directorTime, Action onClick,
		IReadOnlyList<string>? group)
	{
		draggedKeyframeWidget = widget;
		state.IsKeyframeDragging = true;
		state.IsTimelineScrubbing = false;
		state.IsBoxSelecting = false;
		state.KeyframeDragMoved = false;
		state.KeyframeDragUndoStarted = false;
		state.KeyframeDragStartMouse = ImGui.GetMousePos() - ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f);
		state.KeyframeDragAppliedSeconds = 0f;
		state.KeyframeDragAnchorTime = directorTime;
		state.DraggedTimelineKeys.Clear();
		if (!state.SelectedTimelineKeys.Contains(token))
		{
			state.SelectedTimelineKeys.Clear();
			if (group == null) state.SelectedTimelineKeys.Add(token);
			else state.SelectedTimelineKeys.UnionWith(group);
			state.ActiveTimelineTrack = track;
			state.LastTimelineSelectionTrack = track;
			state.LastTimelineSelectionIndex = index;
			onClick();
		}
		// Membership stays fixed throughout the gesture, including when unrelated keys share its time.
		state.DraggedTimelineKeys.UnionWith(controller.ResolveTimelineKeyMoveIds(state.SelectedTimelineKeys));
		draggedBoneMarker = (ActorBoneLanes.IsLane(track) || track == "root") && TimelineController.IsPoseKeySelection(state.DraggedTimelineKeys) ? token : null;
		poseMarkerDrag = draggedBoneMarker == null ? null : controller.BeginPoseMarkerDrag(state.DraggedTimelineKeys, token, directorTime);
		state.KeyframeDragMinimumTime = controller.MinimumTimelineKeyTime(state.DraggedTimelineKeys);
	}

	private void ContinueKeyframeDrag(float pixelsPerSecond)
	{
		if (!state.IsKeyframeDragging || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
		// The grabbed marker can leave the visible timeline while the same mouse press is held.
		ImGuiP.KeepAliveID(draggedKeyframeWidget);
		if (!ImGui.IsMousePosValid()) return;
		float target = state.KeyframeDragAnchorTime + (ImGui.GetMousePos().X - state.KeyframeDragStartMouse.X) / pixelsPerSecond;
		target = SnapAnimationEnd(target, pixelsPerSecond,state.DraggedTimelineKeys);
		float delta = Math.Max(target-state.KeyframeDragAnchorTime,-state.KeyframeDragMinimumTime);
		float num = delta-state.KeyframeDragAppliedSeconds;
		if (!(Math.Abs(num) < 0.001f))
		{
			bool moved = poseMarkerDrag != null && draggedBoneMarker != null
				? poseMarkerDrag.Move(controller, state.DraggedTimelineKeys, draggedBoneMarker, delta, !state.KeyframeDragUndoStarted)
				: controller.MoveResolvedTimelineKeys(state.DraggedTimelineKeys, num, !state.KeyframeDragUndoStarted);
			if (!moved) return;
			state.KeyframeDragUndoStarted = true;
			state.KeyframeDragAppliedSeconds += num;
			state.KeyframeDragMoved = true;
		}
	}

	private void HandleKeyframeDragRelease()
	{
		if (!state.IsKeyframeDragging || ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
		if (state.KeyframeDragMoved && draggedBoneMarker == null && !controller.IsActorRecording &&
            !controller.IsActorWorkspaceRecording && !state.DraggedTimelineKeys.Any(TimelineController.IsWorldTimingKey))
			controller.SetDirectorCurrentTime(Math.Max(0f, controller.DirectorCurrentTime + state.KeyframeDragAppliedSeconds), evaluate: true);
		ClearKeyframeDrag();
	}

	private void ClearKeyframeDrag()
	{
		draggedKeyframeWidget = 0;
		draggedBoneMarker = null;
		poseMarkerDrag = null;
		state.IsKeyframeDragging = false;
		state.KeyframeDragUndoStarted = false;
		state.KeyframeDragAppliedSeconds = 0f;
		state.DraggedTimelineKeys.Clear();
	}

	private IEnumerable<string> GetTrackRangeTokens(string track, int startIndex, int endIndex)
	{
		int num = Math.Min(startIndex, endIndex);
		int num2 = Math.Max(startIndex, endIndex);
		if (TimelineController.TrackParameter(track) is { } channel) return ParameterRangeTokens(channel, num, num2);
		return track switch
		{
			"world" or "environment" => controller.WorldTimeline.Keyframes.Where(x => x.IsEnvironmentLane == (track == "environment"))
				.Skip(num).Take(num2 - num + 1).Select(x => TimelineKeyId("world", x.Id)),
            "scene-transform" or "scene-cue" or TimelineController.ScenePartLane => SceneObjectRangeTokens(track, num, num2),
			"camera" => from x in controller.CameraTimeline.Keyframes.Skip(num).Take(num2 - num + 1)
				select TimelineKeyId("camera", x.Id), 
			"lens" => from x in controller.CameraTimeline.LensKeyframes.Skip(num).Take(num2 - num + 1)
				select TimelineKeyId("lens", x.Id), 
			"fov" => from x in controller.CameraTimeline.FovKeyframes.Skip(num).Take(num2 - num + 1)
				select TimelineKeyId("fov", x.Id), 
			"distance" => from x in controller.CameraTimeline.DistanceKeyframes.Skip(num).Take(num2 - num + 1)
				select TimelineKeyId("distance", x.Id), 
			"dof" => from x in controller.CameraTimeline.DofKeyframes.Skip(num).Take(num2 - num + 1)
				select TimelineKeyId("dof", x.Id), 
			"root" => GetActorRootRangeTokens(num, num2), 
			"anim" => GetActorAnimationRangeTokens(num, num2), 
			"blend" => GetActorBlendRangeTokens(num, num2),
			"lip" => GetActorLipRangeTokens(num, num2), 
			"gaze" => GetActorGazeRangeTokens(num, num2), 
			"native_eye" => GetNativeEyeRangeTokens(num, num2), 
			"race" => GetActorRaceRangeTokens(num,num2),
			ActorBoneLanes.Body or ActorBoneLanes.Face or ActorBoneLanes.Rendered => GetActorBoneRangeTokens(track, num, num2),
			"vfx" => GetActorVfxRangeTokens(num, num2), 
			_ => Array.Empty<string>(), 
		};
	}

	private IEnumerable<string> GetActorRootRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return rootKeys.Refresh(VisibleActorEntries, static a => a.RootTimeline.Keyframes, static k => k.Time)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "root", r.Key.Id));
		return controller.ActorTimeline.Keyframes.Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("root", k.Id));
	}

	private IEnumerable<string> GetActorAnimationRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return animationKeys.RefreshFiltered(VisibleActorEntries, static a => a.AnimationTimeline.Keyframes, static k => k.Time, static k => !k.Blend)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "anim", r.Key.Id));
		return controller.ActorAnimationTimeline.Keyframes.Where(k => !k.Blend).Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("anim", k.Id));
	}

	private IEnumerable<string> GetActorLipRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return lipKeys.Refresh(VisibleActorEntries, static a => a.AnimationTimeline.LipKeyframes, static k => k.Time)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "lip", r.Key.Id));
		return controller.ActorAnimationTimeline.LipKeyframes.Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("lip", k.Id));
	}

	private IEnumerable<string> GetActorGazeRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return gazeKeys.Refresh(VisibleActorEntries, static a => a.AnimationTimeline.GazeKeyframes, static k => k.Time)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "gaze", r.Key.Id));
		return controller.ActorAnimationTimeline.GazeKeyframes.Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("gaze", k.Id));
	}

	private IEnumerable<string> GetNativeEyeRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return nativeEyeKeys.Refresh(VisibleActorEntries, static a => a.AnimationTimeline.NativeEyeKeyframes, static k => k.Time)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "native_eye", r.Key.Id));
		return controller.ActorAnimationTimeline.NativeEyeKeyframes.Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("native_eye", k.Id));
	}

	private IEnumerable<string> GetActorVfxRangeTokens(int min, int max)
	{
		if (VisibleActorEntries.Count > 0)
			return vfxKeys.Refresh(VisibleActorEntries, static a => a.AnimationTimeline.VfxEvents, static k => k.Time)
				.Skip(min).Take(max - min + 1).Select(r => ActorKeyToken(r.Entry.Id, "vfx", r.Key.Id));
		return controller.ActorAnimationTimeline.VfxEvents.Skip(min).Take(max - min + 1).Select(k => TimelineKeyId("vfx", k.Id));
	}

	private void HandleBoxSelectAndScrub(Vector2 origin, float width, float duration, float pixelsPerSecond)
	{
		if (canvasInteractionId == 0 && ImGui.GetIO().MousePos.X < StickyLabelX(origin) + TrackLabelWidth &&
		    IsOverTrackSummary(origin, ImGui.GetIO().MousePos.Y) &&
		    !(DirectorInput.IsShiftDown() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))) return;
		HandleCanvasInteraction("main_timeline_canvas", origin, width, duration, pixelsPerSecond, VisibleTrackHeight,
			TrackAtMainTimelineY, SceneGroupTrackScope ? y => ActivateSceneGroupRow(y - ReferenceAudioRowHeight - TrackSummaryHeight) : null,
			keepScopeOnScrub: SceneGroupTrackScope);
	}

	private void SetPlayheadFromMouse(float mouseX, float left, float duration, float pixelsPerSecond)
	{
		float time = EditorPointerTime(mouseX,left,duration,pixelsPerSecond);
		controller.SetDirectorCurrentTime(time, evaluate: true);
	}

	private void DrawSelectionRect(Vector2 start, Vector2 end)
	{
		ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
		Vector2 pMin = Vector2.Min(start, end);
		Vector2 pMax = Vector2.Max(start, end);
		uint colorU = ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 0.16f));
		uint colorU2 = ImGui.GetColorU32(new Vector4(0.25f, 0.68f, 1f, 0.9f));
		windowDrawList.AddRectFilled(pMin, pMax, colorU);
		windowDrawList.AddRect(pMin, pMax, colorU2);
	}

	private bool CaptureTimelineCanvas(string id, Vector2 min, Vector2 max, bool overKey)
	{
		if (overKey && !state.IsBoxSelecting && !state.IsTimelineScrubbing)
		{
			return false;
		}
		Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
		ImGui.SetCursorScreenPos(min);
		ImGui.InvisibleButton(id, new Vector2(Math.Max(1f, max.X - min.X), Math.Max(1f, max.Y - min.Y)));
		bool result = ImGui.IsItemHovered() || ImGui.IsItemActive();
		ImGui.SetCursorScreenPos(cursorScreenPos);
		return result;
	}

	private void ClearTimelineSelection()
	{
		state.ClearTimelineKeySelection();
		controller.ClearTimelineKeySelection();
	}

	private void HandleCameraLensPartitionBlankClick(Vector2 origin, float width, float duration, float pixelsPerSecond, float contentHeight)
	{
		HandlePartitionBlankClick(origin, width, duration, pixelsPerSecond, contentHeight, (float localY) =>
		{
			if (Math.Abs(localY - 50f) <= 18f)
			{
				return "fov";
			}
			return (!(Math.Abs(localY - 88f) <= 18f)) ? null : "distance";
		});
	}

	private void HandleActorAnimationPartitionBlankClick(Vector2 origin, float width, float duration, float pixelsPerSecond, IReadOnlyList<uint> visibleSlots, float rowHeight, float contentHeight)
	{
		HandlePartitionBlankClick(origin, width, duration, pixelsPerSecond, contentHeight, (float localY) =>
		{
			for (int i = 0; i < visibleSlots.Count; i++)
			{
				float num = 58f + (float)i * rowHeight;
				if (Math.Abs(localY - num) <= rowHeight * 0.5f)
				{
					return "anim";
				}
			}
			return (string?)null;
		}, (float localY) =>
		{
			for (int i = 0; i < visibleSlots.Count; i++)
			{
				float num = 58f + (float)i * rowHeight;
				if (Math.Abs(localY - num) <= rowHeight * 0.5f)
				{
					controller.SetManualActorAnimationSlot(visibleSlots[i]);
					break;
				}
			}
		});
	}

	private void HandlePartitionBlankClick(Vector2 origin, float width, float duration, float pixelsPerSecond, float contentHeight, Func<float, string?> trackAtY, Action<float>? onActivate = null)
	{
		HandleCanvasInteraction("partition_timeline_canvas", origin, width, duration, pixelsPerSecond, contentHeight, trackAtY, onActivate);
	}

	private void HandleCanvasInteraction(string id, Vector2 origin, float width, float duration, float pixelsPerSecond,
		float height, Func<float, string?> trackAtY, Action<float>? onActivate = null, bool keepScopeOnScrub = false)
	{
		if (timelineKeyGroupHandledPointer) return;
		uint iD = ImGui.GetID(id);
		if (state.IsKeyframeDragging || (canvasInteractionId != 0 && canvasInteractionId != iD))
		{
			return;
		}
		float num = origin.X + TrackLabelWidth;
		Vector2 min = new Vector2(Math.Max(num, StickyLabelX(origin) + TrackLabelWidth), origin.Y + (24f * VisualScale));
		Vector2 max = new Vector2(num + Math.Max(width - TrackLabelWidth, duration * pixelsPerSecond), origin.Y + height - (4f * VisualScale));
		Vector2 mouse = ImGui.GetIO().MousePos;
		bool flag = keyHits.Any((TimelineKeyHit hit) => hit.Contains(mouse));
		bool flag2 = CaptureTimelineCanvas(id, min, max, flag);
        HandleBlankTrackMenu(origin,mouse,min,max,num,duration,pixelsPerSecond,flag,trackAtY,onActivate);
		if (((canvasInteractionId == 0) & flag2) && !flag && Contains(mouse, min, max) && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
		{
			canvasInteractionId = iD;
			state.IsBoxSelecting = DirectorInput.IsShiftDown();
			state.IsTimelineScrubbing = !state.IsBoxSelecting;
			DirectorConsoleState directorConsoleState = state;
			Vector2 boxSelectStart = (state.BoxSelectEnd = mouse);
			directorConsoleState.BoxSelectStart = boxSelectStart;
			if (state.IsTimelineScrubbing)
			{
				if (!keepScopeOnScrub)
				{
					string? text = trackAtY(mouse.Y - origin.Y);
					if (text != null) state.ActiveTimelineTrack = text;
					onActivate?.Invoke(mouse.Y - origin.Y);
				}
				if (!DirectorInput.IsCtrlDown())
				{
					ClearTimelineSelection();
				}
			}
		}
		if (canvasInteractionId != iD)
		{
			return;
		}
		state.BoxSelectEnd = mouse;
		if (state.IsTimelineScrubbing)
		{
			SetPlayheadFromMouse(mouse.X, num, duration, pixelsPerSecond);
		}
		if (state.IsBoxSelecting)
		{
			DrawSelectionRect(state.BoxSelectStart, mouse);
		}
		if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
		{
			return;
		}
		if (state.IsBoxSelecting && Vector2.Distance(state.BoxSelectStart, mouse) >= (4f * VisualScale))
		{
			Vector2 rectMin = Vector2.Min(state.BoxSelectStart, mouse);
			Vector2 rectMax = Vector2.Max(state.BoxSelectStart, mouse);
			foreach (TimelineKeyHit item in keyHits.Where((TimelineKeyHit hit) => hit.Intersects(rectMin, rectMax)))
			{
				state.SelectedTimelineKeys.Add(item.Id);
			}
		}
		canvasInteractionId = 0u;
		state.IsBoxSelecting = false;
		state.IsTimelineScrubbing = false;
	}

	private string? TrackAtMainTimelineY(float localY)
	{
		localY -= ReferenceAudioRowHeight + TrackSummaryHeight;
		return state.BoneWorkspace
		? (localY / VisualScale) switch
		{
			>= 42 and < 82 => ActorBoneLanes.Body,
			>= 82 and < 122 => ActorBoneLanes.Face,
			>= 122 and < 162 => ActorBoneLanes.Rendered,
			_ => null
		}
		: SceneGroupTrackScope ? SceneGroupTrackAtY(localY) : SceneObjectTrackScope ? SceneObjectTrackAtY(localY) : ShowActorOverview ? null : trackLayout.TrackAt(localY);
	}

	private void HandleTrackReorder(Vector2 origin)
	{
		if (pressedTrack == null) return;
		Vector2 mouse = ImGui.GetIO().MousePos;
		if (ImGui.GetTime() - trackPressTime >= 0.18 && Vector2.Distance(mouse, trackPressPosition) >= 6f)
			isTrackDragging = true;
		string? target = trackLayout.RowAt(mouse.Y - origin.Y);
		float labelX = StickyLabelX(origin);
		bool overLabels = mouse.X >= labelX && mouse.X < labelX + TrackLabelWidth;
		if (isTrackDragging && target != null && overLabels)
		{
			float y = origin.Y + trackLayout.Y(target) + (trackLayout.Y(pressedTrack) < trackLayout.Y(target) ? (18f * VisualScale) : -(18f * VisualScale));
			ImGui.GetWindowDrawList().AddLine(new Vector2(labelX, y), new Vector2(labelX + TrackLabelWidth, y), ImGui.GetColorU32(ImGuiCol.PlotHistogramHovered), 3f);
			if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) trackLayout.Move(pressedTrack, target);
		}
		if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
		{
			pressedTrack = null;
			isTrackDragging = false;
		}
	}

	private bool TrackMatchesActive(string track)
	{
		bool flag = track == state.ActiveTimelineTrack;
		if (!flag)
		{
			bool flag2 = track == "lens";
			if (flag2)
			{
				string activeTimelineTrack = state.ActiveTimelineTrack;
				flag2 = ((activeTimelineTrack == "fov" || activeTimelineTrack == "distance") ? true : false);
			}
			flag = flag2;
		}
		return flag;
	}

	private static float StickyLabelX(Vector2 origin)
	{
		return origin.X + ImGui.GetScrollX();
	}

	private uint StickyLabelBackground()
	{
		return ImGui.GetColorU32(new Vector4(0.06f, 0.06f, 0.08f, fullscreenBackground?UiLayout.Current.StudioBackgroundOpacity:.96f));
	}

	private bool IsInStickyLabelColumn(Vector2 origin, Vector2 mouse, float height)
	{
		float num = StickyLabelX(origin);
		if (mouse.X >= num && mouse.X <= num + TrackLabelWidth && mouse.Y >= origin.Y)
		{
			return mouse.Y <= origin.Y + height;
		}
		return false;
	}

	private static float ChooseTick(float duration, float zoom)
	{
		float num;
		if (duration <= 5f)
		{
			num = 0.5f;
		}
		else if (duration <= 20f)
		{
			num = 1f;
		}
		else
		{
			num = ((duration <= 80f) ? 5f : 10f);
		}
		if (zoom < 0.35f)
		{
			return num * 4f;
		}
		if (zoom < 0.65f)
		{
			return num * 2f;
		}
		if (zoom > 2.5f)
		{
			return num * 0.25f;
		}
		if (zoom > 1.5f)
		{
			return num * 0.5f;
		}
		return num;
	}

	private float GetPixelsPerSecond()
	{
		state.TimelineZoom = Math.Clamp(state.TimelineZoom, 0.2f, 4f);
		return 160f * state.TimelineZoom * VisualScale;
	}

	private void HandleMouseWheelScroll(bool mainTimeline = false)
	{
		if (!ImGui.IsWindowHovered())
		{
			return;
		}
		float mouseWheel = ImGui.GetIO().MouseWheel;
		if (Math.Abs(mouseWheel) <= 0.001f)
		{
			return;
		}
		if (ImGui.GetIO().KeyAlt || ImGui.GetIO().KeyCtrl)
		{
			if (OwnsTimelineGroupPointer || state.IsKeyframeDragging || state.IsBoxSelecting || pressedTrack != null) return;
			float oldScale = VisualScale, oldPixels = GetPixelsPerSecond(), oldLabel = TrackLabelWidth;
			float mouseX = ImGui.GetIO().MousePos.X - ImGui.GetWindowPos().X - ImGui.GetStyle().WindowPadding.X;
			float anchorTime = Math.Max(0, ImGui.GetScrollX() + mouseX - oldLabel) / oldPixels;
			state.ZoomTimeline(mouseWheel, uniform: ImGui.GetIO().KeyAlt && isolatedTracks);
			float newPixels = GetPixelsPerSecond();
			float scroll = mouseX < oldLabel ? ImGui.GetScrollX() * newPixels / oldPixels : Math.Max(0, TrackLabelWidth + anchorTime * newPixels - mouseX);
			ImGui.SetScrollX(scroll);
			if (oldScale != VisualScale)
			{
				float mouseY = ImGui.GetIO().MousePos.Y - ImGui.GetWindowPos().Y;
				ImGui.SetScrollY(Math.Max(0, (ImGui.GetScrollY() + mouseY) * VisualScale / oldScale - mouseY));
			}
			if (mainTimeline) { state.TimelineScrollSeconds = scroll / newPixels; }
		}
		else
		{
			float scroll = Math.Clamp(ImGui.GetScrollX() - mouseWheel * 160f, 0, ImGui.GetScrollMaxX());
			ImGui.SetScrollX(scroll);
			if (mainTimeline) { state.TimelineScrollSeconds = scroll / GetPixelsPerSecond(); }
		}
	}

	private static bool Button(string label, bool enabled)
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

	private static string TimelineKeyId(string track, string id)
	{
		return track + ":" + id;
	}

	private static bool Contains(Vector2 point, Vector2 min, Vector2 max)
	{
		if (point.X >= min.X && point.X <= max.X && point.Y >= min.Y)
		{
			return point.Y <= max.Y;
		}
		return false;
	}

	private void DrawCameraDofTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("dof"), UiText.T("相机景深/对焦", "Camera DoF/Focus", "被写界深度・ピント"), pixelsPerSecond, "dof", "camera_dof_main");
		for (int i = 0; i < controller.CameraTimeline.DofKeyframes.Count; i++)
		{
			CameraDofKeyframe key = controller.CameraTimeline.DofKeyframes[i];
			string token = TimelineKeyId("dof", key.Id);
			DrawKey(token, "dof", i, token, origin, trackLayout.Y("dof"), key.Time, i == state.SelectedCameraDofKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedCameraDofKeyIndex = i;
				state.Selection = DirectorSelectionKind.Camera;
				controller.SelectCameraDofKeyframe(i, controller.CameraDofState.PreviewOnSelect);
			}, hitNeighbors: NeighborTimes(controller.CameraTimeline.DofKeyframes, i, static item => item.Time));
		}
	}

	private void DrawActorVfxTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, trackLayout.Y("vfx"), UiText.T("角色 VFX 事件", "Actor VFX Event"), pixelsPerSecond, "vfx", "actor_vfx_main");
		if (VisibleActorEntries.Count > 0)
		{
			var list = vfxKeys.Refresh(VisibleActorEntries, static entry => entry.AnimationTimeline.VfxEvents, static key => key.Time);
			for (int num = 0; num < list.Count; num++)
			{
				var item = list[num];
				string token = ActorKeyToken(item.Entry.Id, "vfx", item.Key.Id);
				DrawKey($"actor_workspace_vfx_key_{item.Entry.Id}_{item.Index}", "vfx", num, token, origin, trackLayout.Y("vfx"), item.Key.Time, singleSelected: false, duration, pixelsPerSecond, () =>
				{
					state.SelectedActorVfxKeyIndex = item.Index;
					state.Selection = DirectorSelectionKind.Actor;
					state.SelectedActorId = item.Entry.Id;
					controller.SelectActorWorkspaceEntry(item.Entry.Id);
					controller.SelectActorVfxKeyframe(item.Index, preview: false);
					controller.SetDirectorCurrentTime(item.Key.Time, evaluate: false);
				});
			}
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = controller.SelectedActorWorkspaceEntry;
		List<ActorVfxEventKeyframe> list2 = (controller.IsActorAnimationRecording ? controller.ActorAnimationTimeline.VfxEvents : (selectedActorWorkspaceEntry?.AnimationTimeline.VfxEvents ?? controller.ActorAnimationTimeline.VfxEvents));
		for (int i = 0; i < list2.Count; i++)
		{
			ActorVfxEventKeyframe key = list2[i];
			string token2 = TimelineKeyId("vfx", key.Id);
			DrawKey($"actor_vfx_key_{i}", "vfx", i, token2, origin, trackLayout.Y("vfx"), key.Time, i == state.SelectedActorVfxKeyIndex, duration, pixelsPerSecond, () =>
			{
				state.SelectedActorVfxKeyIndex = i;
				controller.SelectActorVfxKeyframe(i, preview: false);
				controller.SetDirectorCurrentTime(key.Time, evaluate: false);
			});
		}
	}
}
