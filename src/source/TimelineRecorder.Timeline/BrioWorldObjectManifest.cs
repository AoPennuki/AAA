using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

public sealed class BrioWorldObjectManifest
{
	public int Version { get; set; } = 1;

	public List<BrioWorldObjectBinding> Objects { get; set; } = new List<BrioWorldObjectBinding>();
}
