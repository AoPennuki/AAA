using System;
using System.Linq;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Entities.Capabilities;

public sealed class PlaybackCapability(TimelineActorEntity entity) : TimelineCapability(entity)
{
	public TimelineActorEntity Actor => entity;

	public override string Name => "Playback";

	public bool IsEnabled { get; set; } = true;

	public bool IncludeRootTimeline { get; set; } = true;

	public bool IncludeAnimationTimeline { get; set; } = true;

	public bool IsPlaying { get; set; }

	public float LocalTime { get; set; }

	public bool CanPlay
	{
		get
		{
			if (IsEnabled && HasBinding)
			{
				if (!IncludeRootTimeline || Actor.RootTimeline.Keyframes.Count <= 0)
				{
					if (IncludeAnimationTimeline)
					{
						return Actor.AnimationTimeline.Keyframes.Count > 0;
					}
					return false;
				}
				return true;
			}
			return false;
		}
	}

	private bool HasBinding
	{
		get
		{
			if (Actor.Binding.GameObjectId == 0L && Actor.Binding.EntityId == 0 && Actor.Binding.ObjectIndex == 0)
			{
				return !string.IsNullOrWhiteSpace(Actor.Binding.Name);
			}
			return true;
		}
	}

	public bool PlayAt(float time, IActorRootDriver rootDriver, IActorAnimationDriver animationDriver, bool triggerAnimationAtOrBefore,
		IActorSpawnDriver? mounts = null)
	{
		if (!CanPlay)
		{
			return false;
		}
		bool flag = false;
		LocalTime = Math.Max(0f, time);
		if (IncludeRootTimeline && !Actor.DisabledTracks.Contains("root") && Actor.RootTimeline.Keyframes.Count > 0)
		{
			float val = TimelineMath.ActorDuration(Actor.RootTimeline);
			ActorRootKeyframe frame = TimelineMath.Sample(Actor.RootTimeline, Math.Min(LocalTime, val));
			flag |= rootDriver.TryApply(Actor.Binding, frame);
			if (flag && frame.Mount is { IsValid: true } mount && mounts?.Owns(Actor.Binding) == true)
				mounts.TryApplyMountFrame(Actor.Binding, mount);
		}
		if (triggerAnimationAtOrBefore && IncludeAnimationTimeline && Actor.AnimationTimeline.Keyframes.Count > 0)
		{
			ActorAnimationKeyframe actorAnimationKeyframe = (from x in Actor.AnimationTimeline.Keyframes
				where x.Time <= LocalTime + 0.0005f
				orderby x.Time descending
				select x).FirstOrDefault();
			if (actorAnimationKeyframe != null&&!Actor.DisabledTracks.Contains(actorAnimationKeyframe.Blend?"blend":"anim"))
			{
				flag |= animationDriver.TryApply(Actor.Binding, actorAnimationKeyframe);
			}
		}
		IsPlaying = flag;
		return flag;
	}
}
