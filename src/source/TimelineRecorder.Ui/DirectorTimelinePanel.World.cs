using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
	private void DrawWorldTrack(Vector2 origin, float duration, float pixelsPerSecond)
	{
		DrawLane("world", UiText.T("天气 / 时间", "Weather / Time", "天候・時刻"), 62, environment: false);
		DrawLane("environment", UiText.T("环境编辑器", "Environment Editor", "環境エディター"), 102, environment: true);

		void DrawLane(string track, string label, float center, bool environment)
		{
			float y = center * VisualScale;
			DrawTrackBase(origin, y, label, pixelsPerSecond, track, track, () => state.Selection = DirectorSelectionKind.World);
			int index = 0;
			foreach (var key in controller.WorldTimeline.Keyframes)
			{
				if (key.IsEnvironmentLane != environment) continue;
				DrawKey("world_key_" + key.Id, track, index++, "world:" + key.Id, origin, y, key.Time,
					controller.SelectedWorldKeyId == key.Id, duration, pixelsPerSecond, () =>
					{
						state.Selection = DirectorSelectionKind.World;
						state.ActiveTimelineTrack = track;
						if (environment) controller.PreviewEnvironmentKey(key.Id);
						else controller.SelectWorldKey(key.Id);
					});
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(environment ? $"{label} · {key.Time:0.000}s" :
						$"{key.Time:0.000}s | Weather {key.WeatherId} | {key.MinuteOfDay / 60:00}:{key.MinuteOfDay % 60:00} | {key.TimeSpeed:0.###}");
			}
		}
	}
}
