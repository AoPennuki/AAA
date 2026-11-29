using System;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public interface IActorSpawnDriver : IDisposable
{
	string Status { get; }
	bool CanSpawn { get; }
	bool TryClone(ActorBinding? source, out ActorBinding created);
	bool Owns(ActorBinding actor);
	bool IsReady(ActorBinding actor)=>true;
	bool TryDelete(ActorBinding actor);
	void Update();
}
