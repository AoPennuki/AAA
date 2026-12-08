#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private string? clipboardTrackKind;
	private Vector3? clipboardRootTrackOffset;
	private sealed record ActorTrackPasteHistory(string Role, ActorTimeline Root, ActorAnimationTimeline? Animation,
		HashSet<string> GroupIds, (int Index, TimelineKeyGroup Group)[] Groups) : EditorUndoSnapshot;

	private ActorTrackPasteHistory CaptureActorTrackPaste(TimelineActorEntity actor, bool includeAnimation,
		HashSet<string>? groupIds = null)
	{
		var actorPrefix = TimelineKeyReference.ActorPrefix(actor.Id);
		var prefix = actorPrefix + (includeAnimation ? "" : "root:");
		var racePrefix = actorPrefix + "race:";
		groupIds ??= timelineKeyGroups.Where(group => group.Members.Any(token =>
		{
			string member = GroupMemberToken(token);
			return member.StartsWith(prefix, StringComparison.Ordinal) && !member.StartsWith(racePrefix, StringComparison.Ordinal);
		}))
			.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
		var groups = timelineKeyGroups.Select((group, index) => (Index: index, Group: group))
			.Where(item => groupIds.Contains(item.Group.Id)).Select(item => (item.Index, item.Group.Clone())).ToArray();
		return new(actor.Id, AuthoredRootClone(actor.RootTimeline),
			includeAnimation ? AuthoredAnimationClone(actor.AnimationTimeline) : null, groupIds, groups);
	}

	private bool SwapActorTrackPaste(ActorTrackPasteHistory saved, out ActorTrackPasteHistory counterpart)
	{
		counterpart = saved;
		var actor = ActorWorkspaceEntries.FirstOrDefault(entry => entry.Id == saved.Role);
		if (actor == null || !CanEditPeerAnimationDuringCapture(actor)) return false;
		bool selected = actor.Id == SelectedActorWorkspaceEntry?.Id;
		if (selected && !IsActorWorkspaceRecording) CaptureCurrentEditorsToSelectedWorkspaceEntry(normalizeTracks: false);
		counterpart = CaptureActorTrackPaste(actor, saved.Animation != null, saved.GroupIds);
		actor.RootTimeline.Keyframes = saved.Root.Keyframes.Select(CloneActorFrame).ToList();
		actor.RootTimeline.AuthoredPositionOffset = saved.Root.AuthoredPositionOffset;
		if (saved.Animation is { } animation)
		{
			var replacement = CloneActorAnimationTimeline(animation);
			replacement.Binding = CloneBinding(actor.Binding);
			replacement.EyeLeadSeconds = actor.AnimationTimeline.EyeLeadSeconds;
			replacement.Version = actor.AnimationTimeline.Version;
			replacement.RaceKeyframes = actor.AnimationTimeline.RaceKeyframes;
			actor.AnimationTimeline = replacement;
		}
		timelineKeyGroups.RemoveAll(group => saved.GroupIds.Contains(group.Id));
		foreach (var (index, group) in saved.Groups)
			timelineKeyGroups.Insert(Math.Min(index, timelineKeyGroups.Count), group.Clone());
		if (selected)
		{
			RefreshCurrentEditorsFromSelectedWorkspace();
			ActorState.SelectedKeyframeId = null;
			SyncActorStateDuration();
			if (saved.Animation != null)
			{
				ActorAnimationState.SelectedKeyframeId = ActorLipState.SelectedKeyframeId =
					ActorGazeState.SelectedKeyframeId = NativeEyeState.SelectedKeyframeId =
					ActorVfxState.SelectedKeyframeId = null;
				SyncActorAnimationStateDuration();
			}
		}
		SyncActorWorkspaceDuration(normalizeTracks: false);
		PublishBonePreview();
		return true;
	}
	public bool SetAnimationKeyframeSpeed(string actorId, string keyId, float speed, bool recordUndo = true)
	{
		if (!float.IsFinite(speed) || speed < 0 || speed > 8) return false;
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId);
		var key = actor?.AnimationTimeline.Keyframes.FirstOrDefault(k => k.Id == keyId);
		if (key == null) return false;
		if (recordUndo) PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId);
		key.Speed = speed;
		RefreshCurrentEditorsFromSelectedWorkspace();
		return true;
	}
	public bool CanPasteTimelineTrack(string track) => HasTimelineKeyClipboard && clipboardTrackKind == track;

	public bool CopyTimelineTrack(string track, string? actorId = null)
	{
		if (!ActorBoneLanes.IsLane(track)) CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var tokens = new List<string>();
		Vector3? rootOffset = null;
		void Add(string lane, string id) => tokens.Add(actorId == null ? TimelineKeyId(lane, id) : TimelineKeyReference.Actor(actorId, lane, id));
		if (actorId == null)
		{
			var camera = AuthoredCameraClone(CameraTimeline);
			if (track == "camera") foreach (var k in camera.Keyframes) Add("camera", k.Id);
			if (track is "lens" or "fov") foreach (var k in camera.FovKeyframes) Add("fov", k.Id);
			if (track is "lens" or "distance") foreach (var k in camera.DistanceKeyframes) Add("distance", k.Id);
			if (track == "lens") foreach (var k in camera.LensKeyframes) Add("lens", k.Id);
			if (track == "dof") foreach (var k in camera.DofKeyframes) Add("dof", k.Id);
		}
		else
		{
			var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId);
			if (actor == null) return false;
			bool bonesOnly = ActorBoneLanes.IsLane(track);
			var root = bonesOnly ? actor.RootTimeline : AuthoredRootClone(actor.RootTimeline);
			var anim = actor.AnimationTimeline;
			if (!bonesOnly) anim = AuthoredAnimationClone(anim);
			else if (actor.Id == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording) anim = ActorAnimationTimeline;
			if (track is "actor" or "root" && root.Keyframes.Count != 0)
			{
				rootOffset = root.AuthoredPositionOffset;
				foreach (var k in root.Keyframes) Add("root", k.Id);
			}
			if (track is "actor" or "anim") foreach (var k in anim.Keyframes) Add("anim", k.Id);
			if (track is "base_anim" or "blend" or "lip")
				foreach (var k in anim.Keyframes.Where(k => AnimationLane(k) == (track == "base_anim" ? "anim" : track))) Add("anim", k.Id);
			if (track is "actor" or "lip") foreach (var k in anim.LipKeyframes) Add("lip", k.Id);
			if (track is "actor" or "gaze") foreach (var k in anim.GazeKeyframes) Add("gaze", k.Id);
			if (track is "actor" or "native_eye") foreach (var k in anim.NativeEyeKeyframes) Add("native_eye", k.Id);
			if (track == "actor" || ActorBoneLanes.IsLane(track)) foreach (var bone in anim.BoneTracks)
				if (track is "actor" or ActorBoneLanes.All || track == ActorBoneLanes.For(bone))
					foreach (var k in bone.Keyframes) Add(ActorBoneLanes.All, k.Id);
			if (track == "race") foreach (var k in anim.RaceKeyframes) Add("race", k.Id);
			if (track is "actor" or "vfx") foreach (var k in anim.VfxEvents) Add("vfx", k.Id);
			foreach (var key in anim.ParameterKeyframes) if (track == "actor" || track == "special" || track == ParameterTrack(key.Channel)) Add("params", key.Id);
		}
		if (!CopyTimelineKeyframes(tokens)) return false;
		clipboardTrackKind = track;
		clipboardRootTrackOffset = rootOffset;
		return true;
	}

	public bool PasteTimelineTrack(string track, string? actorId = null)
	{
		if (!CanPasteTimelineTrack(track)) return false;
		return PasteTimelineKeyframesAt(timelineKeyClipboard.Min(k => k.DirectorTime), actorId, track);
	}

	public void ClearTimelineTrack(string track, string? actorId = null)
	{
		if (actorId != null && !ActorWorkspaceEntries.Any(a => a.Id == actorId)) return;
		StopTimelineForEdit();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId);
		ReplaceTimelineTrackContents(track, actorId);
		RefreshCurrentEditorsFromSelectedWorkspace();
		AfterTimelineBulkEdit();
		SyncActorWorkspaceDuration();
	}

	private void ReplaceTimelineTrackContents(string track, string? actorId, bool preserveRace = false)
	{
		if (actorId == null)
		{
			switch (track)
			{
			case "camera": CameraTimeline.Keyframes.Clear(); break;
			case "lens": CameraTimeline.LensKeyframes.Clear(); CameraTimeline.FovKeyframes.Clear(); CameraTimeline.DistanceKeyframes.Clear(); break;
			case "fov": CameraTimeline.FovKeyframes.Clear(); break;
			case "distance": CameraTimeline.DistanceKeyframes.Clear(); break;
			case "dof": CameraTimeline.DofKeyframes.Clear(); break;
			}
			return;
		}
		var actor = ActorWorkspaceEntries.First(a => a.Id == actorId);
		var anim = actor.AnimationTimeline;
		if (track is "actor" or "root") actor.RootTimeline.Keyframes.Clear();
		if (track is "actor" or "anim") anim.Keyframes.Clear();
		if (track is "base_anim" or "blend" or "lip")
			anim.Keyframes.RemoveAll(k => AnimationLane(k) == (track == "base_anim" ? "anim" : track));
		if (track is "actor" or "lip") anim.LipKeyframes.Clear();
		if (track is "actor" or "gaze") anim.GazeKeyframes.Clear();
		if (track is "actor" or "native_eye") anim.NativeEyeKeyframes.Clear();
		if (track == "actor" || track == ActorBoneLanes.All) anim.BoneTracks.Clear();
		else if (ActorBoneLanes.IsLane(track)) anim.BoneTracks.RemoveAll(bone => ActorBoneLanes.For(bone) == track);
		if (track is "actor" or ActorBoneLanes.All or ActorBoneLanes.Rendered) anim.RenderedBoneTakes.Clear();
		if (!preserveRace && (track is "actor" or "race")) anim.RaceKeyframes.Clear();
		if (track is "actor" or "vfx") anim.VfxEvents.Clear();
		if (track is "actor" or "special") anim.ParameterKeyframes.Clear(); else anim.ParameterKeyframes.RemoveAll(k => ParameterTrack(k.Channel) == track);
	}
}
