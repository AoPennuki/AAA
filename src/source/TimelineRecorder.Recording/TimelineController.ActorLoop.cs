using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	public void SetActorLoop(string actorId, bool loop, float? duration = null)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId); if (actor == null) return;
		CaptureCurrentEditorsToSelectedWorkspaceEntry(); PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId);
		if(!loop)StopGroupActorPlayback(actorId);
        actor.LoopPlayback = loop;
		if (duration.HasValue && float.IsFinite(duration.Value)) actor.LoopDuration = Math.Max(0, duration.Value);
	}
	private static float LastAuthoredTime<T>(List<T> keys, Func<T,string> id, Func<T,float> time)
	{
		for (int i = keys.Count - 1; i >= 0; i--) if (!IsPlaybackHold(id(keys[i]))) return time(keys[i]);
		return 0;
	}
	private float ActorLoopPeriod(TimelineActorEntity actor, bool previewLoop = false)
	{
		if (!actor.LoopPlayback && !previewLoop) return 0;
		if (actor.LoopDuration > 0) return actor.LoopDuration;
		var root = actor.RootTimeline; var anim = actor.AnimationTimeline;
		float length = LastAuthoredTime(anim.Keyframes, static k=>k.Id, static k=>k.Time);
		length = Math.Max(length, LastAuthoredTime(anim.LipKeyframes, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, LastAuthoredTime(anim.GazeKeyframes, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, LastAuthoredTime(anim.NativeEyeKeyframes, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, LastAuthoredTime(anim.ParameterKeyframes, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, LastAuthoredTime(anim.RaceKeyframes, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, LastAuthoredTime(anim.VfxEvents, static k=>k.Id, static k=>k.Time));
		length = Math.Max(length, TimelineMath.ActorBoneDuration(anim, actor.DisabledTracks));
		return Math.Max(ToDirectorActorAnimationTime(length), ToDirectorActorRootTime(LastAuthoredTime(root.Keyframes, static k=>k.Id, static k=>k.Time)));
	}
	private float ActorRootTime(TimelineActorEntity actor, float time) => WrapActorRootTime(time, ActorLoopPeriod(actor));

	private float WrapActorRootTime(float time, float period)
	{
		if (period <= .0005f) return time;
		float directorTime = ToDirectorActorRootTime(time);
		return directorTime < period ? time : (directorTime % period) * ActorRootPlaybackScale;
	}
	private float ActorAnimationTime(TimelineActorEntity actor, float time)
	{
		float period = ActorLoopPeriod(actor);
		if (period <= .0005f) return time;
		float directorTime = ToDirectorActorAnimationTime(time);
		// Keep the authored actor timestamp until the timeline actually wraps.
		return directorTime < period ? time : (directorTime % period) * ActorAnimationPlaybackScale;
	}
	private void TriggerActorEntryAtOrBefore(TimelineActorEntity actor, float time)
	{
		foreach (var key in LatestActorAnimationFramesAtOrBefore(actor.AnimationTimeline,time)) TryApplyPlaybackActorAnimation(actor.Binding,key);
		TriggerVfxAtOrBefore(actor.AnimationTimeline,actor.Binding,time);
	}
	public bool ResetManualActorAnimation()
	{
		var binding = SelectedActorWorkspaceEntry?.Binding ?? actorDriver.CurrentBinding;
		if(binding==null)return false;
		if(SelectedActorWorkspaceEntry is {} actor)StopGroupActorPlayback(actor.Id);
        StopManualAnimationLoop(binding);
		if(!ObserveMirrorAnimation(binding, null, actorAnimationDriver.TryReset(binding)))return false;
		if (actorAnimationDriver.TryRead(binding,out var frame)) manualActorAnimationFrame = CloneActorAnimationFrame(frame);
		return true;
	}
}
