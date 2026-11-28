using System;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private const string PlaybackHoldPrefix = "aaa-playback-hold:";
	private const string LegacyCameraHoldPrefix = "aaa-camera-hold:";
	private string? animationPlaybackHoldId, rootPlaybackHoldId, multiPlaybackHoldId;

	internal static bool IsPlaybackHold(string id) => id != null &&
		(id.StartsWith(PlaybackHoldPrefix, StringComparison.Ordinal) || id.StartsWith(LegacyCameraHoldPrefix, StringComparison.Ordinal));
	private static bool MatchesHold(string id, string prefix) => id != null && id.StartsWith(prefix, StringComparison.Ordinal);
	private static int StripHolds(CameraTimeline timeline, string? prefix = null)
	{
		bool Match(string id) => prefix == null ? IsPlaybackHold(id) : MatchesHold(id, prefix);
		int removed = timeline.Keyframes.RemoveAll(k => Match(k.Id)) + timeline.DofKeyframes.RemoveAll(k => Match(k.Id));
		foreach (var keys in new[] { timeline.LensKeyframes, timeline.FovKeyframes, timeline.DistanceKeyframes })
			removed += keys.RemoveAll(k => Match(k.Id));
		timeline.Duration = TimelineMath.CameraDuration(timeline);
		return removed;
	}
	private static int StripHolds(ActorTimeline timeline, string? prefix = null)
	{
		int removed = timeline.Keyframes.RemoveAll(k => prefix == null ? IsPlaybackHold(k.Id) : MatchesHold(k.Id, prefix));
		timeline.Duration = TimelineMath.ActorDuration(timeline);
		return removed;
	}
	private static int StripHolds(ActorAnimationTimeline timeline, string? prefix = null)
	{
		bool Match(string id) => prefix == null ? IsPlaybackHold(id) : MatchesHold(id, prefix);
		int removed = timeline.GazeKeyframes.RemoveAll(k => Match(k.Id)) + timeline.NativeEyeKeyframes.RemoveAll(k => Match(k.Id)) + timeline.ParameterKeyframes.RemoveAll(k => Match(k.Id)) + timeline.RaceKeyframes.RemoveAll(k => Match(k.Id));
		timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
		return removed;
	}
	private static CameraTimeline AuthoredCameraClone(CameraTimeline timeline) { var copy = CloneCameraTimeline(timeline); StripHolds(copy); return copy; }
	private static ActorTimeline AuthoredRootClone(ActorTimeline timeline) { var copy = CloneActorTimeline(timeline); StripHolds(copy); return copy; }
	private static ActorAnimationTimeline AuthoredAnimationClone(ActorAnimationTimeline timeline) { var copy = CloneActorAnimationTimeline(timeline); StripHolds(copy); return copy; }

	private string BeginPlaybackHold(ref string? scope)
	{
		EndPlaybackHold(ref scope);
		StripHolds(CameraTimeline, LegacyCameraHoldPrefix);
		return scope = PlaybackHoldPrefix + NewKeyframeId() + ":";
	}
	private void EndPlaybackHold(ref string? scope)
	{
		string? prefix = scope;
		scope = null;
		if (prefix == null) return;
		StripHolds(CameraTimeline, prefix);
		StripHolds(ActorTimeline, prefix);
		StripHolds(ActorAnimationTimeline, prefix);
		foreach (var actor in ActorWorkspaceEntries)
		{
			StripHolds(actor.RootTimeline, prefix);
			StripHolds(actor.AnimationTimeline, prefix);
		}
		foreach (var track in ActorAnimationTracks) StripHolds(track.Timeline, prefix);
		SyncCameraStateDuration(); SyncActorStateDuration(); SyncActorAnimationStateDuration();
		SyncActorWorkspaceDuration(); SyncMultiActorAnimationDuration();
	}
	private void AppendCameraHold(string prefix, float time)
	{
		var last = CameraTimeline.Keyframes.LastOrDefault(k => !IsPlaybackHold(k.Id));
		if (last != null)
		{
			var tail = CloneCameraHoldFrame(last);
			tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			CameraTimeline.Keyframes.Add(tail);
		}
		foreach (var keys in new[] { CameraTimeline.LensKeyframes, CameraTimeline.FovKeyframes, CameraTimeline.DistanceKeyframes })
		{
			var lens = keys.LastOrDefault(k => !IsPlaybackHold(k.Id));
			if (lens == null) continue;
			var tail = CloneCameraLensFrame(lens); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			tail.Interpolation = KeyframeInterpolationMode.Smooth; keys.Add(tail);
		}
		var dof = CameraTimeline.DofKeyframes.LastOrDefault(k => !IsPlaybackHold(k.Id));
		if (dof != null)
		{
			var tail = CloneCameraDofFrame(dof); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			tail.Interpolation = KeyframeInterpolationMode.Smooth; CameraTimeline.DofKeyframes.Add(tail);
		}
		SortCameraTimeline();
	}
	private static CameraKeyframe CloneCameraHoldFrame(CameraKeyframe source)
	{
		var hold = CloneCameraFrame(source);
		hold.ArcOffsetHorizontal = hold.ArcOffsetVertical = 0;
		hold.TrimmedIncomingCurve = null;
		hold.IncomingTangents = null;
		hold.IncomingOrbit = null;
		hold.Kind = CameraKeyframeKind.Smooth;
		hold.Interpolation = KeyframeInterpolationMode.Smooth;
		return hold;
	}

	private void RefreshCameraHoldValues()
	{
		Refresh(CameraTimeline.Keyframes, CloneCameraHoldFrame);
		Refresh(CameraTimeline.LensKeyframes, CloneLensHold);
		Refresh(CameraTimeline.FovKeyframes, CloneLensHold);
		Refresh(CameraTimeline.DistanceKeyframes, CloneLensHold);
		Refresh(CameraTimeline.DofKeyframes, CloneDofHold);

		static CameraLensKeyframe CloneLensHold(CameraLensKeyframe source)
		{
			var copy = CloneCameraLensFrame(source);
			copy.Interpolation = KeyframeInterpolationMode.Smooth;
			return copy;
		}
		static CameraDofKeyframe CloneDofHold(CameraDofKeyframe source)
		{
			var copy = CloneCameraDofFrame(source);
			copy.Interpolation = KeyframeInterpolationMode.Smooth;
			return copy;
		}
		static void Refresh<T>(System.Collections.Generic.List<T> keys, Func<T, T> clone) where T : class, ITimedKeyframe
		{
			var source = keys.FindLast(key => !IsPlaybackHold(key.Id));
			for (int index = keys.Count - 1; index >= 0; index--)
			{
				var hold = keys[index];
				if (!IsPlaybackHold(hold.Id)) continue;
				if (source == null || hold.Time <= source.Time)
				{
					keys.RemoveAt(index);
					continue;
				}
				var copy = clone(source);
				copy.Id = hold.Id;
				copy.Time = hold.Time;
				keys[index] = copy;
			}
		}
	}

	private static void AppendRootHold(ActorTimeline timeline, string prefix, float time)
	{
		var last = timeline.Keyframes.LastOrDefault(k => !IsPlaybackHold(k.Id));
		if (last == null) return;
		var tail = CloneActorFrame(last); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
		tail.IncomingBend = default; tail.IncomingTangents = null; tail.Interpolation = KeyframeInterpolationMode.Smooth; timeline.Keyframes.Add(tail);
		timeline.Duration = TimelineMath.ActorDuration(timeline);
	}
	private static void AppendAnimationHold(ActorAnimationTimeline timeline, string prefix, float time)
	{
		foreach (var channel in Enum.GetValues<ActorParameterChannel>())
		{
			var last = timeline.ParameterKeyframes.LastOrDefault(k => k.Channel == channel && !IsPlaybackHold(k.Id));
			if (last == null) continue;
			var tail = last.Clone(); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			timeline.ParameterKeyframes.Add(tail);
		}
		timeline.ParameterKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
        var race=timeline.RaceKeyframes.LastOrDefault(k=>!IsPlaybackHold(k.Id));
        if(race!=null){var tail=race.Clone();tail.Id=prefix+NewKeyframeId();tail.Time=time;timeline.RaceKeyframes.Add(tail);}
        timeline.RaceKeyframes.Sort((a,b)=>a.Time.CompareTo(b.Time));
		foreach (var channel in new[] { ActorGazeChannel.Torso, ActorGazeChannel.Head, ActorGazeChannel.Eyes })
		{
			var last = timeline.GazeKeyframes.LastOrDefault(k => k.Channel == channel && !IsPlaybackHold(k.Id));
			if (last == null) continue;
			var tail = CloneActorGazeFrame(last); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			tail.Interpolation = KeyframeInterpolationMode.Smooth; timeline.GazeKeyframes.Add(tail);
		}
		timeline.GazeKeyframes.Sort(static (a, b) => a.Time.CompareTo(b.Time));
		var eye = timeline.NativeEyeKeyframes.LastOrDefault(k => !IsPlaybackHold(k.Id));
		if (eye != null)
		{
			var tail = CloneNativeEye(eye); tail.Id = prefix + NewKeyframeId(); tail.Time = time;
			tail.Interpolation = KeyframeInterpolationMode.Smooth; timeline.NativeEyeKeyframes.Add(tail);
		}
		timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
	}
	private void BeginAnimationPlaybackHold()
	{
		string prefix = BeginPlaybackHold(ref animationPlaybackHoldId);
		AppendAnimationHold(ActorAnimationTimeline, prefix, TimelineMath.ActorAnimationDuration(ActorAnimationTimeline) + 10f);
		SyncActorAnimationStateDuration();
	}
	private void BeginRootPlaybackHold()
	{
		string prefix = BeginPlaybackHold(ref rootPlaybackHoldId);
		float end = TimelineMath.ActorDuration(ActorTimeline);
		if (SyncActorAnimationWithActorPlayback) end = Math.Max(end, TimelineMath.ActorAnimationDuration(ActorAnimationTimeline));
		if (SyncCameraWithActorPlayback) end = Math.Max(end, TimelineMath.CameraDuration(CameraTimeline));
		AppendRootHold(ActorTimeline, prefix, end);
		if (SyncActorAnimationWithActorPlayback) AppendAnimationHold(ActorAnimationTimeline, prefix, end);
		if (SyncCameraWithActorPlayback) AppendCameraHold(prefix, end);
		SyncActorStateDuration(); SyncActorAnimationStateDuration(); SyncCameraStateDuration();
	}
	private void BeginMultiActorPlaybackHold()
	{
		string prefix = BeginPlaybackHold(ref multiPlaybackHoldId);
		float end = ActorAnimationTracks.Select(track => TimelineMath.ActorAnimationDuration(track.Timeline)).DefaultIfEmpty(0).Max() + 10f;
		foreach (var track in ActorAnimationTracks) AppendAnimationHold(track.Timeline, prefix, end);
		SyncMultiActorAnimationDuration();
	}
}
