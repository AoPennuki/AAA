using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
	private readonly IActorParameterDriver? parameterDriver;
	private readonly Dictionary<ActorParameterChannel, ActorParameterKeyframe> manualParameters = new();
	private string? manualParameterOwner;
	public string ParameterStatus => parameterDriver?.Status ?? "角色特殊参数后端未连接。";
	public static string ParameterTrack(ActorParameterChannel channel) => channel switch
	{ ActorParameterChannel.Wetness => "wetness", ActorParameterChannel.Opacity => "opacity", ActorParameterChannel.Size => "size", ActorParameterChannel.MainHandSize => "mainhand", _ => "offhand" };
	public static ActorParameterChannel? TrackParameter(string track) => track switch
	{ "wetness" => ActorParameterChannel.Wetness, "opacity" => ActorParameterChannel.Opacity, "size" => ActorParameterChannel.Size, "mainhand" => ActorParameterChannel.MainHandSize, "offhand" => ActorParameterChannel.OffHandSize, _ => null };
	public bool SyncActorParametersWithRecording { get; set; } = true;
	private sealed class ParameterTake
	{
		public TimelineActorEntity Actor = null!;
		public ActorParameterChannel Channel;
		public List<ActorParameterKeyframe> Frames = new();
		public ActorParameterKeyframe? Held;
		public bool Failed;
	}
	private readonly List<ParameterTake> parameterTakes = new();
	private bool parameterWorkspace;
	private float parameterRecordTime, parameterLastSample;
	public bool IsParameterRecording => parameterTakes.Count > 0;
	public ActorParameterKeyframe ManualParameter(ActorParameterChannel channel)
	{
		string? owner = SelectedActorWorkspaceEntry?.Id;
		if (owner != manualParameterOwner) { manualParameters.Clear(); manualParameterOwner = owner; }
		if (!manualParameters.ContainsKey(channel) && SelectedActorWorkspaceEntry is { } actor && parameterDriver?.TryRead(actor.Binding, channel, out var live) == true) manualParameters[channel] = live;
		if (!manualParameters.TryGetValue(channel, out var frame)) manualParameters[channel] = frame = new() { Channel = channel, Value = channel == ActorParameterChannel.Opacity || channel == ActorParameterChannel.Size ? new(1,0,0) : channel == ActorParameterChannel.Wetness ? Vector3.Zero : Vector3.One };
		return frame;
	}
	public void ReadActorParameters()
	{
		var actor = SelectedActorWorkspaceEntry; if (actor == null || parameterDriver == null) return;
		if (manualParameterOwner != actor.Id) { manualParameters.Clear(); manualParameterOwner = actor.Id; }
		foreach (var channel in Enum.GetValues<ActorParameterChannel>()) if (parameterDriver.TryRead(actor.Binding, channel, out var frame)) manualParameters[channel] = frame;
	}
	public bool PreviewActorParameter(ActorParameterChannel channel) => SelectedActorWorkspaceEntry is { } actor && parameterDriver?.TryApply(actor.Binding, ManualParameter(channel)) == true;
	public void ResetActorParameter(ActorParameterChannel channel)
	{
		if (SelectedActorWorkspaceEntry is not { } actor || parameterDriver == null) return;
		parameterDriver.Reset(actor.Binding, channel);
		if (parameterDriver.TryRead(actor.Binding, channel, out var restored))
		{
			if (manualParameterOwner != actor.Id) { manualParameters.Clear(); manualParameterOwner = actor.Id; }
			manualParameters[channel] = restored;
		}
	}
	public void AddActorParameterKeyframe(ActorParameterChannel channel, bool recordUndo = true)
	{
		if (SelectedActorWorkspaceEntry == null) return;
		CaptureCurrentEditorsToSelectedWorkspaceEntry(); if (recordUndo) BeginTimelineEdit();
		var frame = ManualParameter(channel).Clone(); frame.Time = ActorAnimationTimelineTimeFromDirector(DirectorCurrentTime); frame.Id = NewKeyframeId();
		ActorAnimationTimeline.ParameterKeyframes.RemoveAll(k => k.Channel == channel && Math.Abs(k.Time - frame.Time) < .0005f);
		ActorAnimationTimeline.ParameterKeyframes.Add(frame); SortActorAnimationTimeline(); CaptureCurrentAnimationToSelectedWorkspaceEntry();
	}
	public void AddAllActorParameterKeyframes()
	{
		bool undo = true;
		foreach (var channel in Enum.GetValues<ActorParameterChannel>()) { AddActorParameterKeyframe(channel, undo); undo = false; }
	}
	public static ActorParameterKeyframe? SampleActorParameter(ActorAnimationTimeline timeline, ActorParameterChannel channel, float time)
	{
		ActorParameterKeyframe? before = null, after = null;
		foreach (var key in timeline.ParameterKeyframes)
		{
			if (key.Channel != channel) continue;
			if (key.Time <= time) before = key;
			else { after = key; break; }
		}
		if (before == null) return null;
		var result = before.Clone();
		if (after != null && after.Interpolation != KeyframeInterpolationMode.Cut && after.Time > before.Time)
			result.Value = Vector3.Lerp(before.Value, after.Value, Math.Clamp((time - before.Time) / (after.Time - before.Time), 0, 1));
		return result;
	}
	private void ApplyActorParametersAtTime(ActorAnimationTimeline timeline, ActorBinding binding, float time)
	{
		if (parameterDriver == null || parameterTakes.Any(t => SameActorBinding(t.Actor.Binding, binding))) return;
		foreach (var channel in Enum.GetValues<ActorParameterChannel>())
		{
            if(!ActorLaneEnabled(binding,ParameterTrack(channel)))continue;
			var sample = SampleActorParameter(timeline, channel, time);
			if (sample != null) parameterDriver.TryApply(binding, sample); else parameterDriver.Reset(binding, channel);
		}
	}
	public void StartParameterRecording()
	{
		StopAll(); CaptureCurrentEditorsToSelectedWorkspaceEntry();
		if (SelectedActorWorkspaceEntry is { } actor) { BeginTimelineEdit(); BeginParameterRecording(new[] { actor }, ActorAnimationTimelineTimeFromDirector(DirectorCurrentTime), false); }
	}
	private void BeginParameterRecording(IEnumerable<TimelineActorEntity> actors, float time, bool workspace)
	{
		StopParameterRecording();
		if (!SyncActorParametersWithRecording || parameterDriver == null) return;
		parameterRecordTime = time; parameterLastSample = time - .1f; parameterWorkspace = workspace;
		foreach (var actor in actors) foreach (var channel in Enum.GetValues<ActorParameterChannel>())
			if (parameterDriver.TryRead(actor.Binding, channel, out _)) parameterTakes.Add(new() { Actor = actor, Channel = channel });
		CaptureParameterRecording(time);
	}
	private void CaptureParameterRecording(float time)
	{
		if (!IsParameterRecording || time - parameterLastSample < 1f/30f) return;
		parameterLastSample = time; parameterRecordTime = time;
		foreach (var take in parameterTakes)
		{
			if (take.Failed || parameterWorkspace && WorkspaceRecordingEnded(take.Actor.Id)) continue;
			if (parameterDriver?.TryRead(take.Actor.Binding, take.Channel, out var frame) != true) { take.Failed = true; continue; }
			frame.Time = time; frame.Id = NewKeyframeId();
			if (take.Frames.Count > 0 && take.Frames[^1].Value == frame.Value) { take.Held = frame; continue; }
			if (take.Held != null && take.Held.Time > take.Frames[^1].Time) take.Frames.Add(take.Held);
			take.Held = null; take.Frames.Add(frame);
		}
	}
	private void UpdateParameterRecording(float delta)
	{
		if (!IsParameterRecording || parameterWorkspace) return;
		parameterRecordTime += delta * ActorAnimationPlaybackScale; CaptureParameterRecording(parameterRecordTime);
		SetDirectorCurrentTime(ToDirectorActorAnimationTime(parameterRecordTime), false);
	}
	public void StopParameterRecording()
	{
		if (!IsParameterRecording) return;
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		foreach (var take in parameterTakes)
		{
			if (take.Failed || take.Frames.Count == 0 || !ActorWorkspaceEntries.Any(a => a.Id == take.Actor.Id)) continue;
			if (take.Held != null && take.Held.Time > take.Frames[^1].Time) take.Frames.Add(take.Held);
			float start = take.Frames[0].Time, end = take.Frames[^1].Time;
			var keys = take.Actor.AnimationTimeline.ParameterKeyframes;
			keys.RemoveAll(k => k.Channel == take.Channel && k.Time >= start && k.Time <= end);
			keys.AddRange(take.Frames); keys.Sort((a,b) => a.Time.CompareTo(b.Time));
		}
		parameterTakes.Clear(); parameterTakes.TrimExcess(); RefreshCurrentEditorsFromSelectedWorkspace(); SyncActorWorkspaceDuration();
	}
}
