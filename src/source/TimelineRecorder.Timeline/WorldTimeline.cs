#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class WorldKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");
	public float Time { get; set; }
	public bool ApplyWeather { get; set; } = true;
	public byte WeatherId { get; set; }
	public bool ApplyTime { get; set; } = true;
	public int MinuteOfDay { get; set; }
	public int DayOfMonth { get; set; } = 1;
	public bool PlayTime { get; set; }
	// Anamnesis: Eorzea minutes per real second.
	public double TimeSpeed { get; set; } = 30;
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public WorldEnvironment? Environment { get; set; }
}

public sealed class WorldTimeline
{
	public List<WeatherSequenceEntry> WeatherSequence { get; set; } = new() { new(), new(), new(), new(), new() };
	public float WeatherPlaybackSpeed { get; set; } = 1;
	public List<WorldKeyframe> Keyframes { get; set; } = new();
	public float EndHoldSeconds { get; set; } = 10;
	public float Duration => Keyframes.Count == 0 ? 0 : Keyframes.Max(k => k.Time) + EndHoldSeconds;
	public void Normalize()
	{
		Keyframes ??= new();
		WeatherSequence ??= new();
		if (!float.IsFinite(WeatherPlaybackSpeed) || WeatherPlaybackSpeed < .01f || WeatherPlaybackSpeed > 10) WeatherPlaybackSpeed = 1;
		foreach (var entry in WeatherSequence) if (entry == null || !float.IsFinite(entry.Seconds) || entry.Seconds < .1f || entry.Seconds > 86400) throw new InvalidDataException("Invalid weather sequence duration.");
		if (!float.IsFinite(EndHoldSeconds) || EndHoldSeconds < 0) EndHoldSeconds = 10;
		foreach (var key in Keyframes)
		{
			if (key == null || !float.IsFinite(key.Time) || key.Time < 0 || key.MinuteOfDay < 0 || key.MinuteOfDay >= 1440
				|| key.DayOfMonth < 1 || key.DayOfMonth > 32 || !double.IsFinite(key.TimeSpeed) || key.TimeSpeed < .01 || key.TimeSpeed > 1440
				|| key.Environment is { IsValid: false })
				throw new InvalidDataException("Invalid weather/time keyframe.");
			if (string.IsNullOrEmpty(key.Id)) key.Id = Guid.NewGuid().ToString("N");
		}
		Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
	}
	public static WorldKeyframe CloneKey(WorldKeyframe key) => new()
	{
		Id = key.Id, Time = key.Time, ApplyWeather = key.ApplyWeather, WeatherId = key.WeatherId,
		ApplyTime = key.ApplyTime, MinuteOfDay = key.MinuteOfDay, DayOfMonth = key.DayOfMonth,
		PlayTime = key.PlayTime, TimeSpeed = key.TimeSpeed, Environment = key.Environment
	};
	public WorldTimeline Clone() => new() { Keyframes = Keyframes.Select(CloneKey).ToList(), EndHoldSeconds = EndHoldSeconds, WeatherPlaybackSpeed = WeatherPlaybackSpeed, WeatherSequence = WeatherSequence.Select(entry => entry.Clone()).ToList() };
	public WorldKeyframe? Sample(float time)
	{
		// Weather and time have independent held channels. A weather-only event
		// must not restart the preceding time progression.
		WorldKeyframe? weather = null, clock = null, environment = null;
		foreach (var key in Keyframes)
		{
			if (key.Time > time) break;
			if (key.ApplyWeather) weather = key;
			if (key.ApplyTime) clock = key;
			if (key.Environment != null) environment = key;
		}
		if (weather == null && clock == null && environment == null) return null;
		var sample = CloneKey(clock ?? weather ?? environment!);
		sample.ApplyWeather = weather != null;
		sample.WeatherId = weather?.WeatherId ?? 0;
		sample.ApplyTime = clock != null;
		sample.Environment = environment?.Environment;
		if (clock != null && clock.PlayTime)
			sample.MinuteOfDay = (int)Anamnesis.TimePlayback.Advance(clock.MinuteOfDay, time - clock.Time, clock.TimeSpeed);
		return sample;
	}
}

public sealed class WeatherSequenceEntry
{
	public byte WeatherId { get; set; }
	public float Seconds { get; set; } = 2;
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? GeneratedKeyId { get; set; }

	internal WeatherSequenceEntry Clone() => new() { WeatherId = WeatherId, Seconds = Seconds, GeneratedKeyId = GeneratedKeyId };
}
