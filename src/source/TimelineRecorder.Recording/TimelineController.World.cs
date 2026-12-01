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
	public WorldTimeline WorldTimeline { get; private set; } = new();
	public WorldKeyframe ManualWorld { get; private set; } = new();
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
		current.Environment = directWorldFrame?.Environment;
		ManualWorld = current;
		HasWorldKeyDraft = false;
		return true;
	}
	public bool PreviewWorld()
	{
		directWeatherSequence = null;
		IsDirectTimePlaying = false;
		directWorldFrame = WorldTimeline.CloneKey(ManualWorld);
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
		if (timelineWorldTime is { } time) ApplyWorldAtTime(time);
	}

	private bool ApplyWorldOutput()
	{
		var direct = HasDirectWorldControl ? directWorldFrame : null;
		var timeline = timelineWorldFrame;
		var sample = direct ?? timeline;
		if (sample == null)
		{
			worldDriver?.Reset();
			return true;
		}
		if (direct != null && timeline != null)
		{
			// The driver releases any channel omitted from its input. Apply the
			// manual override and the last evaluated timeline together.
			sample = WorldTimeline.CloneKey(timeline);
			if (direct.ApplyWeather)
			{
				sample.ApplyWeather = true;
				sample.WeatherId = direct.WeatherId;
			}
			if (direct.ApplyTime)
			{
				sample.ApplyTime = true;
				sample.DayOfMonth = direct.DayOfMonth;
				sample.MinuteOfDay = direct.MinuteOfDay;
			}
			if (direct.Environment != null) sample.Environment = direct.Environment;
		}
		return worldDriver?.TryApply(sample) ?? false;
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
		frame.Time = Math.Max(0, ManualWorld.Time);
		var existing = replace ? WorldTimeline.Keyframes.FirstOrDefault(k => k.Id == SelectedWorldKeyId) : null;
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
