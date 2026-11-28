// © Anamnesis. Licensed under the MIT license.
// Extracted from Services/TimeService.cs UpdatePlayback/CheckTime in the
// user's legacy-unlocked source. AAA supplies its director elapsed time;
// external-process polling and the WPF stopwatch are unnecessary in Dalamud.
using System;

namespace Anamnesis;

internal static class TimePlayback
{
	public static double Advance(double playbackTimeOfDay, double deltaSeconds, double PlaybackSpeed)
	{
		playbackTimeOfDay = Mod(playbackTimeOfDay + (Math.Max(0, deltaSeconds) * Math.Max(0.01, PlaybackSpeed)), 1440);
		return playbackTimeOfDay;
	}
	public static long ToEorzeaSeconds(double minute, int day) => (long)minute * 60 + 86400 * (day - 1);
	private static double Mod(double value, double mod) => ((value % mod) + mod) % mod;
}
