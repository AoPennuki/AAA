using System;
using System.Linq;
using Aaa.MapStageP1;
using Brio.Game.Types;
using Brio.Resources;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
	private WeatherSelector? weatherSelector;
	private int sequenceWeatherIndex = -1;
	private sealed record MapStyleView(LoadedMapLayers.Snapshot Layout, LocalMapLayerCatalog.Snapshot? Catalog,
		LoadedMapLayers.Difference? Difference, LocalMapLayerCatalog.FestivalStyle[] Festivals,
		LoadedMapLayers.StageObservation? Stages);
	private MapStyleView? mapStyleView;

	private void DrawLocalMapLayers()
	{
		if (!UiLayout.Header(UiText.T("地图", "Map"))) return;
		DrawPrimaryMapStage();
		if (window.MapStage is { } stage && ImGui.TreeNode(UiText.T("布景隐藏", "Hide Scenery")))
		{
			stage.ObservePanel();
			var view = stage.Current;
			string map = view.Name ?? (view.Resource switch
			{
				{ } resource when resource.EndsWith("/x6t1.lvb", StringComparison.OrdinalIgnoreCase) =>
					UiText.T("九号解决方案", "Solution Nine"),
				{ } resource => System.IO.Path.GetFileNameWithoutExtension(resource),
				_ => UiText.T("当前地图", "Current Map")
			});
			if (ImGui.BeginCombo("##aaa_map_stage", map))
			{
				if (ImGui.Selectable(UiText.T("跟随游戏", "Follow Game"), view.Selected < 0)) stage.Choose(view, -1);
				for (int index = 0; index < view.Count; index++)
					if (ImGui.Selectable(UiText.T("隐藏灾后覆盖", "Hide Post-Disaster Overlays"), index == view.Selected))
						stage.Choose(view, index);
				ImGui.EndCombo();
			}
			string? status = view.Status switch
			{
				MapStageRuntime.Result.Loading => UiText.T("等待当前地图就绪。", "Waiting for the loaded map."),
				MapStageRuntime.Result.NoStages => UiText.T("当前地图没有可单独隐藏的布景。", "No scenery is available for the hide tool on this map."),
				MapStageRuntime.Result.Rejected => UiText.T("布景切换失败。", "Stage switch failed."),
				MapStageRuntime.Result.Restoring => UiText.T("正在恢复原生布景。", "Restoring the native stage."),
				MapStageRuntime.Result.AbiUnavailable => UiText.T("当前客户端无法启用布景切换。", "Stage switching is unavailable on this client."),
				MapStageRuntime.Result.Preview when view.AppliedStage == "peaceful" =>
					UiText.T("已隐藏灾后楼面覆盖，变化在该布景所在区域。", "Post-disaster overlays are hidden where they appear."),
				MapStageRuntime.Result.Preview => UiText.T("已应用布景隐藏。", "Scenery hiding is active."),
				_ => null
			};
			if (status != null) ImGui.TextWrapped(status);
			ImGui.TreePop();
		}
		if (!ImGui.TreeNode(UiText.T("高级诊断", "Advanced diagnostics"))) return;
		if (window.MapStage?.Current is { Count: > 0 })
			ImGui.TextDisabled(UiText.T("碰撞同步尚未通过实机验收。", "Collision synchronization has not passed in-game testing."));
		if (window.MapStage?.Current is { NativeFilterCount: > 0 } currentStage)
			ImGui.TextDisabled($"Native layout filters: {currentStage.NativeFilterCount}");
		DrawLocalMapDiagnostics();
		ImGui.TreePop();
	}

	private void DrawLocalMapDiagnostics()
	{
		bool refresh = ImGui.SmallButton(UiText.T("刷新图层", "Refresh Layers"));
		if (refresh || controller.LoadedMapLayerSnapshot == null && !controller.LoadedMapLayerCaptureUnavailable)
			controller.RequestLoadedMapLayers();
		if (controller.LoadedMapLayerCaptureUnavailable)
			ImGui.TextWrapped(UiText.T("未取得完整快照，请在地图稳定后重新刷新。", "Capture incomplete. Refresh once the map has settled."));
		var loadedMap = controller.LoadedMapLayerSnapshot;
		if (loadedMap is { } actual)
		{
			ImGui.TextWrapped(actual.Resource);
			ImGui.TextDisabled($"Territory {actual.Scene.Territory} / Map {actual.Scene.Map} / GPose {actual.Scene.GPose}");
			ImGui.TextDisabled($"Filter {actual.Filter} / Effective {actual.EffectiveFilterKey?.ToString() ?? "—"} / Content {actual.Content} / {actual.CapturedAt:HH:mm:ss} UTC");
			if (ImGui.SmallButton(UiText.T("复制已加载图层", "Copy loaded layers")))
				ImGui.SetClipboardText(System.Text.Json.JsonSerializer.Serialize(actual));
			ImGui.SameLine();
			if (ImGui.SmallButton(UiText.T("设为对照", "Set baseline")))
				controller.MarkLoadedMapLayerBaseline();
			if (controller.LoadedMapLayerBaselineAt is { } baseline)
				ImGui.TextDisabled(UiText.T($"对照快照 {baseline:HH:mm:ss} UTC", $"Baseline {baseline:HH:mm:ss} UTC"));
			if (controller.LoadedMapLayerDifference is { } diff)
			{
				if (ImGui.SmallButton(UiText.T("复制图层差异", "Copy layer differences")))
					ImGui.SetClipboardText(System.Text.Json.JsonSerializer.Serialize(diff));
				ImGui.SameLine();
				ImGui.TextDisabled(UiText.T($"{diff.Layers.Count} 个图层有变化", $"{diff.Layers.Count} changed layers"));
				if (ImGui.TreeNode(UiText.T("图层差异", "Layer differences")))
				{
					foreach (var layer in diff.Layers)
						ImGui.TextUnformatted($"#{layer.Key}  +{layer.Added.Count}  -{layer.Removed.Count}  {UiText.T("活动变化", "Activity changed")} {layer.ActivityChanged.Count}");
					ImGui.TreePop();
				}
			}
			if (ImGui.TreeNode(UiText.T("节庆槽位", "Festival slots")))
			{
				DrawFestivalSlots(UiText.T("当前布局", "Loaded layout"), actual.LayoutFestivals);
				if (actual.GameFestivals is { } game) DrawFestivalSlots(UiText.T("游戏状态", "Game state"), game);
				ImGui.TreePop();
			}
			if (ImGui.TreeNode(UiText.T($"已加载资源 ({actual.LayerResources.Count})", $"Loaded resources ({actual.LayerResources.Count})")))
			{
				foreach (var path in actual.LayerResources) ImGui.TextUnformatted(path);
				ImGui.TreePop();
			}
			if (ImGui.TreeNode(UiText.T($"已加载图层 ({actual.Layers.Count})", $"Loaded layers ({actual.Layers.Count})")))
			{
				foreach (var layer in actual.Layers)
					ImGui.TextUnformatted($"#{layer.Key} · Group {layer.Group} · {layer.Active}/{layer.Instances} · {layer.Festival}/{layer.Phase}");
				ImGui.TreePop();
			}
		}
		else ImGui.TextDisabled(UiText.T("刷新后可读取当前加载布局。", "Refresh to inspect the loaded layout."));
		var snapshot = controller.LocalMapLayers.Poll(loadedMap?.Scene.Territory ?? controller.LocalMapTerritory,
			refresh && loadedMap == null, loadedMap);
		if (loadedMap != null) DrawMapStyles(loadedMap, snapshot);
		else mapStyleView = null;
		if (snapshot == null)
		{
			ImGui.TextDisabled(UiText.T("正在读取地图图层…", "Loading map layers…"));
			return;
		}
		if (loadedMap == null && !string.IsNullOrEmpty(snapshot.Background))
			ImGui.TextWrapped(UiText.T($"逻辑区域资源 {snapshot.Background}", $"Territory catalog {snapshot.Background}"));
		string? message = snapshot.State switch
		{
			LocalMapLayerCatalog.Status.NoTerritory => UiText.T("当前没有区域。", "No current territory."),
			LocalMapLayerCatalog.Status.NoBackground => UiText.T("该区域没有可识别的默认地图资源。", "No recognized default map resource for this territory."),
			LocalMapLayerCatalog.Status.NoKnownResources => UiText.T("未找到可读取的已知本地图层文件。", "No known local layer files were found."),
			LocalMapLayerCatalog.Status.ReadFailed => UiText.T("部分或全部图层文件读取失败。", "Some or all layer files could not be read."),
			_ => null
		};
		if (message != null) ImGui.TextWrapped(message);
		if (snapshot.Resources.Count == 0) return;
		foreach (var resource in snapshot.Resources)
		{
			if (!ImGui.TreeNode(resource.Path)) continue;
			DrawLocalMapLayerRows(resource);
			ImGui.TreePop();
		}
	}

	private void DrawMapStyles(LoadedMapLayers.Snapshot layout, LocalMapLayerCatalog.Snapshot? catalog)
	{
		string mapName = layout.Resource[(layout.Resource.LastIndexOf('/') + 1)..];
		if (!ImGui.TreeNode($"{UiText.T("布景图层诊断", "Stage Layer Diagnostics")} · {mapName}###aaa_map_styles")) return;
		var difference = controller.LoadedMapLayerDifference;
		if (mapStyleView is not { } view || !ReferenceEquals(view.Layout, layout) ||
			!ReferenceEquals(view.Catalog, catalog) || !ReferenceEquals(view.Difference, difference))
			mapStyleView = view = new(layout, catalog, difference, LocalMapLayerCatalog.FindFestivalStyles(layout, catalog),
				LoadedMapLayers.FindStageObservation(layout, difference));

		ImGui.TextDisabled(UiText.T("查看图层记录。切换入口在上方地图下拉框。", "Inspect layers here. Use the map dropdown to switch stages."));
		if (view.Festivals.Length == 0)
			ImGui.TextDisabled(UiText.T("当前布局没有识别到节庆图层。", "No festival layers identified in this layout."));
		foreach (var style in view.Festivals)
		{
			var phase = style.Festival;
			if (!ImGui.TreeNode($"{UiText.T("节庆", "Festival")} {phase.Id} · {UiText.T("阶段", "Phase")} {phase.Phase}")) continue;
			string status = style.Status switch
			{
				LocalMapLayerCatalog.FestivalStatus.Active => UiText.T("布局活动槽", "Active layout slot"),
				LocalMapLayerCatalog.FestivalStatus.Pending => UiText.T("布局待生效槽", "Pending layout slot"),
				LocalMapLayerCatalog.FestivalStatus.Loaded => UiText.T("已加载图层", "Loaded layers"),
				_ => UiText.T("资源图层", "Asset layers")
			};
			ImGui.TextWrapped($"{status} · {style.Active}/{style.Loaded} {UiText.T("实例活跃标志", "active instance flags")}");
			foreach (var asset in style.Assets)
				ImGui.TextWrapped($"#{asset.Layer.Id} {asset.Layer.Name} ({asset.Layer.InstanceCount}) · {asset.Resource}");
			ImGui.TreePop();
		}
		if (view.Stages is { } stages)
		{
			if (ImGui.TreeNode(UiText.T("同布局的阶段候选", "Observed Stage Candidates")))
			{
				ImGui.TextWrapped($"{UiText.T("采样 A 独有图层", "Only active in capture A")} ({stages.BeforeFilter}) · {string.Join(", ", stages.BeforeOnly)}");
				ImGui.TextWrapped($"{UiText.T("采样 B 独有图层", "Only active in capture B")} ({stages.AfterFilter}) · {string.Join(", ", stages.AfterOnly)}");
				ImGui.TextDisabled($"{UiText.T("两次均活跃的图层", "Active in both captures")} · {stages.StableActiveLayers}");
				ImGui.TreePop();
			}
		}
		ImGui.TreePop();
	}
	private static void DrawFestivalSlots(string label, LoadedMapLayers.FestivalSlots slots)
	{
		ImGui.TextUnformatted(label);
		ImGui.TextWrapped(UiText.T("已生效", "Active") + "  " + string.Join(" · ", slots.Active.Select(value => $"{value.Id}/{value.Phase}")));
		ImGui.TextWrapped(UiText.T("待生效", "Pending") + "  " + string.Join(" · ", slots.Pending.Select(value => $"{value.Id}/{value.Phase}")));
	}

	private static unsafe void DrawLocalMapLayerRows(LocalMapLayerCatalog.Resource resource)
	{
		var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
		try
		{
			clipper.Begin(resource.Layers.Count, ImGui.GetTextLineHeightWithSpacing());
			while (clipper.Step())
			{
				for (int index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
				{
					var layer = resource.Layers[index];
					ImGui.TextUnformatted($"{layer.Id}  {layer.Name}  ({layer.InstanceCount})");
					if (layer.FestivalId != 0)
					{
						ImGui.SameLine();
						ImGui.TextDisabled($"{UiText.T("节庆", "Festival")} {layer.FestivalId} / {layer.FestivalPhase}");
					}
					if (layer.LayerSetLabel.Length != 0)
					{
						ImGui.SameLine();
						ImGui.TextDisabled($"{UiText.T("图层集", "Layer sets")} {layer.LayerSetLabel}");
					}
				}
			}
		}
		finally { clipper.Destroy(); }
	}


	public void DrawWorldWorkspaceTools()
	{
		bool open = UiLayout.Header(UiText.T("天气 / 时间", "Weather / Time", "天候・時刻"));
		if (open && !worldPanelActive && !controller.HasWorldKeyDraft) controller.ReadCurrentWorld();
		worldPanelActive = open;
		// The map-layer block is hidden from the panel by request; the native layer tools
		// stay available through DrawLocalMapLayers if it is re-enabled later.
		if (!open) return;
		if (ImGui.Button(UiText.T("天气 / 时间轨道", "Weather / Time Track", "天候・時刻トラック")))
		{
			state.Selection = DirectorSelectionKind.World; state.ActiveTimelineTrack = "world"; state.ActorTrackOverview = false;
		}
		DrawEnvironmentEditorButton();
		foreach (var entry in controller.SceneObjects)
		{
			if (!EtheirysAssets.CanPause(entry) || !entry.Enabled) continue;
			ImGui.PushID(entry.Id);
			ImGui.TextUnformatted(entry.Name);
			ImGui.SameLine();
			DrawEtheirysMaterialPause(entry);
			ImGui.PopID();
		}
		DrawWorld();
	}

	private void DrawEtheirysMaterialPause(SceneObjectEntry entry)
	{
		if (controller.ReadEtheirysMaterialPause(entry) is not { } material) return;
		ImGui.BeginDisabled(material.Loading);
		if (ImGui.SmallButton(material.Paused
			? UiText.T("恢复地球旋转", "Resume Planet Rotation")
			: UiText.T("暂停地球旋转", "Pause Planet Rotation")))
			controller.ToggleEtheirysMaterialPause(entry);
		ImGui.EndDisabled();
		if (material.Loading) ImGui.TextDisabled(UiText.T("正在切换材质…", "Switching material…"));
		if (material.Error is { } error) ImGui.TextWrapped(error);
	}
	private unsafe void DrawWorld()
	{
		ImGui.TextUnformatted(UiText.T("世界 / 天气 / 时间", "World / Weather / Time", "ワールド・天候・時刻"));
		var frame = controller.ManualWorld;
		float time = frame.Time;
		if (ImGui.DragFloat(UiText.T("关键帧时间", "Keyframe Time", "キーフレームの時刻"), ref time, .01f, 0, 86400, "%.3fs")) frame.Time = Math.Max(0, time);
		DrawWorldWeather();
		DrawWorldTime();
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

	private unsafe void DrawWorldWeather(bool includeSpecial = false)
	{
		var frame = controller.ManualWorld;
		bool weather = controller.ManualWeatherChecked;
		if (ImGui.Checkbox(UiText.T("控制天气", "Control Weather", "天候を制御"), ref weather))
		{
			frame.ApplyWeather = weather;
			controller.PreviewWeather();
		}
		ImGui.SameLine();
		bool openNatural = ImBrio.BorderedWeatherGameIcon("selected_weather", (WeatherUnion)new WeatherId(frame.WeatherId), size: new System.Numerics.Vector2(32));
		ImGui.SameLine();
		int weatherId = frame.WeatherId;
		ImGui.SetNextItemWidth(55);
		if (ImGui.InputInt("ID##world_weather", ref weatherId, 0, 0))
		{
			frame.WeatherId = (byte)Math.Clamp(weatherId, 0, 255);
			frame.ApplyWeather = true;
			controller.PreviewWeather();
		}
		bool openSpecial = includeSpecial && ImGui.Button(UiText.T("特殊天气", "Special Weather", "特殊天候"));
		if (openNatural || openSpecial)
		{
			weatherSelector ??= new WeatherSelector("aaa_world_weather");
			var game = GameDataProvider.Instance;
			var sheet = game.GetExcelSheet<TerritoryType>();
			var natural = sheet.TryGetRow(controller.WorldTerritoryType, out var row) && row.WeatherRate.RowId != 0
				? row.WeatherRate.Value.Weather.Where(w => w.RowId != 0).Select(w => w.Value)
				: game.GetExcelSheet<Weather>().Where(w => !string.IsNullOrEmpty(w.Name.ToString()));
			weatherSelector.SetNaturalWeathers(natural, includeSpecial ? openSpecial : null);
			ImGui.OpenPopup("aaa_weather_selector");
		}
		if (ImGui.BeginPopup("aaa_weather_selector"))
		{
			weatherSelector?.Draw();
			if (weatherSelector?.SelectionChanged == true && weatherSelector.Selected is { } selected)
			{
				frame.WeatherId = ((WeatherId)selected).Id;
				frame.ApplyWeather = true;
				controller.PreviewWeather();
				ImGui.CloseCurrentPopup();
			}
			ImGui.EndPopup();
		}
	}

	private void DrawWorldTime(bool precise = false)
	{
		var frame = controller.ManualWorld;
		bool clock = frame.ApplyTime;
		if (ImGui.Checkbox(UiText.T("控制时间", "Control Time", "時刻を制御"), ref clock)) { frame.ApplyTime = clock; controller.PreviewWorldTime(); }
		int minute = frame.MinuteOfDay;
		if (precise)
		{
			int second = frame.SecondOfDay;
			if (ImGui.SliderInt(UiText.T("时刻", "Clock"), ref second, 0, 86399,
				$"{second / 3600:00}:{second / 60 % 60:00}:{second % 60:00}", ImGuiSliderFlags.NoInput))
			{
				frame.SetSecondOfDay(second);
				controller.PreviewWorldTime();
			}
			if (ImGui.InputInt(UiText.T("当日秒数", "Seconds of Day"), ref second, 1, 60, default, ImGuiInputTextFlags.EnterReturnsTrue))
			{
				frame.SetSecondOfDay(second);
				controller.PreviewWorldTime();
			}
		}
		else if (ImGui.SliderInt(UiText.T("时间", "Time", "時間"), ref minute, 0, 1439, $"{minute / 60:00}:{minute % 60:00}"))
		{
			frame.SetSecondOfDay(minute * 60);
			controller.PreviewWorldTime();
		}
		int day = frame.DayOfMonth;
		if (ImGui.SliderInt(UiText.T("日期", "Day", "日付"), ref day, 1, 32)) { frame.DayOfMonth = day; controller.PreviewWorldTime(); }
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
