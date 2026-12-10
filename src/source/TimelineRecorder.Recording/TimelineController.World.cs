using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private readonly IWorldDriver? worldDriver;
	private WorldKeyframe? timelineWorldFrame;
	private float? timelineWorldTime;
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
		roomWorldTimeEdit++;
		roomWorldWeatherEdit++;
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
		timelineWorldFrame = WorldTimeline.Sample(time);
		ApplyWorldOutput();
	}

	private void ReleaseTimelineWorld()
	{
		timelineWorldTime = null;
		timelineWorldFrame = null;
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
		roomWorldDirectorEdit++;
		if (timelineWorldTime is { } time) ApplyWorldAtTime(time);
	}

	internal bool CustomSkyActive => WorldTimeline.CustomSkyEnabled ??
		(directWorldFrame?.Environment?.HasWeatherOverrides == true || ManualWorld.Environment?.HasWeatherOverrides == true ||
		 WorldTimeline.Keyframes.Any(key => key.Environment?.HasWeatherOverrides == true));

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
		var timeline = timelineWorldFrame;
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
			if (direct.Environment != null) sample.Environment = direct.Environment;
		}
		bool releasePreview = ReferenceEquals(sample, direct) && sample.ApplyWeather && !PreviewWeatherInCurrentSky;
		bool releaseSky = WorldTimeline.CustomSkyEnabled == false && sample.Environment?.HasWeatherOverrides == true;
		if (releasePreview || releaseSky)
		{
			if (ReferenceEquals(sample, direct) || ReferenceEquals(sample, timeline)) sample = WorldTimeline.CloneKey(sample);
			if (releasePreview) sample.ApplyWeather = false;
			if (releaseSky) sample.Environment = sample.Environment!.WithoutWeatherOverrides();
		}
		return sample;
	}

	internal bool HasWeatherOverrideForDuty => roomWeather.HasValue || ReadLocalRoomWorld().Weather.HasValue;
	private byte? roomWeather;
	private (int Second, int Day)? roomTime;
	private WorldEnvironment? roomEnvironment;
	internal Func<(bool Available, bool Locked, byte Weather, float Seconds, int Day)>? ReadExternalWorld { get; set; }
	internal Func<WorldEnvironment?>? ReadExternalEnvironment { get; set; }
	internal Action? RestoreExternalEnvironment { get; set; }
	internal Func<byte?, int?, int?, bool>? ApplyExternalWorld { get; set; }

	internal WorldEnvironment? ReadLocalRoomEnvironment()
	{
		var edited = WorldEnvironment.Overlay(ComposeWorldOutput()?.Environment, ReadExternalEnvironment?.Invoke());
		return edited is { HasOverrides: true, IsValid: true } ? edited : null;
	}

	internal (byte? Weather, (int Second, int Day)? Time) ReadLocalRoomWorld()
	{
		var local = ComposeWorldOutput();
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

	internal (byte? Weather, (int Second, int Day)? Time) ReadNativeRoomWorld()
	{
		if (worldDriver?.TryRead(out var live) != true) return default;
		return (roomWeather == null && live.WeatherId > 0 ? live.WeatherId : null,
			roomTime == null ? (live.SecondOfDay, live.DayOfMonth) : null);
	}

	internal void ApplyRoomWorld(byte? weather, (int Second, int Day)? time, bool apply = true, WorldEnvironment? environment = null)
	{
		if (roomWeather == weather && roomTime == time && roomEnvironment == environment)
		{
			// An optional editor can acquire or release its native scene mid-room.
			if (apply && (weather != null || time != null || environment != null)) ApplyWorldOutput();
			return;
		}
		bool restoreEditor = apply && roomEnvironment != null && roomEnvironment != environment;
		roomWeather = weather;
		roomTime = time;
		roomEnvironment = environment;
		if (apply)
		{
			if (restoreEditor) RestoreExternalEnvironment?.Invoke();
			ApplyWorldOutput();
		}
		else if (weather == null && time == null) ApplyExternalWorld?.Invoke(null, null, null);
	}

	private bool ApplyWorldOutput()
	{
		var sample = ComposeWorldOutput();
		if (roomEnvironment != null)
		{
			sample = sample != null ? WorldTimeline.CloneKey(sample) : new WorldKeyframe { ApplyTime = false, ApplyWeather = false };
			sample.Environment = WorldEnvironment.Overlay(sample.Environment, roomEnvironment);
		}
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
		ManualWorld = WorldTimeline.CloneKey(key);
		HasWorldKeyDraft = true;
	}
	public void AddWorldKeyframe(bool replace = false)
	{
		var frame = WorldTimeline.CloneKey(ManualWorld);
		frame.ApplyWeather = ManualWeatherChecked;
		frame.Time = Math.Max(0, ManualWorld.Time);
		var existing = replace ? WorldTimeline.Keyframes.FirstOrDefault(k => k.Id == SelectedWorldKeyId) : null;
		SaveWorldKeyframe(frame, existing);
	}

	internal void AddEnvironmentKeyAtCursor()
	{
		float time = DirectorCurrentTime;
		var existing = WorldTimeline.Keyframes.LastOrDefault(key => key.Time == time && key.Environment != null);
		var frame = existing == null
			? new WorldKeyframe { Time = time, ApplyWeather = false, ApplyTime = false }
			: WorldTimeline.CloneKey(existing);
		frame.Environment = ManualWorld.Environment ?? new();
		SaveWorldKeyframe(frame, existing);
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
}
