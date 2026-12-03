using System;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public interface IActorSpawnDriver : IDisposable
{
	string Status { get; }
	bool CanSpawn { get; }
	bool TryClone(ActorBinding? source, out ActorBinding created);
	bool TryCloneNamed(ActorBinding? source, string name, out ActorBinding created) => TryClone(source, out created);
	bool Owns(ActorBinding actor);
	bool IsReady(ActorBinding actor)=>true;
	ushort? ReadMount(ActorBinding actor) => null;
	bool TrySetMount(ActorBinding actor, ushort mount) => false;
	bool TryDelete(ActorBinding actor);
	void Update();
}
