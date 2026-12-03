using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
	private void DrawWorldTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawTrackBase(origin, 62f * VisualScale, UiText.T("天气 / 时间", "Weather / Time", "天候・時刻"), pixelsPerSecond, "world", "world",
			() => state.Selection = DirectorSelectionKind.World);
		for (int i = 0; i < controller.WorldTimeline.Keyframes.Count; i++)
		{
			var key = controller.WorldTimeline.Keyframes[i];
			DrawKey("world_key_" + key.Id, "world", i, "world:" + key.Id, origin, 62 * VisualScale, key.Time,
				controller.SelectedWorldKeyId == key.Id, duration, pixelsPerSecond,
				() => { state.Selection = DirectorSelectionKind.World; controller.SelectWorldKey(key.Id); controller.SetDirectorCurrentTime(key.Time, false); });
			if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{key.Time:0.000}s | Weather {key.WeatherId} | {key.MinuteOfDay / 60:00}:{key.MinuteOfDay % 60:00} | {key.TimeSpeed:0.###}");
		}
	}
}
