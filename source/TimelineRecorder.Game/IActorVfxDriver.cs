using System;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface IActorVfxDriver : IDisposable
{
	string Status { get; }

	bool IsGPosing { get; }

	bool TryPlay(ActorBinding binding, ActorVfxEventKeyframe frame);

	void ReleaseEvents(ActorBinding caster, float? afterTime = null) { }

	void ReleaseBinding(ActorBinding actor) { }

	bool TryPreview(ActorBinding binding, ActorVfxEventKeyframe frame) => TryPlay(binding, frame);

	void Reset();
}
