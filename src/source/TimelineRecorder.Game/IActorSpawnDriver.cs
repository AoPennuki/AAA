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
	bool TryRestrictToPresentation(ActorBinding actor) => false;
	bool IsPresentationOnly(ActorBinding actor) => false;
	bool IsReady(ActorBinding actor)=>true;
	ushort? ReadMount(ActorBinding actor) => null;
	bool TrySetMount(ActorBinding actor, ushort mount) => false;
	ActorMountFrame? ReadMountFrame(ActorBinding actor) => ReadMount(actor) is { } id ? new(id, 0, 1) : null;
	bool TryApplyMountFrame(ActorBinding actor, ActorMountFrame mount) => TrySetMount(actor, mount.Id);
	bool TryDelete(ActorBinding actor);
	void UpdateSelectionOutline(ActorBinding? selected) { }
	void Update();
}
