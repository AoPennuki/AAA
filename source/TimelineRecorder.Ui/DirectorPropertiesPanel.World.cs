using System;
using System.Linq;
using Brio.Game.Types;
using Brio.Resources;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
	private WeatherSelector? weatherSelector;
	private int sequenceWeatherIndex = -1;
	public void DrawWorldWorkspaceTools()
	{
		bool open = UiLayout.Header(UiText.T("天气 / 时间", "Weather / Time", "天候・時刻"));
		if (open && !worldPanelActive && !controller.HasWorldKeyDraft) controller.ReadCurrentWorld();
		worldPanelActive = open;
		if (!open) return;
		if (ImGui.Button(UiText.T("天气 / 时间轨道", "Weather / Time Track", "天候・時刻トラック")))
		{
			state.Selection = DirectorSelectionKind.World; state.ActiveTimelineTrack = "world"; state.ActorTrackOverview = false;
		}
		DrawWorld();
	}
	private unsafe void DrawWorld()
	{
		ImGui.TextUnformatted(UiText.T("世界 / 天气 / 时间", "World / Weather / Time", "ワールド・天候・時刻"));
		var frame = controller.ManualWorld;
		float time = frame.Time;
		if (ImGui.DragFloat(UiText.T("关键帧时间", "Keyframe Time", "キーフレームの時刻"), ref time, .01f, 0, 86400, "%.3fs")) frame.Time = Math.Max(0, time);
		bool weather = frame.ApplyWeather;
		if (ImGui.Checkbox(UiText.T("控制天气", "Control Weather", "天候を制御"), ref weather)) { frame.ApplyWeather = weather; controller.PreviewWeather(); }
		ImGui.SameLine();
		if (ImBrio.BorderedWeatherGameIcon("selected_weather", (WeatherUnion)new WeatherId(frame.WeatherId), size: new System.Numerics.Vector2(32)))
		{
			weatherSelector ??= new WeatherSelector("aaa_world_weather");
			// Original Brio filtering. Prefer the territory's natural weather list;
			// its Show Invalid Weathers option still exposes the complete sheet.
			var sheet = GameDataProvider.Instance.GetExcelSheet<TerritoryType>();
			if (sheet.TryGetRow(controller.WorldTerritoryType, out var row) && row.WeatherRate.RowId != 0)
				weatherSelector.SetNaturalWeathers(row.WeatherRate.Value.Weather.Where(w => w.RowId != 0).Select(w => w.Value));
			else weatherSelector.SetNaturalWeathers(GameDataProvider.Instance.GetExcelSheet<Weather>().Where(w => !string.IsNullOrEmpty(w.Name.ToString())));
			ImGui.OpenPopup("aaa_weather_selector");
		}
		ImGui.SameLine();
		int weatherId = frame.WeatherId;
		ImGui.SetNextItemWidth(80);
		if (ImGui.InputInt("ID##world_weather", ref weatherId, 0, 0)) { frame.WeatherId = (byte)Math.Clamp(weatherId, 0, 255); controller.PreviewWeather(); }
		if (ImGui.BeginPopup("aaa_weather_selector"))
		{
			weatherSelector?.Draw();
			if (weatherSelector?.SelectionChanged == true && weatherSelector.Selected is { } selected)
			{
				frame.WeatherId = ((WeatherId)selected).Id; controller.PreviewWeather(); ImGui.CloseCurrentPopup();
			}
			ImGui.EndPopup();
		}
		bool clock = frame.ApplyTime;
		if (ImGui.Checkbox(UiText.T("控制时间", "Control Time", "時刻を制御"), ref clock)) { frame.ApplyTime = clock; controller.PreviewWorldTime(); }
		int minute = frame.MinuteOfDay;
		if (ImGui.SliderInt(UiText.T("时间", "Time", "時間"), ref minute, 0, 1439, $"{minute / 60:00}:{minute % 60:00}")) { frame.MinuteOfDay = minute; controller.PreviewWorldTime(); }
		int day = frame.DayOfMonth;
		if (ImGui.SliderInt(UiText.T("日期", "Day", "日付"), ref day, 1, 32)) { frame.DayOfMonth = day; controller.PreviewWorldTime(); }
		bool playTime = frame.PlayTime;
		if (ImGui.Checkbox(UiText.T("播放时推进时间", "Advance Time During Playback", "再生中に時刻を進める"), ref playTime)) frame.PlayTime = playTime;
		float speed = (float)frame.TimeSpeed;
		if (ImGui.DragFloat(UiText.T("时间速度（分钟/秒）", "Time Speed (minutes/sec)", "時間の進行速度（分／秒）"), ref speed, .1f, .01f, 1440, "%.3f")) frame.TimeSpeed = Math.Clamp(speed, .01, 1440);
		if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加"))) controller.AddWorldKeyframe();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("重置", "Reset", "リセット"))) controller.ResetWorld();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("读取当前", "Read Current", "現在値を取得"))) controller.ReadCurrentWorld();
		if (ImGui.Button(UiText.T("预览", "Preview", "プレビュー"))) controller.PreviewWorld();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("覆盖关键帧", "Overwrite Keyframe", "キーを上書き"))) controller.AddWorldKeyframe(true);
		ImGui.SameLine(); if (ImGui.Button(UiText.T("删除关键帧", "Delete Keyframe", "キーを削除"))) controller.DeleteWorldKeyframe();
		float hold = controller.WorldTimeline.EndHoldSeconds;
		if (ImGui.DragFloat(UiText.T("末帧后持续（秒）", "Final Hold (sec)", "最終キーの保持（秒）"), ref hold, .1f, .1f, 86400)) { controller.BeginTimelineEdit(); controller.WorldTimeline.EndHoldSeconds = Math.Max(.1f, hold); }
		if (ImGui.Button(UiText.T("播放时间", "Play Time", "時刻を進める"))) controller.StartDirectTime();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("停止时间", "Stop Time", "時刻の進行を停止"))) controller.StopDirectTime();
		DrawWeatherSequence();
		ImGui.TextWrapped(controller.WorldStatus);
	}
	private void DrawWeatherSequence()
	{
		ImGui.Separator(); ImGui.TextUnformatted(UiText.T("天气顺序播放", "Weather Sequence", "天候の再生順"));
		var world = controller.WorldTimeline;
		float speed = world.WeatherPlaybackSpeed;
		if (ImGui.DragFloat(UiText.T("天气播放速度", "Weather Playback Speed", "天候の再生速度"), ref speed, .01f, .01f, 10, "%.3fx"))
			controller.SetWeatherPlaybackSpeed(speed);
		for (int i = 0; i < world.WeatherSequence.Count; i++)
		{
			var entry = world.WeatherSequence[i]; ImGui.PushID(i);
			if (ImBrio.BorderedWeatherGameIcon("weather", (WeatherUnion)new WeatherId(entry.WeatherId), false, size: new System.Numerics.Vector2(24)))
			{
				sequenceWeatherIndex = i;
				weatherSelector ??= new WeatherSelector("aaa_world_weather");
				weatherSelector.SetNaturalWeathers(GameDataProvider.Instance.GetExcelSheet<Weather>().Where(w => !string.IsNullOrEmpty(w.Name.ToString())));
				ImGui.OpenPopup("sequence_weather");
			}
			if (ImGui.BeginPopup("sequence_weather"))
			{
				weatherSelector?.Draw();
				if (weatherSelector?.SelectionChanged == true && weatherSelector.Selected is { } selected) {
					controller.SetWeatherSequenceEntry(sequenceWeatherIndex, weatherId: ((WeatherId)selected).Id);
					ImGui.CloseCurrentPopup();
				}
				ImGui.EndPopup();
			}
			ImGui.SameLine(); int id = entry.WeatherId; ImGui.SetNextItemWidth(52);
			if (ImGui.InputInt("##id", ref id, 0, 0))
				controller.SetWeatherSequenceEntry(i, weatherId: (byte)Math.Clamp(id, 0, 255));
			ImGui.SameLine(); float seconds = entry.Seconds; ImGui.SetNextItemWidth(65);
			if (ImGui.DragFloat("s", ref seconds, .1f, .1f, 86400, "%.1f"))
				controller.SetWeatherSequenceEntry(i, seconds: seconds);
			ImGui.SameLine(); if (ImGui.SmallButton("↑")) controller.MoveWeatherSequence(i, -1);
			ImGui.SameLine(); if (ImGui.SmallButton("↓")) controller.MoveWeatherSequence(i, 1);
			ImGui.PopID();
		}
		if (ImGui.Button(UiText.T("生成天气关键帧", "Generate Weather Keys", "天候キーを生成"))) controller.GenerateWeatherSequence();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("顺序播放", "Play Sequence", "順番に再生"))) { controller.PlayWeatherSequence(); }
		ImGui.SameLine(); if (ImGui.Button(UiText.T("停止天气", "Stop Weather", "天候再生を停止"))) controller.StopDirectWeather();
		bool loop = controller.LoopDirectWeather;
		if (ImGui.Checkbox(UiText.T("循环天气", "Loop Weather", "天候をループ"), ref loop)) controller.LoopDirectWeather = loop;
	}
}
