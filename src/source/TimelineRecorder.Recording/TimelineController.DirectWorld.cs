using System;
using System.Collections.Generic;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private WorldKeyframe? directWorldFrame;
	private (byte WeatherId, double End)[]? directWeatherSequence;
	private double directMinute, directWeatherSeconds;
	public bool IsDirectWeatherPlaying => directWeatherSequence != null;
	public bool IsDirectTimePlaying { get; private set; }
	public bool LoopDirectWeather { get; set; } = true;
	private bool HasDirectWorldControl => directWorldFrame is { } frame &&
		(frame.ApplyTime || frame.ApplyWeather || frame.Environment != null);

	internal bool PreviewWorldEnvironment()
	{
		directWorldFrame ??= new() { ApplyWeather = false, ApplyTime = false };
		directWorldFrame.Environment = ManualWorld.Environment;
		return ApplyWorldOutput();
	}

	public bool PreviewWeather()
	{
		directWorldFrame ??= new() { ApplyWeather = false, ApplyTime = false };
		directWeatherSequence = null;
		directWorldFrame.ApplyWeather = ManualWorld.ApplyWeather;
		directWorldFrame.WeatherId = ManualWorld.WeatherId;
		return ApplyWorldOutput();
	}

	public bool PreviewWorldTime()
	{
		directWorldFrame ??= new() { ApplyWeather = false, ApplyTime = false };
		IsDirectTimePlaying = false;
		directWorldFrame.ApplyTime = ManualWorld.ApplyTime;
		directWorldFrame.MinuteOfDay = ManualWorld.MinuteOfDay;
		directWorldFrame.DayOfMonth = ManualWorld.DayOfMonth;
		return ApplyWorldOutput();
	}

	public void StartDirectTime()
	{
		directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
		directWorldFrame.ApplyTime = true;
		directWorldFrame.MinuteOfDay = ManualWorld.MinuteOfDay;
		directWorldFrame.DayOfMonth = ManualWorld.DayOfMonth;
		directWorldFrame.TimeSpeed = ManualWorld.TimeSpeed;
		directMinute = ManualWorld.MinuteOfDay;
		IsDirectTimePlaying = true;
		ApplyWorldOutput();
	}

	public void StopDirectTime()
	{
		IsDirectTimePlaying = false;
		if (!HasWorldKeyDraft && directWorldFrame is { ApplyTime: true } frame)
		{
			ManualWorld.MinuteOfDay = frame.MinuteOfDay;
			ManualWorld.DayOfMonth = frame.DayOfMonth;
		}
	}

	public void StartDirectWeatherSequence()
	{
		// Let a running sequence finish with the order and segment boundaries
		// it started with. Editing the sequence prepares the next run.
		var sequence = new List<(byte WeatherId, double End)>();
		double end = 0;
		foreach (var entry in WorldTimeline.WeatherSequence)
		{
			if (entry.WeatherId == 0) continue;
			end += Math.Max(.1f, entry.Seconds);
			sequence.Add((entry.WeatherId, end));
		}
		if (sequence.Count == 0) return;
		directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
		directWorldFrame.ApplyWeather = true;
		directWorldFrame.WeatherId = sequence[0].WeatherId;
		directWeatherSeconds = 0;
		directWeatherSequence = sequence.ToArray();
		ApplyWorldOutput();
	}

	public void StopDirectWeather()
	{
		directWeatherSequence = null;
		if (!HasWorldKeyDraft && directWorldFrame is { ApplyWeather: true } frame)
			ManualWorld.WeatherId = frame.WeatherId;
	}

	public void StopDirectWorld()
	{
		directWeatherSequence = null;
		IsDirectTimePlaying = false;
		directWorldFrame = null;
		ReleaseTimelineWorld();
		worldDriver?.Reset();
	}

	private void UpdateDirectWorld(float delta)
	{
		if (directWorldFrame is not { } frame || !HasDirectWorldControl) return;
		if (IsDirectTimePlaying)
		{
			if (!HasWorldKeyDraft) frame.TimeSpeed = ManualWorld.TimeSpeed;
			directMinute = Anamnesis.TimePlayback.Advance(directMinute, delta, frame.TimeSpeed);
			frame.MinuteOfDay = (int)directMinute;
			if (!HasWorldKeyDraft) ManualWorld.MinuteOfDay = frame.MinuteOfDay;
		}
		if (directWeatherSequence is { } sequence)
		{
			directWeatherSeconds += delta * WorldTimeline.WeatherPlaybackSpeed;
			double total = sequence[^1].End;
			if (LoopDirectWeather) directWeatherSeconds %= total;
			if (directWeatherSeconds >= total)
			{
				frame.WeatherId = sequence[^1].WeatherId;
				StopDirectWeather();
			}
			else
			{
				foreach (var entry in sequence)
				{
					if (directWeatherSeconds >= entry.End) continue;
					frame.WeatherId = entry.WeatherId;
					break;
				}
				if (!HasWorldKeyDraft) ManualWorld.WeatherId = frame.WeatherId;
			}
		}
		ApplyWorldOutput();
	}
}
