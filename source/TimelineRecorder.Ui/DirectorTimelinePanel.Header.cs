using System.Numerics;
using Dalamud.Bindings.ImGui;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorTimelinePanel
{
	private void DrawTrackHeaderControls(Vector2 origin)
	{
		ImGui.SetWindowFontScale(VisualScale * .8f);
		ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(3, 2) * VisualScale);
		ImGui.SetCursorScreenPos(origin + new Vector2(42, 4) * VisualScale);
		if (!state.BoneWorkspace && state.Selection == DirectorSelectionKind.Actor && controller.SelectedActorWorkspaceEntry is { } actor)
		{
			if (ImGui.Button(state.ActorTrackOverview ? "↓##track_parent" : "↑##track_parent"))
			{
				state.ActorTrackOverview = !state.ActorTrackOverview;
				ClearTimelineSelection(); controller.ClearTimelineKeySelection();
			}
			if (ImGui.IsItemHovered()) ImGui.SetTooltip(state.ActorTrackOverview ? UiText.T("返回当前角色轨道", "Return to Actor Tracks") : UiText.T("上层轨道", "Parent Tracks"));
			ImGui.SameLine(0, 2 * VisualScale);
			bool loop = actor.LoopPlayback;
			if (ImGui.Checkbox("##track_actor_loop", ref loop)) controller.SetActorLoop(actor.Id, loop);
			if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("只循环当前角色，不影响其他角色。", "Loop this actor without rewinding other actors."));
			ImGui.SameLine(0, 2 * VisualScale);
		}
		if (!transport.IsFullscreenLayout)
		{
			if (ImGui.Button(UiText.T("排序", "Sort", "並べ替え") + "##track_header_sort")) state.RequestAutomaticTrackOrder = true;
			if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("自动排序", "Automatic Track Order", "トラックを自動整列"));
			ImGui.SameLine(0, 2 * VisualScale);
			if (ImGui.Button(UiText.T("清理", "Clear", "消去") + "##track_header_clear")) ImGui.OpenPopup("track_header_cleanup");
			if (ImGui.BeginPopup("track_header_cleanup"))
			{
				if (ImGui.MenuItem(UiText.T("清理当前轨道", "Clear Current Track", "現在のトラックを消去"), "", false, !state.ActorTrackOverview && controller.HasAnyTimelineKeyframes)) transport.ClearCurrentTimelineTrack();
				if (ImGui.MenuItem(UiText.T("清空全部轨道", "Clear All Tracks", "全トラックを消去"), "", false, controller.HasNonWorldTimelineKeyframes))
				{
					controller.ClearAllTimelineTracks(); ClearTimelineSelection(); controller.ClearTimelineKeySelection();
				}
				ImGui.EndPopup();
			}
		}
		if (TrackSummaryCount > 0)
		{
			float buttonSize = ImGui.GetFrameHeight();
			ImGui.SetCursorScreenPos(origin + new Vector2(TrackLabelWidth - buttonSize - 6f * VisualScale, 4f * VisualScale));
			if (ImGui.ArrowButton("##track_summary_fold", trackSummariesCollapsed ? ImGuiDir.Right : ImGuiDir.Down))
				trackSummariesCollapsed = !trackSummariesCollapsed;
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip(trackSummariesCollapsed ? UiText.T("展开缩略轨", "Expand Overview Tracks", "概要を展開") :
					UiText.T("折叠缩略轨", "Collapse Overview Tracks", "概要を折りたたむ"));
		}
		ImGui.PopStyleVar();
		ImGui.SetWindowFontScale(VisualScale);
	}
}
