using System;

namespace TimelineRecorder.Timeline;

public sealed class ActorAnimationKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public float Time { get; set; }

	public uint Slot { get; set; }

	public ushort ActionTimelineId { get; set; }

	public float Speed { get; set; } = 1f;

	public bool Interrupt { get; set; } = true;

	// Brio BlendTimeline: play a native timeline without replacing BaseOverride.
	public bool Blend { get; set; }
}

public readonly record struct ActorAnimationPhase(uint Slot, ushort ActionTimelineId, float SourceSeconds, bool Blend);
