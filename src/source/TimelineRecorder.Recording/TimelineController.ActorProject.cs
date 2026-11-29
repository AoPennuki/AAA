using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	public string ActorProjectStatus { get; private set; } = string.Empty;
	internal void SetActorProjectError(string message) => ActorProjectStatus = message;

	public string DefaultActorProjectPath(string actorId)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId);
		string name = actor?.DisplayName ?? "actor";
		foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
		return Path.Combine(Path.GetDirectoryName(SceneProjectPath) ?? ".", name + ".gaactor");
	}

	public void SaveActorProject(string actorId, string path)
	{
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId)
			?? throw new InvalidOperationException("角色目标已删除。");
		var animation = AuthoredAnimationClone(actor.AnimationTimeline);
		var project = new ActorProjectFile
		{
			Actor = new SceneActorSlot
			{
				ActorSlot = ActorWorkspaceEntries.ToList().IndexOf(actor) + 1,
				LoopPlayback = actor.LoopPlayback, LoopDuration = actor.LoopDuration,
				RoleLabel = actor.DisplayName,DisabledTracks=actor.DisabledTracks.ToArray(),Visible=actor.Visible,GroupName=actor.GroupName,GroupCollapsed=actor.GroupCollapsed,GroupVisible=actor.GroupVisible,
				SavedBindingMetadata = CloneBinding(actor.Binding),
				IndependentOffHand = actor.IndependentOffHand,
				Appearance=CaptureAppearanceForArchive(actor),VirtualActor=actorSpawnDriver?.Owns(actor.Binding)==true,
				RootTimeline = AuthoredRootClone(actor.RootTimeline),
				AnimationTimeline = animation
			}
		};
		foreach (var gaze in animation.GazeKeyframes.Where(g => g.NativeMode == 1))
		{
			if (gaze.NativeTargetId != 0)
			{
				var matches = ActorWorkspaceEntries.Select((a, i) => new { Actor = a, Slot = i + 1 })
					.Where(a => GazeTargetMatches(a.Actor.Binding,gaze.NativeTargetId)).ToArray();
				gaze.TargetActorSlot = matches.Length == 1 ? matches[0].Slot : 0;
			}
			int slot = gaze.TargetActorSlot;
			if (slot > 0 && slot <= ActorWorkspaceEntries.Count && !project.GazeTargets.Any(t => t.ActorSlot == slot))
				project.GazeTargets.Add(new() { ActorSlot = slot, SavedBindingMetadata = CloneBinding(ActorWorkspaceEntries[slot - 1].Binding) });
		}
		TimelineIo.SaveActorProject(path, project);
		ActorProjectStatus = "已保存完整角色工程：" + path;
	}

	public void ImportActorProject(string actorId, string path)
	{
		// Parse/validate before stopping playback or changing any timeline.
		var project = TimelineIo.LoadActorProject(path);
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId)
			?? throw new InvalidOperationException("角色目标已删除。");
		ValidateArchivedRenderedTakes(project.Actor.AnimationTimeline, actor.DisplayName);
		var root = AuthoredRootClone(project.Actor.RootTimeline);
		var animation = AuthoredAnimationClone(project.Actor.AnimationTimeline);
		root.Binding = CloneBinding(actor.Binding);
		animation.Binding = CloneBinding(actor.Binding);
		foreach (var key in root.Keyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.Keyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.LipKeyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.NativeEyeKeyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.ParameterKeyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.RaceKeyframes) key.Id = NewKeyframeId();
		foreach (var key in animation.VfxEvents) key.Id = NewKeyframeId();
		foreach (var gaze in animation.GazeKeyframes)
		{
			gaze.Id = NewKeyframeId();
			if (gaze.NativeMode != 1) continue;
			var target = gaze.TargetActorSlot == project.Actor.ActorSlot
				|| (gaze.NativeTargetId != 0 && GazeTargetMatches(project.Actor.SavedBindingMetadata,gaze.NativeTargetId)) ? actor : null;
			if (target == null)
			{
				var saved = project.GazeTargets.FirstOrDefault(t => t.ActorSlot == gaze.TargetActorSlot)?.SavedBindingMetadata;
				if (saved != null)
				{
					var matches = ActorWorkspaceEntries.Where(a => SameActorBinding(a.Binding, saved)).ToArray();
					if (matches.Length == 0 && !string.IsNullOrWhiteSpace(saved.Name))
						matches = ActorWorkspaceEntries.Where(a => a.Binding.Name == saved.Name).ToArray();
					if (matches.Length == 1) target = matches[0];
				}
			}
			gaze.NativeTargetId = target==null?0:GazeTargetId(target.Binding);
			gaze.TargetActorSlot = target == null ? 0 : ActorWorkspaceEntries.ToList().IndexOf(target) + 1;
		}
		StopAll();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId, workspaceKind: WorkspaceEditKind.ActorProject);
		actor.RootTimeline = root;
		actor.AnimationTimeline = animation;
		actor.LoopPlayback = project.Actor.LoopPlayback; actor.LoopDuration = project.Actor.LoopDuration;
        actor.DisabledTracks=(project.Actor.DisabledTracks??System.Array.Empty<string>()).ToHashSet(System.StringComparer.Ordinal);actor.GroupName=project.Actor.GroupName??"";actor.GroupCollapsed=project.Actor.GroupCollapsed;actor.GroupVisible=project.Actor.GroupVisible;SetActorVisibility(actor.Id,project.Actor.Visible);
		actor.IndependentOffHand = project.Actor.IndependentOffHand;
		bool appearanceApplied=ApplyArchivedAppearance(actor,project.Actor.Appearance);
		RefreshCurrentEditorsFromSelectedWorkspace();
		AfterTimelineBulkEdit();
		SyncActorWorkspaceDuration();
		ActorProjectStatus = "已导入完整角色工程至 " + actor.DisplayName + "：" + path;
		if(!appearanceApplied)ActorProjectStatus+="；外观恢复未成功，请检查角色状态。";
	}

	public string DefaultBoneLaneProjectPath(string actorId, string lane)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId);
		string name = actor?.DisplayName ?? "actor";
		foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
		string extension = lane == ActorBoneLanes.Face ? ".gaface" : lane == ActorBoneLanes.Rendered ? ".garender" : ".gaaik";
		return Path.Combine(Path.GetDirectoryName(SceneProjectPath) ?? ".", name + extension);
	}

	public void SaveBoneLaneProject(string actorId, string path, string lane)
	{
		if (lane is not (ActorBoneLanes.Body or ActorBoneLanes.Face or ActorBoneLanes.Rendered)) throw new ArgumentOutOfRangeException(nameof(lane));
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId) ?? throw new InvalidOperationException("角色目标已删除。");
		var animation = AuthoredAnimationClone(actor.AnimationTimeline);
		animation.Keyframes.Clear(); animation.LipKeyframes.Clear(); animation.GazeKeyframes.Clear();
		animation.NativeEyeKeyframes.Clear(); animation.ParameterKeyframes.Clear(); animation.RaceKeyframes.Clear(); animation.VfxEvents.Clear();
		animation.BoneTracks = animation.BoneTracks
			.Where(track => ActorBoneLanes.For(track) == lane)
			.Select(CloneBoneTrack).ToList();
		animation.RenderedBoneTakes = lane == ActorBoneLanes.Rendered
			? animation.RenderedBoneTakes.Where(take => animation.BoneTracks.Any(track => track.RenderedTakeId == take.Id)).ToList()
			: new();
		animation.Binding = CloneBinding(actor.Binding);
		string skeletonIdentity = lane == ActorBoneLanes.Rendered
			? GetBoneSkeletonIdentity(actor.Binding) ?? string.Empty
			: string.Empty;
		TimelineIo.SaveActorProject(path, new ActorProjectFile
		{
			Actor = new SceneActorSlot
			{
				RoleLabel = actor.DisplayName,
				SavedBindingMetadata = CloneBinding(actor.Binding),
				BoneSkeletonIdentity = skeletonIdentity,
				AnimationTimeline = animation,
			}
		});
		ActorProjectStatus = $"已保存{(lane == ActorBoneLanes.Face ? "面部" : lane == ActorBoneLanes.Rendered ? "渲染结果" : "IK 姿态")}工程：{path}";
	}

	private static IEnumerable<RenderedSpan> ArchivedRenderedSpans(ActorAnimationTimeline animation, bool changed, bool includeUnranged = false)
	{
		var named = animation.RenderedBoneTakes.ToDictionary(range => range.Id, StringComparer.Ordinal);
		foreach (var track in animation.BoneTracks)
		{
			if (!track.RenderedCapture || track.Keyframes.Count == 0) continue;
			if (named.TryGetValue(track.RenderedTakeId, out var range)) yield return new(track.Bone, range, changed);
			else if (includeUnranged) yield return new(track.Bone,
				new("", track.Keyframes.Min(k => k.Time), track.Keyframes.Max(k => k.Time)), changed);
		}
	}

	private static void ValidateSceneRenderedTakes(SceneProjectFile project)
	{
		foreach (var slot in project.Actors)
			ValidateArchivedRenderedTakes(slot.AnimationTimeline, $"#{slot.ActorSlot} {slot.RoleLabel}");
	}

	private static void ValidateArchivedRenderedTakes(ActorAnimationTimeline animation, string actor) =>
		RequireDisjointRenderedTakes(ArchivedRenderedSpans(animation, changed: true), actor);

	private static void RequireDisjointRenderedTakes(IEnumerable<RenderedSpan> spans, string actor)
	{
		if (FindRenderedTakeConflict(spans) is not { } pair) return;
		static string Describe(ActorBoneTakeRange r) =>
			$"{(r.Id.Length == 0 ? "(legacy)" : r.Id)} [{r.StartTime:R}, {r.EndTime:R}]";
		var bone = pair.First.Bone;
		throw new InvalidDataException($"渲染 Take 重叠，{actor} / {bone.Name} ({bone.Slot}, {bone.Partial})，" +
			$"{Describe(pair.First.Range)} / {Describe(pair.Second.Range)}");
	}

	// Prepare exclusively on the detached archive. Timestamp rounding can merge previously distinct keys or Takes.
	private static List<ActorBoneTakeRange> PrepareRenderedTakeImport(List<ActorBoneTrack> tracks,
		List<ActorBoneTakeRange> sourceRanges, ActorAnimationTimeline? existing, string actor, bool append)
	{
		var used = tracks.Select(t => t.RenderedTakeId).ToHashSet(StringComparer.Ordinal);
		var ranges = sourceRanges.Where(r => used.Contains(r.Id)).ToDictionary(r => r.Id, StringComparer.Ordinal);
		if (used.Contains(string.Empty))
		{
			var unassigned = tracks.Where(t => t.RenderedTakeId.Length == 0);
			ranges.Add(string.Empty, new("", unassigned.Min(t => t.Keyframes[0].Time), unassigned.Max(t => t.Keyframes[^1].Time)));
		}
		var occupied = existing == null ? [] : ArchivedRenderedSpans(existing, changed: false, includeUnranged: true).ToArray();
		bool rebase = append && occupied.Length != 0;
		float sourceStart = ranges.Values.Min(r => r.StartTime), destinationStart = sourceStart;
		if (rebase)
		{
			float end = Math.Max(occupied.Max(s => s.Range.EndTime), existing!.BoneTracks
				.Where(t => t.RenderedCapture && t.Keyframes.Count != 0).Max(t => t.Keyframes.Max(k => k.Time)));
			destinationStart = Math.Max(end + 1f / 60f, MathF.BitIncrement(end));
		}
		float Place(float value)
		{
			float time = rebase ? (float)(((double)value - sourceStart) + destinationStart) : value;
			if (time < 0 || !float.IsFinite(time)) throw new InvalidDataException("追加后的渲染 Take 时间超出范围。");
			return time;
		}
		var placed = ranges.Values.ToDictionary(r => r.Id,
			r => r with { StartTime = Place(r.StartTime), EndTime = Place(r.EndTime) }, StringComparer.Ordinal);
		foreach (var range in ranges.Values)
			if (range.StartTime < range.EndTime && placed[range.Id].StartTime == placed[range.Id].EndTime)
				throw new InvalidDataException($"追加位置的时间精度不足以保留渲染 Take {range.Id} 的区间。");
		RequireDisjointRenderedTakes(tracks.Select(t => new RenderedSpan(t.Bone, placed[t.RenderedTakeId], true)).Concat(occupied), actor);

		var mapped = placed.ToDictionary(p => p.Key, p => p.Value with { Id = NewKeyframeId() }, StringComparer.Ordinal);
		foreach (var track in tracks)
		{
			float previous = float.NegativeInfinity;
			for (int index = 0; index < track.Keyframes.Count; index++)
			{
				var key = track.Keyframes[index];
				float time = Place(key.Time);
				if (time <= previous)
					throw new InvalidDataException($"追加位置的时间精度不足以保留骨骼 {track.Bone.Name} 的相邻关键帧。");
				track.Keyframes[index] = key with { Id = NewKeyframeId(), Time = time };
				previous = time;
			}
			track.RenderedTakeId = mapped[track.RenderedTakeId].Id;
		}
		return mapped.Values.ToList();
	}

	private string? GetBoneSkeletonIdentity(ActorBinding binding)
	{
		var bones = boneDriver?.ListCaptureBones(binding);
		if (bones == null || bones.Count == 0) return null;
		return BoneParameterLogCodec.ComputeSkeletonIdentity(bones);
	}

	public void ImportBoneLaneProject(string actorId, string path, string lane, bool? replaceExisting = null,
		bool preserveImportedTimes = false)
	{
		if (lane is not (ActorBoneLanes.Body or ActorBoneLanes.Face or ActorBoneLanes.Rendered)) throw new ArgumentOutOfRangeException(nameof(lane));
		ImportBoneLaneProject(actorId, path, TimelineIo.LoadActorProject(path), lane,
			replaceExisting ?? lane != ActorBoneLanes.Rendered, preserveImportedTimes);
	}

	private void ImportBoneLaneProject(string actorId, string path, ActorProjectFile project, string lane,
		bool replaceLane, bool preserveImportedTimes)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == actorId) ?? throw new InvalidOperationException("角色目标已删除。");
		bool legacyRenderedIdentity = false;
		if (lane == ActorBoneLanes.Rendered)
		{
			var savedBinding = project.Actor.SavedBindingMetadata;
			bool hasSavedBinding = savedBinding != null &&
				(savedBinding.GameObjectId != 0 || savedBinding.EntityId != 0 || savedBinding.ObjectIndex != 0 ||
				 !string.IsNullOrWhiteSpace(savedBinding.Name));
			if (hasSavedBinding && !SameSceneBinding(actor.Binding, savedBinding!))
				throw new InvalidDataException("渲染结果存档来源角色与当前角色绑定不一致，未导入任何关键帧。");

			string savedIdentity = project.Actor.BoneSkeletonIdentity ?? string.Empty;
			if (!string.IsNullOrWhiteSpace(savedIdentity))
			{
				string currentIdentity = GetBoneSkeletonIdentity(actor.Binding)
					?? throw new InvalidDataException("无法读取当前角色骨架映射，渲染结果存档未导入。");
				if (!string.Equals(currentIdentity, savedIdentity, StringComparison.Ordinal))
					throw new InvalidDataException("渲染结果存档骨架映射与当前角色不一致，未导入任何关键帧。");
			}
			legacyRenderedIdentity = !hasSavedBinding || string.IsNullOrWhiteSpace(savedIdentity);
		}
		var imported = project.Actor.AnimationTimeline.BoneTracks
			.Where(track => ActorBoneLanes.For(track) == lane && (lane != ActorBoneLanes.Rendered || track.Keyframes.Count != 0)).ToList();
		if (imported.Count == 0)
			throw new InvalidDataException($"存档中没有可导入的{(lane == ActorBoneLanes.Face ? "面部" : lane == ActorBoneLanes.Rendered ? "渲染结果" : "IK 姿态")}骨骼轨道。");
		var importedTakeRanges = new List<ActorBoneTakeRange>();
		if (lane == ActorBoneLanes.Rendered)
		{
			var current = replaceLane ? null : GroupActorTimelines(actor).Animation;
			importedTakeRanges = PrepareRenderedTakeImport(imported, project.Actor.AnimationTimeline.RenderedBoneTakes,
				current, actor.DisplayName, append: !preserveImportedTimes);
		}
		else
			foreach (var track in imported)
				for (int i = 0; i < track.Keyframes.Count; i++) track.Keyframes[i] = track.Keyframes[i] with { Id = NewKeyframeId() };

		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId);
		if (replaceLane)
		{
			actor.AnimationTimeline.BoneTracks.RemoveAll(track => ActorBoneLanes.For(track) == lane);
			if (lane == ActorBoneLanes.Rendered) actor.AnimationTimeline.RenderedBoneTakes.Clear();
		}
		actor.AnimationTimeline.RenderedBoneTakes.AddRange(importedTakeRanges);
		actor.AnimationTimeline.BoneTracks.AddRange(imported);
		var mergedTracks = actor.AnimationTimeline.BoneTracks
			.GroupBy(track => (track.Bone, track.RenderedCapture, TakeId: track.RenderedCapture ? track.RenderedTakeId : string.Empty))
			.Select(group =>
			{
				var first = group.First();
				foreach (var duplicate in group.Skip(1)) first.Keyframes.AddRange(duplicate.Keyframes);
				return first;
			})
			.ToList();
		actor.AnimationTimeline.BoneTracks = mergedTracks;
		actor.AnimationTimeline.BoneTracks.Sort((left, right) =>
		{
			int byName = left.Bone.Name.CompareTo(right.Bone.Name, StringComparison.Ordinal);
			return byName != 0 ? byName : left.RenderedTakeId.CompareTo(right.RenderedTakeId, StringComparison.Ordinal);
		});
		RefreshCurrentEditorsFromSelectedWorkspace();
		AfterTimelineBulkEdit();
		SyncActorWorkspaceDuration();
		ActorProjectStatus = $"已导入{(lane == ActorBoneLanes.Face ? "面部" : lane == ActorBoneLanes.Rendered ? "渲染结果" : "IK 姿态")}工程至 {actor.DisplayName}：{path}";
		if (legacyRenderedIdentity)
			ActorProjectStatus += "；该旧档缺少完整角色/骨架身份，无法确认来源一致性。";
	}

	private static ActorBoneTrack CloneBoneTrack(ActorBoneTrack track) => new()
	{
		Bone = track.Bone,
		RenderedCapture = track.RenderedCapture,
		RenderedTakeId = track.RenderedTakeId,
		Keyframes = new(track.Keyframes),
	};

	internal void SaveActorParameterProject(string id, string path)
	{
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var actor = ActorWorkspaceEntries.FirstOrDefault(candidate => candidate.Id == id)
			?? throw new InvalidOperationException("角色目标已删除。");
		var frames = AuthoredAnimationClone(actor.AnimationTimeline).ParameterKeyframes;
		if (frames.Count == 0) throw new InvalidOperationException("请先记录角色参数关键帧。");
		TimelineIo.SaveActorProject(path, new ActorProjectFile
		{
			Actor = new SceneActorSlot
			{
				RoleLabel = actor.DisplayName,
				AnimationTimeline = new ActorAnimationTimeline { ParameterKeyframes = frames },
			},
		});
		ActorProjectStatus = "已保存角色参数：" + path;
	}

	internal void ImportActorParameterProject(string id, string path)
	{
		var frames = TimelineIo.LoadActorProject(path).Actor.AnimationTimeline.ParameterKeyframes;
		if (frames.Count == 0) throw new InvalidDataException("存档中没有角色参数关键帧。");
		var actor = ActorWorkspaceEntries.FirstOrDefault(candidate => candidate.Id == id)
			?? throw new InvalidOperationException("角色目标已删除。");
		ApplyActorParameterFrames(actor, frames);
		ActorProjectStatus = "已导入角色参数：" + path;
	}

	internal void CopyActorTracks(string id)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(candidate => candidate.Id == id);
		if (actor == null) return;
		ActorProjectStatus = CopyTimelineTrack("actor", id) ? "已复制角色轨道：" + actor.DisplayName : "没有可复制的角色轨道。";
	}

	internal void PasteActorTracks(string id)
	{
		if (ActorWorkspaceEntries.FirstOrDefault(candidate => candidate.Id == id) is not { } actor) return;
		ActorProjectStatus = PasteTimelineTrack("actor", id) ? "已粘贴角色轨道：" + actor.DisplayName : TimelineKeyClipboardStatus;
	}

	private void ApplyActorParameterFrames(TimelineActorEntity actor, IReadOnlyList<ActorParameterKeyframe> frames)
	{
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actor.Id);
		float time = ActorAnimationPlaybackSample(actor).Time;
		var result = new List<ActorParameterKeyframe>(frames.Count);
		foreach (var frame in frames)
		{
			var copy = frame.Clone();
			copy.Id = NewKeyframeId();
			result.Add(copy);
		}
		actor.AnimationTimeline.ParameterKeyframes = result.OrderBy(frame => frame.Time).ToList();
		RefreshCurrentEditorsFromSelectedWorkspace();
		AfterTimelineBulkEdit();
		SyncActorWorkspaceDuration();
		ApplyActorParametersAtTime(actor.AnimationTimeline, actor.Binding, time);
		if (SelectedActorWorkspaceEntry?.Id == actor.Id) ReadActorParameters();
	}
}
