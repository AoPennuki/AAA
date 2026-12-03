using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

// Native slots do not expose a restart counter. Use the scheduler clock only
// for confirmed finite clips, and carry the observation with the snapshot.
internal sealed class NativeAnimationObservations
{
    private const long MaximumRestartObservationGapMs = 250;
    private const float RestartThresholdSeconds = .12f;

    private sealed record Slot(ushort Id, bool OneShot, float Phase, long SampledAt, long StartedAt);
    private readonly Dictionary<uint, Slot> slots = new();
    private long sampledAt = -1;

    internal IReadOnlyList<ActorAnimationPhase> Observe(IReadOnlyList<ActorAnimationKeyframe> clips,
        IReadOnlyList<ActorAnimationPhase> phases, long now, Func<ushort, bool> isOneShot)
    {
        if (now <= sampledAt) return phases;
        sampledAt = now;
        foreach (var (slot, observed) in slots)
            if (!clips.Any(clip => clip.Slot == slot && !clip.Blend && clip.ActionTimelineId == observed.Id))
                slots.Remove(slot);

        List<ActorAnimationPhase>? annotated = null;
        for (int i = 0; i < phases.Count; i++)
        {
            var phase = phases[i];
            if (phase.Blend) continue;
            var previous = slots.GetValueOrDefault(phase.Slot);
            bool oneShot = previous?.OneShot ?? isOneShot(phase.ActionTimelineId);
            long started = previous?.StartedAt ?? now;
            if (oneShot && previous != null && now - previous.SampledAt <= MaximumRestartObservationGapMs &&
                phase.SourceSeconds <= RestartThresholdSeconds && previous.Phase - phase.SourceSeconds >= RestartThresholdSeconds)
                started = now;

            slots[phase.Slot] = new(phase.ActionTimelineId, oneShot, phase.SourceSeconds, now, started);
            if (!oneShot) continue;
            annotated ??= new List<ActorAnimationPhase>(phases);
            annotated[i] = phase with { NativeStartedAtMs = started };
        }
        return annotated ?? phases;
    }

    internal void Clear()
    {
        slots.Clear();
        sampledAt = -1;
    }
}
