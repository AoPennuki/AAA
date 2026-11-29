using System;
using Brio.Resources;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	public ActorAnimationKeyframe ManualBlendAnimationFrame { get; private set; } = new() { Blend = true, Slot = 1 };

	private void ResolveBlendSlot()
	{
		ManualBlendAnimationFrame.Blend = true;
		var data = GameDataProvider.Instance;
		if (data != null && data.ActionTimelines.TryGetRow(ManualBlendAnimationFrame.ActionTimelineId, out var row))
			ManualBlendAnimationFrame.Slot = Math.Clamp((uint)row.Slot, 0u, 13u);
	}
	public bool ApplyManualBlendAnimation()
	{
		ResolveBlendSlot();
		var binding = SelectedActorWorkspaceEntry?.Binding ?? actorDriver.CurrentBinding;
		if (binding == null || ManualBlendAnimationFrame.ActionTimelineId == 0) return false;
		var frame = CloneActorAnimationFrame(ManualBlendAnimationFrame);
		return ObserveMirrorAnimation(binding, frame, actorAnimationDriver.TryApply(binding, frame));
	}
	public bool ResetManualBlendAnimation()
	{
		var binding = SelectedActorWorkspaceEntry?.Binding ?? actorDriver.CurrentBinding;
		var stop = CloneActorAnimationFrame(ManualBlendAnimationFrame); stop.ActionTimelineId = 0;
		return binding != null && ObserveMirrorAnimation(binding, stop, actorAnimationDriver.TryApply(binding, stop));
	}
	public void AddBlendAnimationKeyframe(bool replace = false)
	{
		ResolveBlendSlot();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		BeginTimelineEdit();
		var frame = CloneActorAnimationFrame(ManualBlendAnimationFrame);
		var existing = replace ? ActorAnimationTimeline.Keyframes.Find(k => k.Id == ActorAnimationState.SelectedKeyframeId && k.Blend) : null;
		if (existing != null) ActorAnimationTimeline.Keyframes.Remove(existing);
		frame.Id = existing?.Id ?? NewKeyframeId(); frame.Time = ActorAnimationState.CurrentTime;
		while (ActorAnimationTimeline.Keyframes.Exists(k => k.Blend && k.Slot == frame.Slot && Math.Abs(k.Time - frame.Time) < .0005f)) frame.Time += .001f;
		ActorAnimationTimeline.Keyframes.Add(frame);
		SortActorAnimationTimeline(); CaptureCurrentAnimationToSelectedWorkspaceEntry();
		ActorAnimationState.SelectedKeyframeId = frame.Id;
	}
}
