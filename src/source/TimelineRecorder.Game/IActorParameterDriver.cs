using System;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface IActorParameterDriver : IDisposable
{
	string Status { get; }
	bool TryRead(ActorBinding binding, ActorParameterChannel channel, out ActorParameterKeyframe frame);
	bool TryApply(ActorBinding binding, ActorParameterKeyframe frame);
	void Reset(ActorBinding binding, ActorParameterChannel? channel = null);
	void ResetAll();
	void Update();
}
