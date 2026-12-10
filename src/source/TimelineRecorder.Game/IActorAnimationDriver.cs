using System.Collections.Generic;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface IActorAnimationDriver
{
	string Status { get; }

	bool TryRead(ActorBinding binding, out ActorAnimationKeyframe frame);
    TimelineStance? ReadTimelineStance(ActorBinding binding) => null;
    bool TryApplyTimelineStance(ActorBinding binding, TimelineStance stance) => false;
	bool TryReadPlaybackSample(ActorBinding binding,uint slot,out AnimationPlaybackSample sample){sample=default;return false;}
    bool TryReadTimelineSample(ActorBinding binding,ushort id,uint slot,out AnimationPlaybackSample sample){sample=default;return false;}

	bool TryReadAll(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames);
    bool TryReadForModelRedraw(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames) =>
        TryReadAll(binding, out frames);

	bool TryApply(ActorBinding binding, ActorAnimationKeyframe frame);
    bool TryApplyOnce(ActorBinding binding,ActorAnimationKeyframe frame)=>TryApply(binding,frame);
    bool TryGetClipTiming(ActorBinding binding,ushort id,out AnimationClipTiming? timing){timing=null;return false;}
    // Native playback clocks only. These APIs never capture or write bone poses.
    bool TryPause(ActorBinding binding) => false;
    bool TryResume(ActorBinding binding) => false;
    bool TrySeek(ActorBinding binding, ActorAnimationKeyframe frame, float sourceSeconds) => false;
    bool TryPositionActiveMotion(ActorBinding binding, ActorAnimationKeyframe frame, float sourceSeconds) => false;
    void UpdatePlaybackControls() { }
    bool TryReadNativeMotion(ActorBinding binding, ushort id, out NativeMotionClock clock){clock=default;return false;}
    void CancelSeek(ActorBinding binding) { }


	bool TryApplyOverallSpeed(ActorBinding binding, float speed);

    bool TryApplyTimelineSpeed(ActorBinding binding,ushort id,uint slot,float speed) => TryApplySpeed(binding,slot,speed);
	bool TryApplySpeed(ActorBinding binding, uint slot, float speed);

	bool TryReset(ActorBinding binding);

	void ResetAll();
	void ResetAllExcept(IReadOnlyCollection<ActorBinding> preservedBindings) => ResetAll();
}

public readonly record struct TimelineStance(byte ModelState, bool WeaponDrawn);

public readonly record struct AnimationPlaybackSample(ushort TimelineId,float Timestamp,bool HasScheduler,float Speed,uint Slot=0);

public readonly record struct NativeMotionClock(float Duration,float PlaybackSpeed);
