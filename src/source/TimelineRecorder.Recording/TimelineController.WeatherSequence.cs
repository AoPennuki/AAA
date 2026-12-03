using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private const string WeatherSequencePrefix = "aaa-weather-sequence:";

	public void MoveWeatherSequence(int index, int delta)
	{
		var entries = WorldTimeline.WeatherSequence;
		int next = index + delta;
		if (index < 0 || next < 0 || index >= entries.Count || next >= entries.Count || index == next) return;
		EditWeatherSequence(() => (entries[index], entries[next]) = (entries[next], entries[index]));
	}

	internal void SetWeatherPlaybackSpeed(float speed)
	{
		if (!float.IsFinite(speed)) return;
		speed = Math.Clamp(speed, .01f, 10);
		if (speed != WorldTimeline.WeatherPlaybackSpeed)
			EditWeatherSequence(() => WorldTimeline.WeatherPlaybackSpeed = speed);
	}

	internal void SetWeatherSequenceEntry(int index, byte? weatherId = null, float? seconds = null)
	{
		if (index < 0 || index >= WorldTimeline.WeatherSequence.Count ||
			(seconds is { } duration && !float.IsFinite(duration))) return;
		var entry = WorldTimeline.WeatherSequence[index];
		byte weather = weatherId ?? entry.WeatherId;
		float length = Math.Clamp(seconds ?? entry.Seconds, .1f, 86400);
		if (entry.WeatherId == weather && entry.Seconds == length) return;
		EditWeatherSequence(() => { entry.WeatherId = weather; entry.Seconds = length; });
	}

	private void EditWeatherSequence(Action edit)
	{
		var generated = ReadGeneratedWeatherKeys();
		var links = MatchGeneratedWeatherKeys(generated);
		RememberWeatherSequence(generated);
		edit();
		if (generated.Length != 0) RebuildWeatherSequence(generated, links);
	}

	public void RefreshGeneratedWeatherSequence()
	{
		var generated = ReadGeneratedWeatherKeys();
		if (generated.Length != 0) RebuildWeatherSequence(generated, MatchGeneratedWeatherKeys(generated));
	}

	public bool GenerateWeatherSequence(bool recordUndo = true)
	{
		if (!WorldTimeline.WeatherSequence.Any(entry => entry.WeatherId != 0)) return false;
		var generated = ReadGeneratedWeatherKeys();
		if (recordUndo) RememberWeatherSequence(generated);
		RebuildWeatherSequence(generated, MatchGeneratedWeatherKeys(generated));
		return true;
	}

	private static bool IsGeneratedWeatherKey(WorldKeyframe key) =>
		key.Id.StartsWith(WeatherSequencePrefix, StringComparison.Ordinal);

	private WorldKeyframe[] ReadGeneratedWeatherKeys() => WorldTimeline.Keyframes.Where(IsGeneratedWeatherKey).ToArray();

	private void RememberWeatherSequence(IReadOnlyList<WorldKeyframe> generated)
	{
		var tokens = generated.Select(key => TimelineKeyId("world", key.Id)).ToHashSet(StringComparer.Ordinal);
		var groups = timelineKeyGroups.Where(group => group.Members.Any(tokens.Contains))
			.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
		PushEditorUndoSnapshot(CaptureWorldKeyHistory(groups, includeSequence: true), clearRedo: true);
	}

	private Dictionary<WeatherSequenceEntry, string> MatchGeneratedWeatherKeys(IReadOnlyList<WorldKeyframe> generated)
	{
		var links = new Dictionary<WeatherSequenceEntry, string>();
		if (generated.Count == 0) return links;
		var available = generated.Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
		foreach (var entry in WorldTimeline.WeatherSequence)
			if (entry.WeatherId != 0 && entry.GeneratedKeyId is { } id && available.Remove(id))
				links.Add(entry, id);

		// Older projects stored just the generated keys. Match repeated
		// weather IDs in the chronological order of those saved keys.
		foreach (var entry in WorldTimeline.WeatherSequence)
		{
			if (entry.WeatherId == 0 || entry.GeneratedKeyId != null) continue;
			var key = generated.FirstOrDefault(key => key.WeatherId == entry.WeatherId && available.Contains(key.Id));
			if (key == null) continue;
			available.Remove(key.Id);
			links.Add(entry, key.Id);
		}
		return links;
	}

	private void RebuildWeatherSequence(IReadOnlyList<WorldKeyframe> previous, Dictionary<WeatherSequenceEntry, string> links)
	{
		var draft = ReadSelectedWorldDraftKey();
		WorldTimeline.Keyframes.RemoveAll(IsGeneratedWeatherKey);
		var used = new HashSet<string>(StringComparer.Ordinal);
		float time = 0;
		foreach (var entry in WorldTimeline.WeatherSequence)
		{
			if (entry.WeatherId == 0)
			{
				entry.GeneratedKeyId = null;
				continue;
			}

			string id = links.TryGetValue(entry, out var existing) ? existing : WeatherSequencePrefix + NewKeyframeId();
			entry.GeneratedKeyId = id;
			used.Add(id);
			WorldTimeline.Keyframes.Add(new() { Id = id, Time = time, WeatherId = entry.WeatherId, ApplyTime = false });
			WorldTimeline.EndHoldSeconds = Math.Max(.1f, entry.Seconds) / WorldTimeline.WeatherPlaybackSpeed;
			time += WorldTimeline.EndHoldSeconds;
		}
		foreach (var key in previous)
		{
			if (used.Contains(key.Id)) continue;
			ForgetGroupMember("world", key.Id);
			if (SelectedWorldKeyId == key.Id) SelectedWorldKeyId = null;
		}
		WorldTimeline.Normalize();
		RefreshWorldKeyDraft(draft);
		RefreshEditedWorldKeys();
	}

	public void PlayWeatherSequence() => StartDirectWeatherSequence();
}
