using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public sealed class SceneProjectFile
{
	public SceneProjectFile() { }

	[JsonConstructor]
	public SceneProjectFile(string projectName, CameraTimeline camera, WorldTimeline world, List<SceneActorSlot> actors,
		List<SceneObjectEntry> sceneObjects, SceneDirectorSettings director, SceneAudioReference audioReference)
	{
		if (string.IsNullOrWhiteSpace(projectName) && camera == null && world == null && actors == null &&
			sceneObjects == null && director == null && audioReference == null)
			throw new InvalidDataException("文件中缺少 AAA 场景工程的内容。");
		ProjectName = projectName ?? string.Empty;
		Camera = camera ?? Camera;
		World = world ?? World;
		Actors = actors ?? Actors;
		SceneObjects = sceneObjects ?? SceneObjects;
		Director = director ?? Director;
		AudioReference = audioReference;
	}

	public int Version { get; set; } = 1;

	public string ProjectName { get; set; } = string.Empty;

	public float Duration { get; set; }

	public CameraTimeline Camera { get; set; } = new CameraTimeline();
	public WorldTimeline World { get; set; } = new();
	public SceneAudioReference AudioReference { get; set; }
    public List<SceneObjectEntry> SceneObjects {get;set;}=new();

	public List<SceneActorSlot> Actors { get; set; } = new List<SceneActorSlot>();

	public List<SceneCameraActorLink> CameraActorLinks { get; set; } = new List<SceneCameraActorLink>();

	public List<TimelineKeyGroup> KeyGroups { get; set; } = new List<TimelineKeyGroup>();

	public SceneDirectorSettings Director { get; set; } = new SceneDirectorSettings();
}
