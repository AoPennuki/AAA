using System;
using System.Collections.Generic;
using System.Linq;

namespace TimelineRecorder.Timeline;

public static class ActorLipPresets
{
	public const string None = "None";

	public static IReadOnlyList<ActorLipPreset> All { get; } = new _003C_003Ez__ReadOnlyArray<ActorLipPreset>(new ActorLipPreset[28]
	{
		new ActorLipPreset("None", 0),
		new ActorLipPreset("speak/whisper_short", 626),
		new ActorLipPreset("speak/whisper_middle", 627),
		new ActorLipPreset("speak/whisper_long", 628),
		new ActorLipPreset("speak/normal_short", 629),
		new ActorLipPreset("speak/normal_middle", 630),
		new ActorLipPreset("speak/normal_long", 631),
		new ActorLipPreset("speak/shout_short", 632),
		new ActorLipPreset("speak/shout_middle", 633),
		new ActorLipPreset("speak/shout_long", 634),
		new ActorLipPreset("speak/whisper_short_nolip", 0),
		new ActorLipPreset("speak/whisper_middle_nolip", 0),
		new ActorLipPreset("speak/whisper_long_nolip", 0),
		new ActorLipPreset("speak/normal_short_nolip", 0),
		new ActorLipPreset("speak/normal_middle_nolip", 0),
		new ActorLipPreset("speak/normal_long_nolip", 0),
		new ActorLipPreset("speak/shout_short_nolip", 0),
		new ActorLipPreset("speak/shout_middle_nolip", 0),
		new ActorLipPreset("speak/shout_long_nolip", 0),
		new ActorLipPreset("speak/whisper_short2", 0),
		new ActorLipPreset("speak/whisper_middle2", 0),
		new ActorLipPreset("speak/whisper_long2", 0),
		new ActorLipPreset("speak/normal_short2", 0),
		new ActorLipPreset("speak/normal_middle2", 0),
		new ActorLipPreset("speak/normal_long2", 0),
		new ActorLipPreset("speak/shout_short2", 0),
		new ActorLipPreset("speak/shout_middle2", 0),
		new ActorLipPreset("speak/shout_long2", 0)
	});

	public static ushort ResolveActionTimelineId(string preset, ushort fallback = 0)
	{
		ActorLipPreset actorLipPreset = All.FirstOrDefault((ActorLipPreset x) => string.Equals(x.Name, preset, StringComparison.OrdinalIgnoreCase));
		if (actorLipPreset.ActionTimelineId == 0)
		{
			return fallback;
		}
		return actorLipPreset.ActionTimelineId;
	}

	public static string NameFromActionTimelineId(ushort actionTimelineId)
	{
		if (actionTimelineId == 0)
		{
			return "None";
		}
		ActorLipPreset actorLipPreset = All.FirstOrDefault((ActorLipPreset x) => x.ActionTimelineId == actionTimelineId);
		if (string.IsNullOrWhiteSpace(actorLipPreset.Name))
		{
			return $"ActionTimeline/{actionTimelineId}";
		}
		return actorLipPreset.Name;
	}

	public static string NormalizeName(string? preset)
	{
		if (!string.IsNullOrWhiteSpace(preset))
		{
			return preset.Trim();
		}
		return "None";
	}
}
