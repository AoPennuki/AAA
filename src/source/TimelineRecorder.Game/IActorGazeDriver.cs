using System;
using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal interface IActorGazePlaybackDriver
{
    void ReleasePlayback(ActorBinding? binding);
    void ReleasePlaybackExcept(IReadOnlyCollection<ActorBinding> preserved);
}

public interface IActorGazeDriver : IDisposable
{
	string Status { get; }

	bool IsGPosing { get; }

	bool IsAvailable { get; }
	bool IsExternalPoseActive => false;

	bool TryRead(ActorBinding binding, out ActorGazePose pose);
	bool TryGetTargetId(ActorBinding binding,out ulong id){id=binding.GameObjectId;return id!=0;}
	bool TryGetTargetWorldPosition(ulong id, out Vector3 target) { target = default; return false; }
	bool TryGetDefaultTarget(ActorBinding binding, out Vector3 target) { target = default; return false; }

	bool TryApply(ActorBinding binding, ActorGazePose pose);
	bool TryApplyLive(ActorBinding binding, ActorGazePose pose) => TryApply(binding, pose);

	void Update();

	void Reset(ActorBinding binding);

	void ResetAll();
}
