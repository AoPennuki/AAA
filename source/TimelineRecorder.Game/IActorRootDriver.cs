using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public enum ActorRootReadSource
{
	Unknown,
	NativeDrawObject,
	NativeGameObject,
	BrioModelTransform,
}

public readonly record struct ActorRootRecordingReference(Vector3 Position, float Yaw);

public interface IActorRootDriver
{
	string Status { get; }
	ActorRootReadSource CurrentReadSource => ActorRootReadSource.Unknown;

	ActorBinding? CurrentBinding { get; }

	IReadOnlyList<ActorBinding> EnumerateActors();
	bool TryGetDistance(ActorBinding binding, out float distance) { distance=0;return false; }

	bool TryBindCurrentTarget();

	bool TryBindActor(ActorBinding binding);

	bool TryRead(out ActorRootKeyframe frame);
	bool TryReadForRecording(out ActorRootKeyframe frame, out ActorRootRecordingReference? reference)
	{
		reference = null;
		return TryRead(out frame);
	}
	bool TryReadActor(ActorBinding binding, out ActorRootKeyframe frame) { frame = new(); return false; }

	bool TryApply(ActorBinding binding, ActorRootKeyframe frame);

	bool TryReset(ActorBinding binding);

	void ResetAll();

	void ForgetSceneState();
}
