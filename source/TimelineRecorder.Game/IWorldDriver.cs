using System;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public interface IWorldDriver : IDisposable
{
	string Status { get; }
	bool TryRead(out WorldKeyframe frame);
	bool TryApply(WorldKeyframe frame);
	void Reset();
	void Update();
}
