using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Brio.Game.Actor;

// Extracted from Brio 0.8.0.12 ActionTimelineCapability.BlendTimeline.
// Host adaptation: pass AAA's resolved Character instead of Brio's entity.
internal static unsafe class TimelineBlend
{
	public static void BlendTimeline(Character* character, ushort actionTimeline)
	{
		character->Timeline.TimelineSequencer.PlayTimeline(actionTimeline);
	}
}
