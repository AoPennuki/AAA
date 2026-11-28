using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private sealed record WorkspaceTrackEditSnapshot(string Id, ActorTimeline Root, ActorAnimationTimeline Animation, bool Loop, float LoopDuration,ActorAppearanceArchive? Appearance,string Group,bool Collapsed,bool Visible,bool GroupVisible,string[] DisabledTracks,bool IndependentOffHand);
	private sealed record AnimationTrackEditSnapshot(string Id, ActorAnimationTimeline Timeline);
	private sealed record WorkspaceEditSnapshot(WorkspaceTrackEditSnapshot[] Actors, AnimationTrackEditSnapshot[] AnimationTracks, string? ActorScope = null);

	public bool HasAnyTimelineKeyframes => HasNonWorldTimelineKeyframes || WorldTimeline.Keyframes.Count > 0;

	internal bool HasNonWorldTimelineKeyframes => sceneObjects.Any(x=>x.Keys.Count+x.Cues.Count>0) || CameraTimeline.Keyframes.Count + CameraTimeline.LensKeyframes.Count
		+ CameraTimeline.FovKeyframes.Count + CameraTimeline.DistanceKeyframes.Count + CameraTimeline.DofKeyframes.Count > 0
		|| ActorTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(ActorAnimationTimeline)
		|| ActorWorkspaceEntries.Any(a => a.RootTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(a.AnimationTimeline))
		|| ActorAnimationTracks.Any(a => TimelineMath.HasActorAnimationContent(a.Timeline));

	public void ClearAllTimelineTracks()
	{
		bool previousCamera = preserveCameraDuringCleanup;
		bool previousScene = preserveSceneObjectsDuringCleanup;
		preserveCameraDuringCleanup = preserveSceneObjectsDuringCleanup = true;
		try
		{
		StopAll();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		PushTimelineUndoSnapshot(includeWorkspace: true);
		RestoreReferenceAudio(null);
        foreach(var entry in sceneObjects){entry.Keys.Clear();entry.Cues.Clear();}
		ClearCameraTimeline();
		ClearActorTimeline();
		ClearActorAnimationTimeline();
		foreach (var actor in ActorWorkspaceEntries)
		{
			actor.RootTimeline = new ActorTimeline { Binding = CloneBinding(actor.Binding), TrajectoryColor = actor.RootTimeline.TrajectoryColor };
			actor.AnimationTimeline = new ActorAnimationTimeline { Binding = CloneBinding(actor.Binding) };
		}
		foreach (var track in ActorAnimationTracks)
			track.Timeline = new ActorAnimationTimeline { Binding = CloneBinding(track.Binding) };
		AfterTimelineBulkEdit();
		SyncActorWorkspaceDuration();
		SyncMultiActorAnimationDuration();
		ActorWorkspaceState.CurrentTime = 0;
		SetDirectorCurrentTime(0, evaluate: false);
		sceneObjectDriver?.SetPaused(false);
		ResetSceneFrameEditor();
		EvaluateSceneObjects(DirectorCurrentTime);
		ClearTimelineKeySelection();
		}
		finally
		{
			preserveCameraDuringCleanup = previousCamera;
			preserveSceneObjectsDuringCleanup = previousScene;
		}
	}

	private WorkspaceEditSnapshot CreateWorkspaceEditSnapshot(string? actorScope = null) => new(
		ActorWorkspaceEntries.Where(a => actorScope == null || a.Id == actorScope).Select(a => new WorkspaceTrackEditSnapshot(a.Id, AuthoredRootClone(a.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording ? ActorTimeline : a.RootTimeline), AuthoredAnimationClone(a.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording ? ActorAnimationTimeline : a.AnimationTimeline), a.LoopPlayback, a.LoopDuration,CaptureAppearanceForArchive(a),a.GroupName,a.GroupCollapsed,a.Visible,a.GroupVisible,a.DisabledTracks.ToArray(),a.IndependentOffHand)).ToArray(),
		actorScope == null ? ActorAnimationTracks.Select(a => new AnimationTrackEditSnapshot(a.Id, AuthoredAnimationClone(a.Timeline))).ToArray() : [], actorScope);

	private void RestoreWorkspaceEditSnapshot(WorkspaceEditSnapshot snapshot)
	{
		foreach (var saved in snapshot.Actors)
		{
			var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == saved.Id);
			if (actor == null) continue;
			actor.LoopPlayback = saved.Loop; actor.LoopDuration = saved.LoopDuration;
            actor.DisabledTracks=saved.DisabledTracks.ToHashSet(System.StringComparer.Ordinal);
            if(nativeBoneRecording&&actor.Id==nativeBoneRecordActorId)actor.DisabledTracks.Add(ActorBoneLanes.Rendered);
            actor.GroupName=saved.Group;actor.GroupCollapsed=saved.Collapsed;actor.GroupVisible=saved.GroupVisible;SetActorVisibility(actor.Id,saved.Visible);
			actor.RootTimeline = CloneActorTimeline(saved.Root);
			actor.AnimationTimeline = CloneActorAnimationTimeline(saved.Animation);
			actor.IndependentOffHand = saved.IndependentOffHand;
			ApplyArchivedAppearance(actor,saved.Appearance);
		}
		foreach (var saved in snapshot.AnimationTracks)
		{
			var track = ActorAnimationTracks.FirstOrDefault(a => a.Id == saved.Id);
			if (track != null) track.Timeline = CloneActorAnimationTimeline(saved.Timeline);
		}
		SyncMultiActorAnimationDuration();
		SyncActorWorkspaceDuration();
	}
}
