using System;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTransportPanel(TimelineController controller, PluginWindow window, DirectorConsoleState state)
{
	private string? environmentKeyStatus;

	internal void AddKeyframeForActiveTrack()
	{
		if (TimelineController.TrackParameter(state.ActiveTimelineTrack) is { } channel) { controller.AddActorParameterKeyframe(channel); return; }
		if (state.ActiveTimelineTrack == "special") { controller.AddAllActorParameterKeyframes(); return; }
		switch (state.ActiveTimelineTrack)
		{
		case "blend": controller.AddBlendAnimationKeyframe(); break;
		case "race": controller.AddActorRaceKeyframe(); break;
		case ActorBoneLanes.All: controller.AddBoneKeyFromDraft(); break;
		case ActorBoneLanes.Body: controller.AddSelectedBonePoseKeys(); break;
		case ActorBoneLanes.Face: controller.AddSelectedFaceControlKeys(KeyframeInterpolationMode.Smooth); break;
		case ActorBoneLanes.Rendered: break;
		case "world": controller.ManualWorld.Time = controller.DirectorCurrentTime; controller.AddWorldKeyframe(); break;
		case "environment": environmentKeyStatus = controller.AddEnvironmentKeyAtCursor(); break;
        case "scene-transform":
        case "scene-cue":
            if (controller.SelectedSceneObject is { } scene)
                controller.AddSceneObjectKey(scene.Id, cue: state.ActiveTimelineTrack == "scene-cue");
            break;
        case TimelineController.ScenePartLane:
            controller.AddScenePartKey();
            break;
		case "gaze": controller.AddActorGazeKeyframeAtCurrentTime(); controller.CaptureCurrentAnimationToSelectedWorkspaceEntry(); break;
		case "native_eye": if (controller.ReadNativeEye()) { controller.BeginTimelineEdit(); controller.AddNativeEyeKeyframe(); } break;
		case "dof": controller.BeginTimelineEdit(); controller.AddCameraDofKeyframeAtCurrentTime(); break;
		case "lip": controller.BeginTimelineEdit(); controller.AddActorLipKeyframeAtCurrentTime(); controller.CaptureCurrentAnimationToSelectedWorkspaceEntry(); break;
		case "vfx": controller.BeginTimelineEdit(); controller.AddActorVfxEventAtCurrentTime(); controller.CaptureCurrentAnimationToSelectedWorkspaceEntry(); break;
		case "fov":
			controller.BeginTimelineEdit();
			controller.AddCameraFovKeyframeAtCurrentTime();
			break;
		case "distance":
			controller.BeginTimelineEdit();
			controller.AddCameraDistanceKeyframeAtCurrentTime();
			break;
		case "root":
			controller.BeginTimelineEdit();
			controller.AddActorKeyframeAtCurrentTime();
			controller.CaptureCurrentRootToSelectedWorkspaceEntry();
			break;
		case "anim":
			controller.BeginTimelineEdit();
			controller.AddActorAnimationKeyframeAtCurrentTime();
			controller.CaptureCurrentAnimationToSelectedWorkspaceEntry();
			break;
		case "lens":
			controller.BeginTimelineEdit();
			controller.AddCameraLensKeyframeAtCurrentTime();
			break;
		default:
			controller.AddCameraKeyframeGroup();
			break;
		}
	}

	private static string TrackLabel(string track)
	{
		return track switch
		{
			"fov" => "FOV", 
			"environment" => UiText.T("环境编辑器", "Environment Editor", "環境エディター"),
			"distance" => UiText.T("视距", "Zoom"), 
			"root" => UiText.T("角色位移", "Root", "ルート"),
			ActorBoneLanes.Body => UiText.T("身体骨骼", "Body Bones", "体のボーン"),
			ActorBoneLanes.Face => UiText.T("面部骨骼", "Facial Bones", "表情ボーン"),
			"race" => UiText.T("种族切换","Race Change"),
			"anim" => UiText.T("角色动画", "Animation", "アニメーション"), 
			"lens" => UiText.T("相机参数", "Lens", "レンズ"), 
			_ => UiText.T("相机", "Camera", "カメラ"), 
		};
	}
}
