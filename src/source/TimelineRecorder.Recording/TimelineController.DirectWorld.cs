using System;
using System.Collections.Generic;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private WorldKeyframe? directWorldFrame;
	private (byte WeatherId, double End)[]? directWeatherSequence;
	private double directMinute, directWeatherSeconds;
	private bool previewWeatherUsesCustomSky;
	private bool PreviewWeatherInCurrentSky => !previewWeatherUsesCustomSky || WorldTimeline.CustomSkyEnabled != false;
	internal bool ManualWeatherChecked => ManualWorld.ApplyWeather &&
		(HasWorldKeyDraft || directWorldFrame?.ApplyWeather != true || PreviewWeatherInCurrentSky);
	public bool IsDirectWeatherPlaying => directWeatherSequence != null && PreviewWeatherInCurrentSky;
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
		roomWorldWeatherEdit++;
		directWorldFrame ??= new() { ApplyWeather = false, ApplyTime = false };
		directWeatherSequence = null;
		previewWeatherUsesCustomSky = CustomSkyActive;
		directWorldFrame.ApplyWeather = ManualWorld.ApplyWeather;
		directWorldFrame.WeatherId = ManualWorld.WeatherId;
		return ApplyWorldOutput();
	}

	public bool PreviewWorldTime()
	{
		roomWorldTimeEdit++;
		directWorldFrame ??= new() { ApplyWeather = false, ApplyTime = false };
		IsDirectTimePlaying = false;
		directWorldFrame.ApplyTime = ManualWorld.ApplyTime;
		directWorldFrame.SetSecondOfDay(ManualWorld.SecondOfDay);
		directWorldFrame.DayOfMonth = ManualWorld.DayOfMonth;
		return ApplyWorldOutput();
	}

	public void StartDirectTime()
	{
		roomWorldTimeEdit++;
		directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
		directWorldFrame.ApplyTime = true;
		directWorldFrame.SetSecondOfDay(ManualWorld.SecondOfDay);
		directWorldFrame.DayOfMonth = ManualWorld.DayOfMonth;
		directWorldFrame.TimeSpeed = ManualWorld.TimeSpeed;
		directMinute = ManualWorld.SecondOfDay / 60d;
		IsDirectTimePlaying = true;
		ApplyWorldOutput();
	}

	public void StopDirectTime()
	{
		roomWorldTimeEdit++;
		IsDirectTimePlaying = false;
		if (roomTime is { } held)
		{
			directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
			directWorldFrame.ApplyTime = true;
			directWorldFrame.SetSecondOfDay(held.Second);
			directWorldFrame.DayOfMonth = held.Day;
		}
		if (!HasWorldKeyDraft && directWorldFrame is { ApplyTime: true } frame)
		{
			ManualWorld.SetSecondOfDay(frame.SecondOfDay);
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
		roomWorldWeatherEdit++;
		previewWeatherUsesCustomSky = CustomSkyActive;
		directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
		directWorldFrame.ApplyWeather = true;
		directWorldFrame.WeatherId = sequence[0].WeatherId;
		directWeatherSeconds = 0;
		directWeatherSequence = sequence.ToArray();
		ApplyWorldOutput();
	}

	public void StopDirectWeather()
	{
		roomWorldWeatherEdit++;
		if (roomWeather is { } held)
		{
			directWorldFrame ??= new() { ApplyTime = false, ApplyWeather = false };
			directWorldFrame.ApplyWeather = true;
			directWorldFrame.WeatherId = held;
			previewWeatherUsesCustomSky = CustomSkyActive;
		}
		FinishDirectWeather();
	}

	private void FinishDirectWeather()
	{
		directWeatherSequence = null;
		if (!HasWorldKeyDraft && directWorldFrame is { ApplyWeather: true } frame)
			ManualWorld.WeatherId = frame.WeatherId;
	}

	public void StopDirectWorld()
	{
		roomWorldTimeEdit++;
		roomWorldWeatherEdit++;
		directWeatherSequence = null;
		IsDirectTimePlaying = false;
		directWorldFrame = null;
		ReleaseTimelineWorld();
		ApplyWorldOutput();
	}

	private void UpdateDirectWorld(float delta)
	{
		if (directWorldFrame is not { } frame || !HasDirectWorldControl) return;
		if (IsDirectTimePlaying)
		{
			if (!HasWorldKeyDraft) frame.TimeSpeed = ManualWorld.TimeSpeed;
			directMinute = Anamnesis.TimePlayback.Advance(directMinute, delta, frame.TimeSpeed);
			frame.SetSecondOfDay((int)(directMinute * 60d + .0000001));
			if (!HasWorldKeyDraft) ManualWorld.SetSecondOfDay(frame.SecondOfDay);
		}
		if (PreviewWeatherInCurrentSky && directWeatherSequence is { } sequence)
		{
			directWeatherSeconds += delta * WorldTimeline.WeatherPlaybackSpeed;
			double total = sequence[^1].End;
			if (LoopDirectWeather) directWeatherSeconds %= total;
			if (directWeatherSeconds >= total)
			{
				frame.WeatherId = sequence[^1].WeatherId;
				FinishDirectWeather();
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
