using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Recording;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

// The same row positions drive drawing, key hit boxes and blank-canvas selection.
internal sealed class DirectorTrackLayout
{
	private static readonly string[] DefaultOrder = ["camera", "lens", "dof", "root", "anim", "blend", "lip", "gaze", "native_eye", "vfx", "special", "race", ActorBoneLanes.Body, ActorBoneLanes.Face, ActorBoneLanes.Rendered];
	private static readonly string[] SpecialRows = ["mainhand", "offhand", "size", "opacity", "wetness"];
	private bool specialExpanded;
	public void SetSpecialExpanded(bool expanded)
	{
		if (specialExpanded == expanded) return;
		specialExpanded = expanded;
		order.RemoveAll(row => SpecialRows.Contains(row));
		int parent = order.IndexOf("special");
		if (expanded && parent >= 0) order.InsertRange(parent + 1, SpecialRows);
		lastContentMask = -1;
	}
	private readonly List<string> order = new(DefaultOrder.Where(row => row != "vfx"));
	private int lastContentMask = -1;
	private bool? lastCameraScope;
	public bool IsManual { get; private set; }
	public int Revision { get; private set; }
	public float Scale { get; set; } = 1f;
	public float ContentHeight => (62f + order.Count * 40f) * Scale;

	public void Refresh(TimelineController controller)
		=> RefreshCore(controller, controller.ActorWorkspaceEntries, null);

	public void RefreshScoped(TimelineController controller, IReadOnlyList<TimelineActorEntity> actors, bool cameraOnly)
		=> RefreshCore(controller, actors, cameraOnly);

	private void RefreshCore(TimelineController controller, IReadOnlyList<TimelineActorEntity> actors, bool? cameraScope)
	{
		if (IsManual) return;
		var camera = controller.CameraTimeline;
		int mask = (camera.Keyframes.Count > 0 ? 1 : 0)
			| (camera.FovKeyframes.Count > 0 || camera.DistanceKeyframes.Count > 0 || camera.LensKeyframes.Count > 0 ? 2 : 0)
			| (camera.DofKeyframes.Count > 0 ? 4 : 0);
		void AddActor(bool hasRoot, Timeline.ActorAnimationTimeline timeline)
		{
			if (hasRoot) mask |= 8;
			if (timeline.Keyframes.Any(k => !k.Blend)) mask |= 16;
			if (timeline.Keyframes.Any(k => k.Blend)) mask |= 32;
			if (timeline.LipKeyframes.Count > 0) mask |= 64;
			if (timeline.GazeKeyframes.Count > 0) mask |= 128;
			if (timeline.NativeEyeKeyframes.Count > 0) mask |= 256;
			if (timeline.VfxEvents.Count > 0) mask |= 512;
			if (timeline.ParameterKeyframes.Count > 0) mask |= 1024;
			if (timeline.RaceKeyframes.Count > 0) mask |= 2048;
			foreach (var track in timeline.BoneTracks)
				mask |= ActorBoneLanes.For(track) switch
				{
					ActorBoneLanes.Face => 8192,
					ActorBoneLanes.Rendered => 16384,
					_ => 4096,
				};
		}
		if (cameraScope != true)
		{
			if (actors.Count == 0 && cameraScope == null) AddActor(controller.ActorTimeline.Keyframes.Count > 0, controller.ActorAnimationTimeline);
			else foreach (var actor in actors) AddActor(actor.RootTimeline.Keyframes.Count > 0, actor.AnimationTimeline);
		}
		if (lastContentMask == mask && lastCameraScope == cameraScope) return;
		lastContentMask = mask;
		lastCameraScope = cameraScope;
		order.Clear();
		for (int group = 1; group >= 0; group--)
			for (int i = 0; i < DefaultOrder.Length; i++)
				if ((cameraScope == null || (i < 3) == cameraScope.Value) && ((mask >> i) & 1) == group)
				{
					if (DefaultOrder[i] == "vfx") continue;
					order.Add(DefaultOrder[i]);
					if (DefaultOrder[i] == "special" && specialExpanded) order.AddRange(SpecialRows);
				}
	}

	public float Y(string track) => (62f + order.IndexOf(track) * 40f) * Scale;

	public string? RowAt(float localY)
	{
		int row = (int)MathF.Floor((localY / Scale - 42f) / 40f);
		return row >= 0 && row < order.Count ? order[row] : null;
	}

	public string? TrackAt(float localY)
	{
		string? row = RowAt(localY);
		return row == "lens" ? (localY <= Y("lens") ? "fov" : "distance") : row;
	}

	public void Move(string source, string target)
	{
		if (SpecialRows.Contains(source) || SpecialRows.Contains(target)) return;
		int from = order.IndexOf(source), to = order.IndexOf(target);
		if (from < 0 || to < 0 || from == to) return;
		if (source == "special" && specialExpanded)
		{
			var block = new[] { "special" }.Concat(SpecialRows).ToArray();
			order.RemoveAll(block.Contains); to = order.IndexOf(target);
			order.InsertRange(to, block); IsManual = true; Revision++; return;
		}
		order.RemoveAt(from);
		order.Insert(to, source);
		IsManual = true;
		Revision++;
	}

	public void UseAutomaticOrder() { IsManual = false; lastContentMask = -1; Revision++; }
	public string[]? CaptureManualOrder()=>IsManual?order.Where(row=>!SpecialRows.Contains(row)).ToArray():null;
	public void RestoreManualOrder(IEnumerable<string> saved)
	{
		var rows = saved.Select(row => row == ActorBoneLanes.All ? ActorBoneLanes.Body : row)
			.Where(row => row != "vfx" && DefaultOrder.Contains(row)).Distinct().ToList();
		if (rows.Count == 0) return;
		if (rows.Any(row => row is not ("camera" or "lens" or "dof")))
		{
			if (!rows.Contains(ActorBoneLanes.Body)) rows.Add(ActorBoneLanes.Body);
			if (!rows.Contains(ActorBoneLanes.Face)) rows.Insert(rows.IndexOf(ActorBoneLanes.Body) + 1, ActorBoneLanes.Face);
			if (!rows.Contains(ActorBoneLanes.Rendered)) rows.Add(ActorBoneLanes.Rendered);
		}
		order.Clear();order.AddRange(rows);IsManual=true;Revision++;
	}
}
