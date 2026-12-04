namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTransportPanel
{
	internal void ClearCurrentTimelineTrack()
	{
		string track = state.ActiveTimelineTrack;
		if (track is "world" or "environment") controller.ClearWorldLane(track == "environment");
		else if (track is "scene-transform" or "scene-cue" && controller.SelectedSceneObject is { } scene)
			controller.ClearSceneObjectTrack(scene.Id, track);
		else if (track is "camera" or "lens" or "fov" or "distance" or "dof") controller.ClearTimelineTrack(track);
		else if (controller.SelectedActorWorkspaceEntry is { } actor) controller.ClearTimelineTrack(track == "anim" ? "base_anim" : track, actor.Id);
		ClearSelection();
	}
}
