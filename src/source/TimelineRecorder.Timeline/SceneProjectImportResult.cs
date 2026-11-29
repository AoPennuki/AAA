using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

public sealed class SceneProjectImportResult
{
	public int ProjectActorCount { get; init; }

	public int CurrentActorCount { get; init; }

	public int ImportedActorCount { get; init; }

	public int RemappedCameraActorLinks { get; init; }

	public List<int> MissingActorSlots { get; init; } = new List<int>();
	public int CreatedVirtualActors { get; init; }
	public List<int> FailedAppearanceSlots { get; init; } = new();
}
