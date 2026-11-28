using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
	private void DrawActorParameterTracks(Vector2 origin, float duration, float pixelsPerSecond)
	{
		string actorId = controller.SelectedActorWorkspaceEntry?.Id ?? "legacy";
		bool expanded = state.ExpandedSpecialActorIds.Contains(actorId);
		DrawTrackBase(origin, trackLayout.Y("special"), "    " + UiText.T("特殊动画", "Special Animation"), pixelsPerSecond, "special", "special_main", () =>
		{ if (isTrackDragging) return; if (expanded) state.ExpandedSpecialActorIds.Remove(actorId); else state.ExpandedSpecialActorIds.Add(actorId); });
		// Draw the fold mark as geometry, avoiding font fallback/missing glyphs.
		var draw = ImGui.GetWindowDrawList();
		float iconX = StickyLabelX(origin) + 8 * VisualScale;
		float iconY = origin.Y + trackLayout.Y("special");
		uint iconColor = ImGui.GetColorU32(ImGuiCol.Text);
		for (int line = -1; line <= 1; line++)
			draw.AddLine(new Vector2(iconX, iconY + line * 4 * VisualScale), new Vector2(iconX + 10 * VisualScale, iconY + line * 4 * VisualScale), iconColor, VisualScale);
		if (!expanded) return;
		foreach (var channel in Enum.GetValues<ActorParameterChannel>())
		{
			string track = TimelineController.ParameterTrack(channel); float y = trackLayout.Y(track);
			DrawTrackBase(origin, y, "  " + DirectorPropertiesPanel.ParameterLabel(channel), pixelsPerSecond, track, track + "_main");
			foreach (var actor in VisibleActorEntries)
			{
				var keys = actor.AnimationTimeline.ParameterKeyframes;
				int visibleIndex = 0;
				for (int i = 0; i < keys.Count; i++)
				{
					var key = keys[i]; if (key.Channel != channel) continue;
					DrawKey("param_key_" + actor.Id + key.Id, track, visibleIndex++, ActorKeyToken(actor.Id, "params", key.Id), origin, y, key.Time, false, duration, pixelsPerSecond,
						() => { controller.SelectActorWorkspaceEntry(actor.Id); controller.ManualParameter(channel).Value = key.Value; state.SelectedActorId = actor.Id; });
				}
			}
		}
	}
	private IEnumerable<string> ParameterRangeTokens(ActorParameterChannel channel, int min, int max) => VisibleActorEntries
		.SelectMany(a => a.AnimationTimeline.ParameterKeyframes.Where(k => k.Channel == channel).Select(k => (Actor: a, Key: k)))
		.OrderBy(row => row.Key.Time).Skip(min).Take(max - min + 1).Select(row => ActorKeyToken(row.Actor.Id, "params", row.Key.Id));
}
