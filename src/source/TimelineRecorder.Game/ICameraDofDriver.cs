using System;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface ICameraDofDriver : IDisposable
{
	string Status { get; }

	bool IsGPosing { get; }
	bool IsAvailable => IsGPosing;

	bool TryRead(out CameraDofKeyframe frame);

	bool TryApply(CameraDofKeyframe frame);

    void SuspendPlayback() { }

	void Reset();
}
