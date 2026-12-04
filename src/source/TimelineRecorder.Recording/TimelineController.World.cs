extern alias AaaKtisis;
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using EnvOverride = AaaKtisis::Ktisis.Scene.Modules.EnvOverride;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private readonly IWorldDriver? worldDriver;
	private WorldKeyframe? timelineWorldFrame;
	private float? timelineWorldTime;
	private WorldKeyframe? environmentDraft;
	private WorldEnvironment? roomEnvironment;
	internal Func<(EnvOverride Channels, bool FreezeWater)?>? ReadEnvironmentEditorEdits { get; set; }
	internal Action<bool>? SetEnvironmentEditorPlayback { get; set; }
	internal Action<EnvOverride, bool, bool, byte?, int?, int?>? DisplayEnvironmentEditorEdits { get; set; }
	private sealed record WeatherSequenceSettings(WeatherSequenceEntry[] Entries, float Rate, float Hold);
	private sealed record WorldKeyHistory(WorldKeyframe[]? Keys, string? Selected, HashSet<string> GroupIds,
		(int Index, TimelineKeyGroup Group)[] Groups, WeatherSequenceSettings? Weather, SceneKeyHistory[] Scenes,
		CameraLaneHistory[] Cameras, RootKeyHistory[] Roots) : EditorUndoSnapshot;

	private WorldKeyHistory CaptureWorldKeyHistory(HashSet<string> groupIds, bool includeSequence = false,
		IEnumerable<SceneObjectEntry>? scenes = null, bool includeWorld = true, CameraLaneHistory[]? cameras = null, RootKeyHistory[]? roots = null) =>
		new(includeWorld ? WorldTimeline.Keyframes.Select(WorldTimeline.CloneKey).ToArray() : null, SelectedWorldKeyId, groupIds,
			timelineKeyGroups.Select((group, index) => (Index: index, Group: group))
				.Where(item => groupIds.Contains(item.Group.Id))
				.Select(item => (item.Index, item.Group.Clone())).ToArray(),
			includeSequence ? new(WorldTimeline.WeatherSequence.Select(entry => entry.Clone()).ToArray(),
				WorldTimeline.WeatherPlaybackSpeed, WorldTimeline.EndHoldSeconds) : null,
			scenes?.Select(CaptureSceneKeys).ToArray() ?? [], cameras ?? [], roots ?? []);

	private bool SwapWorldKeyHistory(WorldKeyHistory history, out WorldKeyHistory counterpart)
	{
		counterpart = history;
		var actors = ActorWorkspaceEntries.ToDictionary(actor => actor.Id, StringComparer.Ordinal);
		if (!TryPlanWorldRootHistory(history.Roots, actors, out var rootPlans) ||
			!TryPlanCameraKeyHistory(history.Cameras, out var cameraPlans)) return false;
		counterpart = CaptureWorldKeyHistory(history.GroupIds, includeSequence: history.Weather != null,
			scenes: sceneObjects.Where(entry => history.Scenes.Any(saved => saved.Id == entry.Id)), includeWorld: history.Keys != null,
			cameras: history.Cameras.Select(camera => ReadCameraKeyHistory(camera.Lane, camera.Ids)).ToArray(),
			roots: history.Roots.Select(root => ReadRootKeyHistory(root.Role, root.Ids, actors, root.PathOffset.HasValue)).ToArray());
		var draft = history.Weather != null ? ReadSelectedWorldDraftKey() : null;
		if (history.Keys is { } keys)
		{
			WorldTimeline.Keyframes.Clear();
			WorldTimeline.Keyframes.AddRange(keys.Select(WorldTimeline.CloneKey));
			SelectedWorldKeyId = history.Selected;
		}
		if (history.Weather is { } settings)
		{
			WorldTimeline.WeatherSequence = settings.Entries.Select(entry => entry.Clone()).ToList();
			WorldTimeline.WeatherPlaybackSpeed = settings.Rate;
			WorldTimeline.EndHoldSeconds = settings.Hold;
		}
		var scenes = RestoreSceneKeys(history.Scenes);
		timelineKeyGroups.RemoveAll(group => history.GroupIds.Contains(group.Id));
		foreach (var (index, group) in history.Groups)
			timelineKeyGroups.Insert(Math.Min(index, timelineKeyGroups.Count), group.Clone());
		CommitCameraKeyEdits(cameraPlans);
		CommitWorldRootKeys(rootPlans, history.Roots);
		foreach (var root in history.Roots)
			if (root.Role is { } owner && root.PathOffset is { } offset)
				ApplyViewportRootOffset(actors[owner], offset);
		if (ActorState.SelectedKeyframeId is { } selectedRoot &&
			history.Roots.Any(root => root.Role == SelectedActorWorkspaceEntry?.Id && root.Ids.Contains(selectedRoot)) &&
			!ActorTimeline.Keyframes.Exists(key => key.Id == selectedRoot))
			ActorState.SelectedKeyframeId = null;
		RefreshWorldKeyDraft(draft);
		RefreshWorldSceneKeys(scenes, editWorld: history.Keys != null, cameraPlans, history.Roots);
		return true;
	}
	internal Func<bool?>? ReadConfirmedRoomSky { get; set; }
	public WorldTimeline WorldTimeline { get; private set; } = new();
	public WorldKeyframe ManualWorld { get; private set; } = new() { ApplyWeather = false };
	public string? SelectedWorldKeyId { get; private set; }
	internal bool HasWorldKeyDraft { get; private set; }
	public string WorldStatus => worldDriver?.Status ?? "天气／时间后端未连接。";
	internal LocalMapLayerRequest LocalMapLayers { get; } = new();
	private int loadedMapLayerRequested;
	private long loadedMapLayerGeneration = 1;
	private LoadedMapLayers.Scene? loadedMapLayerScene;
	private LoadedMapLayers.Identity? loadedMapLayerIdentity;
	private LoadedMapLayers.Snapshot? loadedMapLayerBaseline;
	internal LoadedMapLayers.Snapshot? LoadedMapLayerSnapshot { get; private set; }
	internal LoadedMapLayers.Difference? LoadedMapLayerDifference { get; private set; }
	internal DateTimeOffset? LoadedMapLayerBaselineAt => loadedMapLayerBaseline?.CapturedAt;
	internal bool LoadedMapLayerCaptureUnavailable { get; private set; }
	internal void RequestLoadedMapLayers() => System.Threading.Interlocked.Exchange(ref loadedMapLayerRequested, 1);
	internal void MarkLoadedMapLayerBaseline()
	{
		loadedMapLayerBaseline = LoadedMapLayerSnapshot;
		LoadedMapLayerDifference = null;
	}

	internal void InvalidateLoadedMapLayers()
	{
		System.Threading.Interlocked.Exchange(ref loadedMapLayerRequested, 0);
		ForgetLoadedMapLayerCapture();
		loadedMapLayerScene = null;
	}

	private void ForgetLoadedMapLayerCapture()
	{
		if (loadedMapLayerIdentity != null) loadedMapLayerGeneration++;
		loadedMapLayerIdentity = null;
		loadedMapLayerBaseline = LoadedMapLayerSnapshot = null;
		LoadedMapLayerDifference = null;
		LoadedMapLayerCaptureUnavailable = false;
	}

	internal void UpdateLoadedMapLayers(bool loading, uint territory, uint mapId, bool inGPose)
	{
		if (loading) { InvalidateLoadedMapLayers(); return; }
		var scene = new LoadedMapLayers.Scene(territory, mapId, inGPose);
		if (loadedMapLayerScene != scene || loadedMapLayerIdentity is { } previous && !LoadedMapLayers.IsCurrent(previous))
			ForgetLoadedMapLayerCapture();
		loadedMapLayerScene = scene;
		if (System.Threading.Interlocked.Exchange(ref loadedMapLayerRequested, 0) == 0) return;
		if (LoadedMapLayers.Read(scene, loadedMapLayerGeneration, out var identity) is not { } capture)
		{
			LoadedMapLayerCaptureUnavailable = true;
			return;
		}
		LoadedMapLayerCaptureUnavailable = false;
		loadedMapLayerIdentity = identity;
		LoadedMapLayerSnapshot = capture;
		LoadedMapLayerDifference = loadedMapLayerBaseline is { } baseline ? LoadedMapLayers.Compare(baseline, capture) : null;
	}
	internal uint LocalMapTerritory => worldDriver is AnamnesisWorldDriver native ? native.LoggedInTerritory : 0;
	public uint WorldTerritoryType => worldDriver is AnamnesisWorldDriver native ? native.TerritoryType : 0;
	internal WorldEnvironment? ReadWorldEnvironment(out EnvironmentReadStatus status)
	{
		status = EnvironmentReadStatus.DriverUnavailable;
		return (worldDriver as AnamnesisWorldDriver)?.ReadEnvironment(out status);
	}
	public bool ReadCurrentWorld()
	{
		if (worldDriver == null || !worldDriver.TryRead(out var current)) return false;
		current.Time = DirectorCurrentTime;
		current.TimeSpeed = HasWorldKeyDraft && IsDirectTimePlaying ? directWorldFrame!.TimeSpeed : ManualWorld.TimeSpeed;
		current.PlayTime = ManualWorld.PlayTime;
		var authoredWeather = directWorldFrame is { ApplyWeather: true } ? directWorldFrame : timelineWorldFrame;
		current.ApplyWeather = authoredWeather is { ApplyWeather: true };
		if (current.ApplyWeather) current.WeatherId = authoredWeather!.WeatherId;
		current.Environment = directWorldFrame?.Environment ?? timelineWorldFrame?.Environment;
		ManualWorld = current;
		HasWorldKeyDraft = false;
		return true;
	}
	public bool PreviewWorld()
	{
		directWeatherSequence = null;
		IsDirectTimePlaying = false;
		bool weather = ManualWeatherChecked;
		previewWeatherUsesCustomSky = CustomSkyActive;
		directWorldFrame = WorldTimeline.CloneKey(ManualWorld);
		directWorldFrame.ApplyWeather = weather;
		return ApplyWorldOutput();
	}
	public void ResetWorld() { StopDirectWorld(); ReadCurrentWorld(); }
	private void ApplyWorldAtTime(float time, bool takeTimelineEnvironment = false)
	{
		if (takeTimelineEnvironment && directWorldFrame?.Environment != null &&
			WorldTimeline.Keyframes.Exists(key => key.Environment != null))
			directWorldFrame.Environment = null;
		timelineWorldTime = time;
		var previous = timelineWorldFrame?.Environment;
		timelineWorldFrame = WorldTimeline.Sample(time);
		if (timelineWorldFrame?.Environment != null &&
			(takeTimelineEnvironment || previous != timelineWorldFrame.Environment)) environmentDraft = null;
		ApplyWorldOutput();
		if (previous != timelineWorldFrame?.Environment) RefreshEnvironmentEditorDisplay();
	}

	private void ReleaseTimelineWorld()
	{
		timelineWorldTime = null;
		timelineWorldFrame = null;
		environmentDraft = null;
		SetEnvironmentEditorPlayback?.Invoke(false);
	}

	internal static bool IsWorldTimingKey(string token) => token.StartsWith("world:", StringComparison.Ordinal);

	private WorldKeyframe? ReadSelectedWorldDraftKey() => HasWorldKeyDraft && SelectedWorldKeyId == ManualWorld.Id
		? WorldTimeline.Keyframes.FirstOrDefault(key => key.Id == SelectedWorldKeyId) : null;

	private void RefreshWorldKeyDraft(WorldKeyframe? previous)
	{
		if (previous == null || ReadSelectedWorldDraftKey() is not { } key || key.Id != previous.Id) return;
		if (ManualWorld.Time == previous.Time) ManualWorld.Time = key.Time;
		if (ManualWorld.WeatherId == previous.WeatherId) ManualWorld.WeatherId = key.WeatherId;
	}

	private void RefreshEditedWorldKeys()
	{
		if (timelineWorldTime is { } time) ApplyWorldAtTime(time);
	}

	internal bool CustomSkyActive => WorldTimeline.CustomSkyEnabled ??
		(directWorldFrame?.Environment?.HasWeatherOverrides == true || ManualWorld.Environment?.HasWeatherOverrides == true ||
		 WorldTimeline.Keyframes.Any(key => !key.EnvironmentEditorKey && key.Environment?.HasWeatherOverrides == true));

	internal bool SetCustomSky(bool enabled)
	{
		if (WorldTimeline.CustomSkyEnabled != enabled) BeginTimelineEdit();
		return ApplySkyMode(enabled);
	}

	internal bool ApplySkyMode(bool? mode)
	{
		if (WorldTimeline.CustomSkyEnabled != mode)
		{
			if (mode == false && CustomSkyActive && directWorldFrame is { ApplyWeather: true })
				previewWeatherUsesCustomSky = true;
			WorldTimeline.CustomSkyEnabled = mode;
			RefreshSceneSkyLayers();
		}
		return ApplyWorldOutput();
	}

	private WorldKeyframe? ComposeWorldOutput()
	{
		var direct = HasDirectWorldControl ? directWorldFrame : null;
		var timeline = environmentDraft != null && timelineWorldTime is { } time
			? WorldTimeline.Sample(time, includeEnvironmentLane: false) : timelineWorldFrame;
		var sample = direct ?? timeline;
		if (sample == null) return null;
		if (direct != null && timeline != null)
		{
			// The driver releases any channel omitted from its input. Apply the
			// manual override and the last evaluated timeline together.
			sample = WorldTimeline.CloneKey(timeline);
			if (direct.ApplyWeather && PreviewWeatherInCurrentSky)
			{
				sample.ApplyWeather = true;
				sample.WeatherId = direct.WeatherId;
			}
			if (direct.ApplyTime)
			{
				sample.ApplyTime = true;
				sample.DayOfMonth = direct.DayOfMonth;
				sample.SetSecondOfDay(direct.SecondOfDay);
			}
			if (direct.Environment != null && !sample.EnvironmentEditorKey)
				sample.Environment = direct.Environment;
		}
		bool releasePreview = ReferenceEquals(sample, direct) && sample.ApplyWeather && !PreviewWeatherInCurrentSky;
		bool releaseSky = !sample.EnvironmentEditorKey && WorldTimeline.CustomSkyEnabled == false &&
			sample.Environment?.HasWeatherOverrides == true;
		if (releasePreview || releaseSky)
		{
			if (ReferenceEquals(sample, direct) || ReferenceEquals(sample, timeline)) sample = WorldTimeline.CloneKey(sample);
			if (releasePreview) sample.ApplyWeather = false;
			if (releaseSky) sample.Environment = sample.Environment!.WithoutWeatherOverrides();
		}
		return sample;
	}

	private byte? roomWeather;
	private (int Second, int Day)? roomTime;
	internal Func<(bool Available, bool Locked, byte Weather, float Seconds, int Day)>? ReadExternalWorld { get; set; }
	internal Func<byte?, int?, int?, bool>? ApplyExternalWorld { get; set; }

	internal (byte? Weather, (int Second, int Day)? Time) ReadLocalRoomWorld()
	{
		var local = ComposeWorldOutput();
		if (environmentDraft is { } draft)
		{
			local = local == null ? WorldTimeline.CloneKey(draft) : WorldTimeline.CloneKey(local);
			MergeEnvironmentDraft(local, draft);
		}
		byte? weather = local is { ApplyWeather: true, WeatherId: > 0 } ? local.WeatherId : null;
		(int Second, int Day)? time = local is { ApplyTime: true } ? (local.SecondOfDay, local.DayOfMonth) : null;
		var external = ReadExternalWorld?.Invoke();
		if (external is { Available: true, Locked: true } value &&
			float.IsFinite(value.Seconds) && value.Seconds is >= 0 and < 86400 && value.Day is >= 0 and < 32)
		{
			if (value.Weather > 0) weather ??= value.Weather;
			time ??= ((int)value.Seconds, value.Day + 1);
		}
		return (weather, time);
	}

	internal WorldEnvironment? ReadLocalRoomEnvironment() =>
		environmentDraft?.Environment ?? ComposeWorldOutput()?.Environment;

	internal void ApplyRoomEnvironment(WorldEnvironment? environment, bool apply = true)
	{
		if (roomEnvironment == environment) return;
		roomEnvironment = environment;
		if (apply)
		{
			ApplyWorldOutput();
			RefreshEnvironmentEditorDisplay();
		}
	}

	internal void ApplyRoomWorld(byte? weather, (int Second, int Day)? time, bool apply = true)
	{
		if (roomWeather == weather && roomTime == time)
		{
			// An optional editor can acquire or release its native scene mid-room.
			if (apply && (weather != null || time != null)) ApplyWorldOutput();
			return;
		}
		roomWeather = weather;
		roomTime = time;
		if (apply) ApplyWorldOutput();
		else if (weather == null && time == null) ApplyExternalWorld?.Invoke(null, null, null);
	}

	private bool ApplyWorldOutput()
	{
		var sample = ComposeWorldOutput();
		if (environmentDraft != null || roomEnvironment != null)
		{
			sample = sample == null ? new WorldKeyframe { ApplyWeather = false, ApplyTime = false } : WorldTimeline.CloneKey(sample);
			if (environmentDraft is { } draft) MergeEnvironmentDraft(sample, draft);
			if (roomEnvironment != null) sample.Environment = roomEnvironment;
		}
		SetEnvironmentEditorPlayback?.Invoke(sample?.EnvironmentEditorKey == true || roomEnvironment != null);
		var outputWeather = roomWeather ?? (sample is { ApplyWeather: true } ? sample.WeatherId : null);
		var outputTime = roomTime ?? (sample is { ApplyTime: true } ? (sample.SecondOfDay, sample.DayOfMonth) : null);
		if (ApplyExternalWorld?.Invoke(outputWeather, outputTime?.Item1,
			outputTime is { } externalTime ? externalTime.Item2 - 1 : null) == true)
		{
			if (sample?.Environment == null)
			{
				worldDriver?.Reset();
				return true;
			}
			sample = WorldTimeline.CloneKey(sample);
			sample.ApplyTime = sample.ApplyWeather = false;
			return worldDriver?.TryApply(sample) ?? false;
		}
		if (roomWeather.HasValue || roomTime.HasValue)
		{
			sample = sample != null ? WorldTimeline.CloneKey(sample) : new WorldKeyframe { ApplyTime = false, ApplyWeather = false };
			if (roomWeather is { } weather)
			{
				sample.ApplyWeather = true;
				sample.WeatherId = weather;
			}
			if (roomTime is { } time)
			{
				sample.ApplyTime = true;
				sample.DayOfMonth = time.Day;
				sample.SetSecondOfDay(time.Second);
			}
		}
		if (sample != null) return worldDriver?.TryApply(sample) ?? false;
		worldDriver?.Reset();
		return true;
	}

	public void SelectWorldKey(string id)
	{
		var key = WorldTimeline.Keyframes.FirstOrDefault(k => k.Id == id);
		if (key == null) return;
		SelectedWorldKeyId = id;
		if (key.IsEnvironmentLane) return;
		ManualWorld = WorldTimeline.CloneKey(key);
		HasWorldKeyDraft = true;
	}
	public void AddWorldKeyframe(bool replace = false)
	{
		var frame = WorldTimeline.CloneKey(ManualWorld);
		if (frame.EnvironmentEditorKey) frame.Environment = null;
		frame.EnvironmentEditorKey = false;
		frame.ApplyWeather = ManualWeatherChecked;
		frame.Time = Math.Max(0, ManualWorld.Time);
		var existing = replace ? WorldTimeline.Keyframes.FirstOrDefault(k => !k.IsEnvironmentLane && k.Id == SelectedWorldKeyId) : null;
		SaveWorldKeyframe(frame, existing);
	}

	internal string AddEnvironmentKeyAtCursor()
	{
		if (ReadEnvironmentEditor() is not { Environment: { } settings } edit)
			return "当前环境参数不可读取。请确认已打开环境编辑器且场景已加载。";
		var clock = edit.ApplyTime ? (edit.WeatherId, edit.SecondOfDay, edit.DayOfMonth) : ((byte, int, int)?)null;
		float time = RecordEnvironmentKeyframe(settings, clock);
		return $"已记录环境关键帧 · {time:0.000}s";
	}

	private WorldKeyframe? ReadEnvironmentEditor()
	{
		if (ReadEnvironmentEditorEdits?.Invoke() is not { } edits ||
			ReadWorldEnvironment(out _) is not { } current) return null;
		var clock = ReadExternalWorld?.Invoke();
		bool locked = clock is { Available: true, Locked: true } value &&
			float.IsFinite(value.Seconds) && value.Seconds is >= 0 and < 86400 && value.Day is >= 0 and < 32;
		var channels = edits.Channels;
		var settings = current with
		{
			SkyTextureId = channels.HasFlag(EnvOverride.SkyId) ? current.SkyTextureId : null,
			Lighting = channels.HasFlag(EnvOverride.Lighting) ? current.Lighting : null,
			Clouds = channels.HasFlag(EnvOverride.Clouds) ? current.Clouds : null,
			Fog = channels.HasFlag(EnvOverride.Fog) ? current.Fog : null,
			Rain = channels.HasFlag(EnvOverride.Rain) ? current.Rain : null,
			Particles = channels.HasFlag(EnvOverride.Dust) ? current.Particles : null,
			Stars = channels.HasFlag(EnvOverride.Stars) ? current.Stars : null,
			Wind = channels.HasFlag(EnvOverride.Wind) ? current.Wind : null,
			Water = edits.FreezeWater ? current.Water : null,
			IndoorBrightness = channels.HasFlag(EnvOverride.Housing) ? current.IndoorBrightness : null,
			IndoorSsao = channels.HasFlag(EnvOverride.Housing) ? current.IndoorSsao : null,
		};
		if (!settings.IsValid) return null;
		var frame = new WorldKeyframe
		{
			Environment = settings, EnvironmentEditorKey = true, ApplyTime = locked,
			ApplyWeather = locked && clock!.Value.Weather != 0
		};
		if (locked)
		{
			frame.WeatherId = clock!.Value.Weather;
			frame.DayOfMonth = clock.Value.Day + 1;
			frame.SetSecondOfDay((int)clock.Value.Seconds);
		}
		return frame;
	}

	internal Action? ObserveEnvironmentEditor()
	{
		if (ReadEnvironmentEditor() is not { } before) return null;
		return () =>
		{
			if (ReadEnvironmentEditor() is not { } after || SameEnvironmentEdit(before, after)) return;
			environmentDraft = after;
			roomEnvironment = null;
			ApplyWorldOutput();
		};
	}

	private static bool SameEnvironmentEdit(WorldKeyframe before, WorldKeyframe after) =>
		before.Environment == after.Environment && before.ApplyWeather == after.ApplyWeather &&
		(!before.ApplyWeather || before.WeatherId == after.WeatherId) &&
		before.ApplyTime == after.ApplyTime &&
		(!before.ApplyTime || before.SecondOfDay == after.SecondOfDay && before.DayOfMonth == after.DayOfMonth);

	private static void MergeEnvironmentDraft(WorldKeyframe sample, WorldKeyframe draft)
	{
		sample.EnvironmentEditorKey = true;
		sample.Environment = draft.Environment;
		if (draft.ApplyWeather)
		{
			sample.ApplyWeather = true;
			sample.WeatherId = draft.WeatherId;
		}
		if (draft.ApplyTime)
		{
			sample.ApplyTime = true;
			sample.DayOfMonth = draft.DayOfMonth;
			sample.SetSecondOfDay(draft.SecondOfDay);
		}
	}

	internal void RefreshEnvironmentEditorDisplay()
	{
		var frame = environmentDraft ?? timelineWorldFrame;
		var settings = roomEnvironment ?? frame?.Environment;
		if (settings == null) return;
		EnvOverride channels = EnvOverride.None;
		if (settings.SkyTextureId.HasValue) channels |= EnvOverride.SkyId;
		if (settings.Clouds != null) channels |= EnvOverride.Clouds;
		if (settings.Lighting != null) channels |= EnvOverride.Lighting;
		if (settings.Fog != null) channels |= EnvOverride.Fog;
		if (settings.Rain != null) channels |= EnvOverride.Rain;
		if (settings.Particles != null) channels |= EnvOverride.Dust;
		if (settings.Stars != null) channels |= EnvOverride.Stars;
		if (settings.Wind != null) channels |= EnvOverride.Wind;
		if (settings.IndoorBrightness.HasValue || settings.IndoorSsao.HasValue) channels |= EnvOverride.Housing;
		DisplayEnvironmentEditorEdits?.Invoke(channels, settings.Water != null, roomEnvironment == null && frame != null,
			frame is { ApplyWeather: true } ? frame.WeatherId : null,
			frame is { ApplyTime: true } ? frame.SecondOfDay : null,
			frame is { ApplyTime: true } ? frame.DayOfMonth - 1 : null);
	}

	internal float RecordEnvironmentKeyframe(WorldEnvironment settings, (byte Weather, int Second, int Day)? clock = null)
	{
		float time = DirectorCurrentTime;
		var existing = WorldTimeline.Keyframes.LastOrDefault(key => key.IsEnvironmentLane && Math.Abs(key.Time - time) < .0005f);
		var frame = new WorldKeyframe
		{
			Time = time, Environment = settings, EnvironmentEditorKey = true,
			ApplyTime = clock.HasValue, ApplyWeather = clock is { Weather: > 0 },
		};
		if (clock is { } timeKey)
		{
			frame.WeatherId = timeKey.Weather;
			frame.DayOfMonth = timeKey.Day;
			frame.SetSecondOfDay(timeKey.Second);
		}
		SaveWorldKeyframe(frame, existing);
		return time;
	}

	internal void PreviewEnvironmentKey(string id)
	{
		SelectWorldKey(id);
		if (WorldTimeline.Keyframes.FirstOrDefault(key => key.Id == id && key.IsEnvironmentLane) is { } key)
		{
			ApplyWorldAtTime(key.Time, takeTimelineEnvironment: true);
			RefreshEnvironmentEditorDisplay();
		}
	}

	private void SaveWorldKeyframe(WorldKeyframe frame, WorldKeyframe? existing)
	{
		PushEditorUndoSnapshot(CaptureWorldKeyHistory(new(StringComparer.Ordinal)), clearRedo: true);
		if (existing != null) { frame.Id = existing.Id; WorldTimeline.Keyframes.Remove(existing); }
		else frame.Id = NewKeyframeId();
		WorldTimeline.Keyframes.Add(frame); WorldTimeline.Normalize(); SelectedWorldKeyId = frame.Id;
		RefreshEditedWorldKeys();
	}

	public void DeleteWorldKeyframe()
	{
		if (SelectedWorldKeyId != null) DeleteTimelineKeyframes(new[] { "world:" + SelectedWorldKeyId });
		SelectedWorldKeyId = null;
	}
	public void ClearWorldTimeline() =>
		DeleteWorldSceneKeys(WorldTimeline.Keyframes.Select(key => TimelineKeyId("world", key.Id)).ToHashSet(StringComparer.Ordinal));
	internal void ClearWorldLane(bool environment) =>
		DeleteWorldSceneKeys(WorldTimeline.Keyframes.Where(key => key.IsEnvironmentLane == environment)
			.Select(key => TimelineKeyId("world", key.Id)).ToHashSet(StringComparer.Ordinal));
}
