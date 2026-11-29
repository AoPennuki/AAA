using System.Text.Json.Serialization;
namespace TimelineRecorder.Timeline;
[JsonSerializable(typeof(CameraTimeline))]
[JsonSerializable(typeof(CameraTimelineFile))]
[JsonSerializable(typeof(CameraLensKeyframe))]
[JsonSerializable(typeof(CameraDofKeyframe))]
[JsonSerializable(typeof(ActorVfxEventKeyframe))]
[JsonSerializable(typeof(ActorTimeline))]
[JsonSerializable(typeof(ActorAnimationTimeline))]
[JsonSerializable(typeof(SceneProjectFile))]
[JsonSerializable(typeof(ActorProjectFile))]
[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true)]
internal partial class TimelineJsonContext : JsonSerializerContext { }
