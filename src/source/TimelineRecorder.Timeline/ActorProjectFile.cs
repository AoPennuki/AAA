using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

// Reuse the same complete actor slot as .gaaa. Camera, lens and DoF data
// deliberately have no representation in a reusable single-actor project.
public sealed class ActorProjectFile
{
	public string Format { get; set; } = "AAA.ActorProject";
	public int Version { get; set; } = 1;
	public SceneActorSlot Actor { get; set; } = new();
	// Binding metadata only, never other actors' animation tracks. This keeps
	// self/actor look-at targets portable when importing into a different ID.
	public List<ActorProjectTarget> GazeTargets { get; set; } = new();
}

public sealed class ActorProjectTarget
{
	public int ActorSlot { get; set; }
	public ActorBinding SavedBindingMetadata { get; set; } = new();
}
