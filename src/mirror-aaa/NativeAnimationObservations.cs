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

    internal const int MaxPulseDurationMs = 250;
    private const int MaxCompletedPulses = 64;

    internal sealed record Pulse(ActorAnimationKeyframe Clip, long StartedAt, int DurationMs, bool SnapshotFallback)
    {
        internal long EventAt => SnapshotFallback ? StartedAt + DurationMs : StartedAt;
    }
    internal readonly record struct Detection(ActorAnimationKeyframe Clip, long At, bool Once);
    private readonly Dictionary<uint, (Detection Detection, float? Phase, long SampledAt)> detectedSlots = [];
    private readonly List<Detection> detections = [];

    internal IReadOnlyList<ActorAnimationPhase> Detect(IReadOnlyList<ActorAnimationKeyframe> clips,
        IReadOnlyList<ActorAnimationPhase> phases, long now, Func<ushort, bool> isOneShot,
        IReadOnlyDictionary<(uint Slot, bool Blend), string> authoredLanes)
    {
        foreach (var (slot, active) in detectedSlots)
        {
            bool authored = authoredLanes.ContainsKey((slot, false));
            if (!authored && clips.Any(clip => clip.Slot == slot && !clip.Blend && clip.ActionTimelineId != 0)) continue;
            if (!authored)
                AddDetection(new(new ActorAnimationKeyframe { Id = string.Empty, Slot = slot, Interrupt = true }, now, false));
            detectedSlots.Remove(slot);
        }
        var result = new List<ActorAnimationPhase>(phases);
        foreach (var clip in clips)
        {
            if (clip.ActionTimelineId == 0 || clip.Blend || authoredLanes.ContainsKey((clip.Slot, false))) continue;
            int index = result.FindIndex(phase => !phase.Blend && phase.Slot == clip.Slot &&
                phase.ActionTimelineId == clip.ActionTimelineId);
            float? phaseSeconds = index >= 0 ? result[index].SourceSeconds : null;
            bool tracked = detectedSlots.TryGetValue(clip.Slot, out var previous);
            bool changed = !tracked || previous.Detection.Clip.ActionTimelineId != clip.ActionTimelineId;
            bool restarted = tracked && previous.Detection.Once && now > previous.SampledAt &&
                now - previous.SampledAt <= MaximumRestartObservationGapMs && phaseSeconds is { } current &&
                previous.Phase is { } last && current <= RestartThresholdSeconds && last - current >= RestartThresholdSeconds;
            var detection = previous.Detection;
            if (changed || restarted)
            {
                detection = new(clip, now, changed ? isOneShot(clip.ActionTimelineId) : detection.Once);
                AddDetection(detection);
            }
            detectedSlots[clip.Slot] = (detection, phaseSeconds, now);
            if (!detection.Once) continue;
            var phase = new ActorAnimationPhase(clip.Slot, clip.ActionTimelineId, phaseSeconds ?? 0, false)
                { NativeStartedAtMs = detection.At };
            if (index >= 0) result[index] = phase;
            else result.Add(phase);
        }
        return result;
    }

    private void AddDetection(Detection detection)
    {
        if (detections.Count == MaxCompletedPulses) detections.RemoveAt(0);
        detections.Add(detection);
    }

    internal IReadOnlyList<Detection> TakeDetections()
    {
        if (detections.Count == 0) return [];
        var batch = detections.ToArray();
        detections.Clear();
        return batch;
    }

    private sealed record Slot(ActorAnimationKeyframe Clip, bool OneShot, float Phase, long SampledAt,
        long StartedAt, bool CopiedToSnapshot);
    private readonly List<Pulse> completed = [];
    private readonly Dictionary<uint, Slot> slots = new();
    private long sampledAt = -1;
    private bool endedPublishedAction;

    internal IReadOnlyList<ActorAnimationPhase> Observe(IReadOnlyList<ActorAnimationKeyframe> clips,
        IReadOnlyList<ActorAnimationPhase> phases, long now, Func<ushort, bool> isOneShot)
    {
        if (now <= sampledAt) return phases;
        sampledAt = now;
        foreach (var (slot, observed) in slots)
        {
            if (clips.Any(clip => clip.Slot == slot && !clip.Blend && clip.ActionTimelineId == observed.Clip.ActionTimelineId))
                continue;
            Complete(observed, now);
            slots.Remove(slot);
        }

        List<ActorAnimationPhase>? annotated = null;
        for (int i = 0; i < phases.Count; i++)
        {
            var phase = phases[i];
            if (phase.Blend) continue;
            var clip = clips.FirstOrDefault(clip => clip.Slot == phase.Slot && !clip.Blend &&
                clip.ActionTimelineId == phase.ActionTimelineId);
            if (clip == null) continue;
            var previous = slots.GetValueOrDefault(phase.Slot);
            bool oneShot = previous?.OneShot ?? isOneShot(phase.ActionTimelineId);
            if (oneShot && previous != null && now - previous.SampledAt <= MaximumRestartObservationGapMs &&
                phase.SourceSeconds <= RestartThresholdSeconds && previous.Phase - phase.SourceSeconds >= RestartThresholdSeconds)
            {
                Complete(previous, now);
                previous = null;
            }
            var active = new Slot(clip, oneShot, phase.SourceSeconds, now, previous?.StartedAt ?? now,
                previous?.CopiedToSnapshot ?? false);
            slots[phase.Slot] = active;
            if (!oneShot) continue;
            annotated ??= new List<ActorAnimationPhase>(phases);
            annotated[i] = phase with { NativeStartedAtMs = active.StartedAt };
        }
        return annotated ?? phases;
    }

    internal void ForgetSlot(uint slot)
    {
        slots.Remove(slot);
        detectedSlots.Remove(slot);
        detections.RemoveAll(change => change.Clip.Slot == slot);
        completed.RemoveAll(pulse => pulse.Clip.Slot == slot);
    }

    internal IReadOnlyList<Pulse> CopyToSnapshot(IReadOnlyList<ActorAnimationPhase> phases, out bool preserveTransition)
    {
        preserveTransition = endedPublishedAction;
        endedPublishedAction = false;
        foreach (var phase in phases)
        {
            if (phase.Blend || phase.NativeStartedAtMs is not { } started ||
                !slots.TryGetValue(phase.Slot, out var active) || active.StartedAt != started || active.CopiedToSnapshot) continue;
            slots[phase.Slot] = active with { CopiedToSnapshot = true };
            preserveTransition = true;
        }

        if (completed.Count == 0) return [];
        var pulses = completed.ToArray();
        completed.Clear();
        return pulses;
    }

    private void Complete(Slot slot, long now)
    {
        long duration = now - slot.StartedAt;
        if (!slot.OneShot) return;
        if (slot.CopiedToSnapshot) endedPublishedAction = true;
        if (duration is <= 0 or > MaxPulseDurationMs) return;
        if (completed.Count == MaxCompletedPulses) completed.RemoveAt(0);
        completed.Add(new(slot.Clip, slot.StartedAt, (int)duration, slot.CopiedToSnapshot));
    }

    internal void Clear()
    {
        completed.Clear();
        slots.Clear();
        detectedSlots.Clear();
        detections.Clear();
        sampledAt = -1;
        endedPublishedAction = false;
    }
}
