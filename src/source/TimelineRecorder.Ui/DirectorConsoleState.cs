using System.Collections.Generic;
using System.Numerics;

namespace TimelineRecorder.Ui;

internal sealed class DirectorConsoleState
{
	public bool ShowTimelineSettings { get; set; }
	public bool BoneWorkspace { get; set; }
	public bool RequestBoneWorkspaceOpen { get; set; }
	public BoneNameMode BoneNameMode { get; set; }
	public TimelineRecorder.Timeline.TimelineGrid Grid { get; set; } = new TimelineRecorder.Timeline.TimelineGrid(60);
	public float KeyframeDragAnchorTime { get; set; }
	public float KeyframeDragMinimumTime { get; set; }
	public bool ActorTrackOverview { get; set; }
	public HashSet<string> ExpandedSpecialActorIds { get; } = new();
	public bool RequestAutomaticTrackOrder { get; set; }
	public DirectorSelectionKind Selection { get; set; } = DirectorSelectionKind.Actor;
	public bool IsSceneSelection => Selection is DirectorSelectionKind.SceneObject or DirectorSelectionKind.SceneLight;
	public bool EditFurnitureGroup;

	public string? SelectedActorId { get; set; }

	public bool ActorPickerVisible { get; set; }

	public int LastActorSelectionIndex { get; set; } = -1;

	public int SelectedCameraKeyIndex { get; set; } = -1;

	public int SelectedCameraLensKeyIndex { get; set; } = -1;

	public int SelectedCameraFovKeyIndex { get; set; } = -1;

	public int SelectedCameraDistanceKeyIndex { get; set; } = -1;

	public int SelectedCameraDofKeyIndex { get; set; } = -1;

	public int SelectedActorRootKeyIndex { get; set; } = -1;

	public int SelectedActorAnimationKeyIndex { get; set; } = -1;

	public int SelectedActorLipKeyIndex { get; set; } = -1;

	public int SelectedActorGazeKeyIndex { get; set; } = -1;


	public int SelectedActorVfxKeyIndex { get; set; } = -1;

	public (string RoleId, TimelineRecorder.Timeline.ActorBoneId Bone, string KeyId)? SelectedBoneKey { get; set; }

	public HashSet<string> SelectedTimelineKeys { get; } = new HashSet<string>();

	public bool IsBoxSelecting { get; set; }

	public bool IsTimelineScrubbing { get; set; }

	public bool IsKeyframeDragging { get; set; }

	public bool KeyframeDragMoved { get; set; }

	public bool KeyframeDragUndoStarted { get; set; }

	public Vector2 BoxSelectStart { get; set; }

	public Vector2 BoxSelectEnd { get; set; }

	public Vector2 KeyframeDragStartMouse { get; set; }

	public float KeyframeDragAppliedSeconds { get; set; }

	public float MoveSelectedKeyframesDelta { get; set; }

	public float TimelineScrollSeconds { get; set; }

	public float TimelineZoom { get; set; } = 1f;
	public float TimelineScale { get; set; } = 1f;
	public void ZoomTimeline(float wheel, bool uniform)
	{
		float factor = System.MathF.Pow(1.12f, wheel);
		if (uniform) TimelineScale = System.Math.Clamp(TimelineScale * factor, .5f, 2.5f);
		else TimelineZoom = System.Math.Clamp(TimelineZoom * factor, .2f, 4f);
	}

	public string ActiveTimelineTrack { get; set; } = "camera";

	public string? LastTimelineSelectionTrack { get; set; }

	public int LastTimelineSelectionIndex { get; set; } = -1;

	public HashSet<string> DraggedTimelineKeys { get; } = new HashSet<string>();

	public void ClearTimelineKeySelection()
	{
		SelectedTimelineKeys.Clear();
		SelectedBoneKey = null;
		SelectedCameraKeyIndex = -1;
		SelectedCameraLensKeyIndex = -1;
		SelectedCameraFovKeyIndex = -1;
		SelectedCameraDistanceKeyIndex = -1;
		SelectedCameraDofKeyIndex = -1;
		SelectedActorRootKeyIndex = -1;
		SelectedActorAnimationKeyIndex = -1;
		SelectedActorLipKeyIndex = -1;
		SelectedActorGazeKeyIndex = -1;
		SelectedActorVfxKeyIndex = -1;
		LastTimelineSelectionTrack = null;
		LastTimelineSelectionIndex = -1;
	}
}
