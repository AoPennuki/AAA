using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TimelineRecorder.Timeline;

public static partial class TimelineIo
{
	public static void SaveCamera(string path, CameraTimeline timeline)
	{
		NormalizeCamera(timeline);
		timeline.Duration = TimelineMath.CameraDuration(timeline);
		SaveJsonAtomically(path, ToCameraFile(timeline), TimelineJsonContext.Default.CameraTimelineFile);
	}

	public static CameraTimeline LoadCamera(string path)
	{
		string json = File.ReadAllText(path);
		using JsonDocument jsonDocument = JsonDocument.Parse(json);
		CameraTimeline? obj = ((((!jsonDocument.RootElement.TryGetProperty("Version", out var value)) ? 1 : value.GetInt32()) >= 2) ? FromCameraFile(JsonSerializer.Deserialize(json, TimelineJsonContext.Default.CameraTimelineFile) ?? new CameraTimelineFile()) : (JsonSerializer.Deserialize(json, TimelineJsonContext.Default.CameraTimeline) ?? new CameraTimeline()));
		NormalizeCamera(obj);
		obj.Duration = TimelineMath.CameraDuration(obj);
		return obj;
	}

	public static void SaveActor(string path, ActorTimeline timeline)
	{
		NormalizeActor(timeline);
		timeline.Duration = TimelineMath.ActorDuration(timeline);
		SaveJsonAtomically(path, timeline, TimelineJsonContext.Default.ActorTimeline);
	}

	public static ActorTimeline LoadActor(string path)
	{
		ActorTimeline? obj = JsonSerializer.Deserialize(File.ReadAllText(path), TimelineJsonContext.Default.ActorTimeline) ?? new ActorTimeline();
		NormalizeActor(obj);
		obj.Duration = TimelineMath.ActorDuration(obj);
		return obj;
	}

	public static void SaveActorAnimation(string path, ActorAnimationTimeline timeline)
	{
		NormalizeActorAnimation(timeline);
		timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
		SaveJsonAtomically(path, timeline, TimelineJsonContext.Default.ActorAnimationTimeline);
	}

	public static ActorAnimationTimeline LoadActorAnimation(string path)
	{
		ActorAnimationTimeline? obj = JsonSerializer.Deserialize(File.ReadAllText(path), TimelineJsonContext.Default.ActorAnimationTimeline) ?? new ActorAnimationTimeline();
		NormalizeActorAnimation(obj);
		obj.Duration = TimelineMath.ActorAnimationDuration(obj);
		return obj;
	}

	public static void SaveSceneProject(string path, SceneProjectFile project) => SaveSceneProject(path, project, null);

	internal static void SaveSceneProject(string path, SceneProjectFile project, Action<SceneProjectFile>? validate)
	{
		NormalizeSceneProject(project);
		validate?.Invoke(project);
		SaveJsonAtomically(path, project, TimelineJsonContext.Default.SceneProjectFile);
	}

	private static void SaveJsonAtomically<T>(string path, T value, JsonTypeInfo<T> typeInfo)
	{
		string fullPath = Path.GetFullPath(path);
		string? directoryName = Path.GetDirectoryName(fullPath);
		Directory.CreateDirectory(directoryName);
		string text = Path.Combine(directoryName, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
		try
		{
			using (FileStream fileStream = new FileStream(text, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				JsonSerializer.Serialize(fileStream, value, typeInfo);
				fileStream.Flush(flushToDisk: true);
			}
			if (File.Exists(fullPath))
			{
				File.Replace(text, fullPath, fullPath + ".bak");
			}
			else
			{
				File.Move(text, fullPath);
			}
		}
		finally
		{
			try
			{
				File.Delete(text);
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
	}

	public static SceneProjectFile LoadSceneProject(string path)
	{
		var obj = JsonSerializer.Deserialize(File.ReadAllText(path), TimelineJsonContext.Default.SceneProjectFile)
			?? throw new InvalidDataException("场景工程为空。");
		NormalizeSceneProject(obj);
		return obj;
	}

	public static void NormalizeSceneProject(SceneProjectFile project)
	{
		project.AudioReference = project.AudioReference?.Normalize();
		project.SceneObjects ??= new();
		var sceneIds = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in project.SceneObjects)
		{
			if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || !sceneIds.Add(entry.Id) || !Enum.IsDefined(entry.Kind))
				throw new InvalidDataException("Scene project objects must have unique IDs and a valid kind.");
			if (entry.Kind == SceneObjectKind.Prop ? entry.PropModel == 0 : !entry.IsLight && !entry.IsAssembly && string.IsNullOrWhiteSpace(entry.Path))
				throw new InvalidDataException("Scene project object is missing its model or resource path.");
			entry.Path ??= string.Empty;
			entry.Name ??= string.Empty;
			entry.Normalize();
			ValidateSceneKeyIds(entry.Keys.Select(key => key.Id));
			ValidateSceneKeyIds(entry.Cues.Select(cue => cue.Id));
			project.Duration = Math.Max(project.Duration, entry.Duration);
		}
		if (project.Version <= 0)
		{
			project.Version = 1;
		}
		SceneProjectFile sceneProjectFile = project;
		if (sceneProjectFile.Camera == null)
		{
			CameraTimeline cameraTimeline = (sceneProjectFile.Camera = new CameraTimeline());
		}
		sceneProjectFile = project;
		if (sceneProjectFile.Actors == null)
		{
			List<SceneActorSlot> list = (sceneProjectFile.Actors = new List<SceneActorSlot>());
		}
		sceneProjectFile = project;
		if (sceneProjectFile.CameraActorLinks == null)
		{
			List<SceneCameraActorLink> list3 = (sceneProjectFile.CameraActorLinks = new List<SceneCameraActorLink>());
		}
		sceneProjectFile = project;
		if (sceneProjectFile.Director == null)
		{
			SceneDirectorSettings sceneDirectorSettings = (sceneProjectFile.Director = new SceneDirectorSettings());
		}
		NormalizeCamera(project.Camera);
		project.World ??= new();
		project.World.Normalize();
		project.Camera.Duration = TimelineMath.CameraDuration(project.Camera);
		HashSet<int> hashSet = new HashSet<int>();
		foreach (SceneActorSlot actor in project.Actors)
		{
			if (actor == null) throw new InvalidDataException("Scene project contains an empty actor slot.");
			if(actor.Appearance!=null&&!actor.Appearance.IsValid)throw new InvalidDataException("Invalid saved actor appearance.");
			if (actor.ActorSlot <= 0 || !hashSet.Add(actor.ActorSlot))
			{
				throw new InvalidDataException("Scene project actor slots must be unique positive integers.");
			}
			SceneActorSlot sceneActorSlot = actor;
			if (sceneActorSlot.SavedBindingMetadata == null)
			{
				ActorBinding actorBinding = (sceneActorSlot.SavedBindingMetadata = new ActorBinding());
			}
			sceneActorSlot = actor;
			if (sceneActorSlot.RootTimeline == null)
			{
				ActorTimeline actorTimeline = (sceneActorSlot.RootTimeline = new ActorTimeline());
			}
			sceneActorSlot = actor;
			if (sceneActorSlot.AnimationTimeline == null)
			{
				ActorAnimationTimeline actorAnimationTimeline = (sceneActorSlot.AnimationTimeline = new ActorAnimationTimeline());
			}
			if (!float.IsFinite(actor.LoopDuration) || actor.LoopDuration < 0) throw new InvalidDataException("Invalid actor loop duration.");
			NormalizeActor(actor.RootTimeline);
			NormalizeActorAnimation(actor.AnimationTimeline);
			actor.RootTimeline.Duration = TimelineMath.ActorDuration(actor.RootTimeline);
			actor.AnimationTimeline.Duration = TimelineMath.ActorAnimationDuration(actor.AnimationTimeline);
		}
		project.Actors.Sort((SceneActorSlot left, SceneActorSlot right) => left.ActorSlot.CompareTo(right.ActorSlot));
		if (project.CameraActorLinks.Any(link => link == null))
			throw new InvalidDataException("Scene project contains an empty camera actor link.");
		project.CameraActorLinks.RemoveAll((SceneCameraActorLink link) => string.IsNullOrWhiteSpace(link.CameraKeyframeId) || link.ActorSlot <= 0);
		project.Duration = Math.Max(project.Duration, project.Camera.Duration);
		project.Duration = Math.Max(project.Duration, project.World.Duration);
		foreach (SceneActorSlot actor2 in project.Actors)
		{
			project.Duration = Math.Max(project.Duration, Math.Max(actor2.RootTimeline.Duration, actor2.AnimationTimeline.Duration));
		}
	}

	private static void ValidateSceneKeyIds(IEnumerable<string> ids)
	{
		var used = new HashSet<string>(StringComparer.Ordinal);
		foreach (string id in ids)
			if (string.IsNullOrWhiteSpace(id) || !used.Add(id))
				throw new InvalidDataException("Scene object keys must have unique IDs within their track.");
	}

	public static void NormalizeCamera(CameraTimeline timeline)
	{
		if (timeline.DofKeyframes == null)
		{
			List<CameraDofKeyframe> list = (timeline.DofKeyframes = new List<CameraDofKeyframe>());
		}
		foreach (CameraKeyframe keyframe in timeline.Keyframes)
		{
			if (keyframe == null || !float.IsFinite(keyframe.Time) || keyframe.Time < 0 ||
				!IsFiniteVector(keyframe.Position) || !IsFiniteVector(keyframe.LookAt) ||
				!float.IsFinite(keyframe.HorizontalRotation) || !float.IsFinite(keyframe.VerticalRotation) || !float.IsFinite(keyframe.Roll))
				throw new InvalidDataException("Camera track contains an invalid key time or transform.");
			if (keyframe.IncomingTangents is { } incoming &&
				(!IsFiniteVector(incoming.PositionEntry) || !IsFiniteVector(incoming.PositionExit) ||
				 !IsFiniteVector(incoming.LookAtEntry) || !IsFiniteVector(incoming.LookAtExit)))
				keyframe.IncomingTangents = null;
			if (!float.IsFinite(keyframe.ArcOffsetHorizontal) || !float.IsFinite(keyframe.ArcOffsetVertical)) throw new InvalidDataException("Invalid camera arc offset.");
			if (keyframe.IncomingOrbit is { } orbit &&
				(!TimelineMath.IsCameraOrbit(orbit.Kind) || !float.IsFinite(orbit.From) || !float.IsFinite(orbit.To) ||
				 orbit.From < 0 || orbit.To > 1 || orbit.From >= orbit.To ||
				 !float.IsFinite(orbit.ArcOffsetHorizontal) || !float.IsFinite(orbit.ArcOffsetVertical) ||
				 !ValidOrbitAnchor(orbit.SourceStart) || !ValidOrbitAnchor(orbit.SourceEnd) ||
				 !ValidOrbitAnchor(orbit.ReferenceStart) || !ValidOrbitAnchor(orbit.ReferenceEnd)))
				throw new InvalidDataException("Invalid camera orbit interval.");
			if (keyframe.TrimmedIncomingCurve is { } curve &&
				(!float.IsFinite(curve.Fraction) || curve.Fraction <= 0 || curve.Fraction > 1 ||
				 !IsFiniteVector(curve.Position) || !IsFiniteVector(curve.LookAt) || !IsFiniteVector(curve.FollowRootPosition) ||
				 !float.IsFinite(curve.HorizontalRotation) || !float.IsFinite(curve.VerticalRotation) || !float.IsFinite(curve.Roll) ||
				 !float.IsFinite(curve.Fov) || !float.IsFinite(curve.Distance) ||
				 !float.IsFinite(curve.ArcOffsetHorizontal) || !float.IsFinite(curve.ArcOffsetVertical) ||
				 curve.Tangents is { } tangents &&
				 (!IsFiniteVector(tangents.PositionEntry) || !IsFiniteVector(tangents.PositionExit) ||
				  !IsFiniteVector(tangents.LookAtEntry) || !IsFiniteVector(tangents.LookAtExit)) ||
				 !Enum.IsDefined(curve.Kind)))
				throw new InvalidDataException("Invalid trimmed camera curve.");
			if (string.IsNullOrWhiteSpace(keyframe.Id))
			{
				keyframe.Id = Guid.NewGuid().ToString("N");
			}
			if (keyframe.Kind == CameraKeyframeKind.Cut || keyframe.Interpolation == KeyframeInterpolationMode.Cut)
			{
				keyframe.Kind = CameraKeyframeKind.Cut;
				keyframe.Interpolation = KeyframeInterpolationMode.Cut;
			}
			else if (keyframe.Kind is CameraKeyframeKind.Recorded or CameraKeyframeKind.Smooth)
			{
				if (keyframe.Interpolation != KeyframeInterpolationMode.Curve)
					keyframe.Interpolation = KeyframeInterpolationMode.Smooth;
			}
			else if ((uint)(keyframe.Kind - 3) <= 3u)
			{
				keyframe.Interpolation = KeyframeInterpolationMode.Smooth;
			}
			else
			{
				keyframe.Kind = CameraKeyframeKind.Smooth;
				keyframe.Interpolation = KeyframeInterpolationMode.Smooth;
			}
			if (float.IsNaN(keyframe.Fov) || float.IsInfinity(keyframe.Fov))
			{
				keyframe.Fov = 0.78f;
			}
			if (float.IsNaN(keyframe.Distance) || float.IsInfinity(keyframe.Distance))
			{
				keyframe.Distance = 0f;
			}
		}
		if (timeline.FovKeyframes.Count == 0 && timeline.DistanceKeyframes.Count == 0 && timeline.LensKeyframes.Count > 0)
		{
			timeline.FovKeyframes = timeline.LensKeyframes.Select(CloneLensKeyframe).ToList();
			timeline.DistanceKeyframes = timeline.LensKeyframes.Select(CloneLensKeyframe).ToList();
		}
		NormalizeLensTrack(timeline.LensKeyframes);
		NormalizeLensTrack(timeline.FovKeyframes);
		NormalizeLensTrack(timeline.DistanceKeyframes);
		foreach (CameraDofKeyframe dofKeyframe in timeline.DofKeyframes)
		{
			if (string.IsNullOrWhiteSpace(dofKeyframe.Id))
			{
				dofKeyframe.Id = Guid.NewGuid().ToString("N");
			}
			dofKeyframe.Time = Math.Max(0f, dofKeyframe.Time);
			if (!float.IsFinite(dofKeyframe.FocusDistance))
			{
				dofKeyframe.FocusDistance = 10f;
			}
			dofKeyframe.FocusDistance = Math.Clamp(dofKeyframe.FocusDistance, 0f, 1000f);
		}
		timeline.Keyframes.Sort((CameraKeyframe a, CameraKeyframe b) => a.Time.CompareTo(b.Time));
		timeline.LensKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		timeline.FovKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		timeline.DistanceKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		timeline.DofKeyframes.Sort((CameraDofKeyframe a, CameraDofKeyframe b) => a.Time.CompareTo(b.Time));
	}

	private static CameraTimelineFile ToCameraFile(CameraTimeline timeline)
	{
		return new CameraTimelineFile
		{
			Version = 5,
			RouteColor = timeline.RouteColor,
            DisabledTracks = new(timeline.DisabledTracks ?? new()),
			Duration = timeline.Duration,
			Keyframes = timeline.Keyframes.Select(ToCameraFileKeyframe).ToList(),
			LensKeyframes = timeline.LensKeyframes.Select(CloneLensKeyframe).ToList(),
			FovKeyframes = timeline.FovKeyframes.Select(CloneLensKeyframe).ToList(),
			DistanceKeyframes = timeline.DistanceKeyframes.Select(CloneLensKeyframe).ToList(),
			DofKeyframes = timeline.DofKeyframes.Select(CloneDofKeyframe).ToList()
		};
	}

	private static CameraControlKeyframe ToCameraFileKeyframe(CameraKeyframe keyframe)
	{
		return new CameraControlKeyframe
		{
			Id = keyframe.Id,
			Time = keyframe.Time,
			Kind = keyframe.Kind,
			ArcOffsetHorizontal = keyframe.ArcOffsetHorizontal,
			ArcOffsetVertical = keyframe.ArcOffsetVertical,
			Interpolation = keyframe.Interpolation,
			State = CameraControlState.FromKeyframe(keyframe, (keyframe.Kind == CameraKeyframeKind.Recorded) ? CameraControlMode.FreeCam : CameraControlMode.Timeline),
			FollowActorRoot = keyframe.FollowActorRoot,
			FollowActorBinding = ((keyframe.FollowActorBinding == null) ? null : CloneBinding(keyframe.FollowActorBinding)),
			FollowRootPosition = keyframe.FollowRootPosition,
			TrimmedIncomingCurve = keyframe.TrimmedIncomingCurve,
			IncomingTangents = keyframe.IncomingTangents,
			IncomingOrbit = keyframe.IncomingOrbit
		};
	}

	private static CameraTimeline FromCameraFile(CameraTimelineFile file)
	{
		return new CameraTimeline
		{
			Version = file.Version,
			RouteColor = file.RouteColor,
            DisabledTracks = new(file.DisabledTracks ?? new()),
			Duration = file.Duration,
			Keyframes = file.Keyframes.Select(FromCameraFileKeyframe).ToList(),
			LensKeyframes = file.LensKeyframes.Select(CloneLensKeyframe).ToList(),
			FovKeyframes = file.FovKeyframes.Select(CloneLensKeyframe).ToList(),
			DistanceKeyframes = file.DistanceKeyframes.Select(CloneLensKeyframe).ToList(),
			DofKeyframes = (file.DofKeyframes ?? new List<CameraDofKeyframe>()).Select(CloneDofKeyframe).ToList()
		};
	}

	private static CameraKeyframe FromCameraFileKeyframe(CameraControlKeyframe keyframe)
	{
		CameraKeyframe cameraKeyframe = keyframe.State.ToKeyframe(keyframe.Time);
		cameraKeyframe.Id = keyframe.Id;
		cameraKeyframe.Kind = keyframe.Kind;
		cameraKeyframe.ArcOffsetHorizontal = keyframe.ArcOffsetHorizontal;
		cameraKeyframe.ArcOffsetVertical = keyframe.ArcOffsetVertical;
		cameraKeyframe.Interpolation = keyframe.Interpolation;
		cameraKeyframe.FollowActorRoot = keyframe.FollowActorRoot;
		cameraKeyframe.FollowActorBinding = ((keyframe.FollowActorBinding == null) ? null : CloneBinding(keyframe.FollowActorBinding));
		cameraKeyframe.FollowRootPosition = keyframe.FollowRootPosition;
		cameraKeyframe.TrimmedIncomingCurve = keyframe.TrimmedIncomingCurve;
		cameraKeyframe.IncomingTangents = keyframe.IncomingTangents;
		cameraKeyframe.IncomingOrbit = keyframe.IncomingOrbit;
		return cameraKeyframe;
	}

	private static ActorBinding CloneBinding(ActorBinding binding)
	{
		return new ActorBinding
		{
			Source = binding.Source,
			Name = binding.Name,
			ObjectKind = binding.ObjectKind,
			GameObjectId = binding.GameObjectId,
			EntityId = binding.EntityId,
			DataId = binding.DataId,
			ObjectIndex = binding.ObjectIndex
		};
	}

	private static CameraLensKeyframe CloneLensKeyframe(CameraLensKeyframe keyframe)
	{
		return new CameraLensKeyframe
		{
			Id = keyframe.Id,
			Time = keyframe.Time,
			Interpolation = keyframe.Interpolation,
			Fov = keyframe.Fov,
			Distance = keyframe.Distance
		};
	}

	private static void NormalizeLensTrack(List<CameraLensKeyframe> keyframes)
	{
		foreach (CameraLensKeyframe keyframe in keyframes)
		{
			if (string.IsNullOrWhiteSpace(keyframe.Id))
			{
				keyframe.Id = Guid.NewGuid().ToString("N");
			}
			if (float.IsNaN(keyframe.Fov) || float.IsInfinity(keyframe.Fov))
			{
				keyframe.Fov = 0.78f;
			}
			if (float.IsNaN(keyframe.Distance) || float.IsInfinity(keyframe.Distance))
			{
				keyframe.Distance = 0f;
			}
		}
	}

	internal static Vector3? NormalizeTrajectoryColor(Vector3? color) =>
		color is { } value && ActorRootKeyframe.IsFinitePosition(value)
			? Vector3.Clamp(value, Vector3.Zero, Vector3.One) : null;

	public static void NormalizeActor(ActorTimeline timeline)
	{
		timeline.TrajectoryColor = NormalizeTrajectoryColor(timeline.TrajectoryColor);
		if (!ActorRootKeyframe.IsFinitePosition(timeline.AuthoredPositionOffset)) timeline.AuthoredPositionOffset = Vector3.Zero;
		timeline.AnimationEvents ??= [];
		if (timeline.AnimationEvents.Any(marker => marker == null))
			throw new InvalidDataException("Actor root track contains an empty animation marker.");
		foreach (ActorRootKeyframe keyframe in timeline.Keyframes)
		{
			if (keyframe == null || !float.IsFinite(keyframe.Time) || keyframe.Time < 0 ||
				!IsFiniteVector(keyframe.Position) || !float.IsFinite(keyframe.Rotation))
				throw new InvalidDataException("Actor root track contains an invalid key time or transform.");
			if (!float.IsFinite(keyframe.IncomingBend.X) || !float.IsFinite(keyframe.IncomingBend.Y)) keyframe.IncomingBend = Vector2.Zero;
			if (keyframe.IncomingTangents is { } tangents && (!IsFiniteVector(tangents.Entry) || !IsFiniteVector(tangents.Exit)))
				keyframe.IncomingTangents = null;
			if (keyframe.ModelRotation is Quaternion q)
			{
				if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) || q.LengthSquared() < 0.000001f) keyframe.ModelRotation = null;
				else keyframe.ModelRotation = Quaternion.Normalize(q);
			}
			if (string.IsNullOrWhiteSpace(keyframe.Id))
			{
				keyframe.Id = Guid.NewGuid().ToString("N");
			}
		}
	}

	public static void NormalizeActorAnimation(ActorAnimationTimeline timeline)
	{
		timeline.BoneTracks ??= new();
		timeline.RenderedBoneTakes ??= new();
		var boneIds = new HashSet<(ActorBoneId Bone, bool RenderedCapture, string TakeId)>();
		foreach (var track in timeline.BoneTracks)
		{
			if (track == null) throw new InvalidDataException("Actor bone tracks must have unique identities.");
			track.RenderedTakeId ??= string.Empty;
			if (!boneIds.Add((track.Bone, track.RenderedCapture, track.RenderedTakeId)))
				throw new InvalidDataException("Actor bone tracks must have unique identities.");
			track.Normalize();
		}
		var renderedTakeIds = new HashSet<string>(StringComparer.Ordinal);
		foreach (var take in timeline.RenderedBoneTakes)
		{
			if (take == null || string.IsNullOrWhiteSpace(take.Id) || !renderedTakeIds.Add(take.Id) ||
				!float.IsFinite(take.StartTime) || !float.IsFinite(take.EndTime) || take.StartTime < 0 || take.EndTime < take.StartTime)
				throw new InvalidDataException("Invalid rendered bone Take range.");
		}
		foreach (var track in timeline.BoneTracks)
			if (track.RenderedCapture && !string.IsNullOrEmpty(track.RenderedTakeId) && !renderedTakeIds.Contains(track.RenderedTakeId))
				throw new InvalidDataException($"Bone {track.Bone.Name} references an unknown Take range '{track.RenderedTakeId}'.");
		var usedTakeIds = timeline.BoneTracks.Where(static track => track.RenderedCapture && !string.IsNullOrEmpty(track.RenderedTakeId))
			.Select(static track => track.RenderedTakeId).ToHashSet(StringComparer.Ordinal);
		timeline.RenderedBoneTakes.RemoveAll(take => !usedTakeIds.Contains(take.Id));
		timeline.RenderedBoneTakes.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));
		var boneKeyIds = new HashSet<string>(StringComparer.Ordinal);
		foreach (var key in timeline.BoneTracks.SelectMany(track => track.Keyframes))
			if (string.IsNullOrWhiteSpace(key.Id) || !boneKeyIds.Add(key.Id))
				throw new InvalidDataException("Actor bone keys must have unique IDs.");
		timeline.RaceKeyframes ??= new();
		foreach(var key in timeline.RaceKeyframes)
		{
			if(key==null||!key.IsValid)throw new InvalidDataException("Invalid actor race/customization keyframe.");
			if(string.IsNullOrWhiteSpace(key.Id))key.Id=Guid.NewGuid().ToString("N");
		}
		timeline.RaceKeyframes.Sort((a,b)=>a.Time.CompareTo(b.Time));
		timeline.ParameterKeyframes ??= new();
		foreach (var key in timeline.ParameterKeyframes)
		{
			if (key == null || !float.IsFinite(key.Time) || key.Time < 0 || !Enum.IsDefined(key.Channel) || !float.IsFinite(key.Value.X) || !float.IsFinite(key.Value.Y) || !float.IsFinite(key.Value.Z)) throw new InvalidDataException("Invalid actor parameter keyframe.");
			if (string.IsNullOrWhiteSpace(key.Id)) key.Id = Guid.NewGuid().ToString("N");
		}
		timeline.ParameterKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
		ActorAnimationTimeline actorAnimationTimeline = timeline;
		if (actorAnimationTimeline.GazeKeyframes == null)
		{
			List<ActorGazeKeyframe> list = (actorAnimationTimeline.GazeKeyframes = new List<ActorGazeKeyframe>());
		}
		actorAnimationTimeline = timeline;
		actorAnimationTimeline = timeline;
		if (actorAnimationTimeline.VfxEvents == null)
		{
			List<ActorVfxEventKeyframe> list5 = (actorAnimationTimeline.VfxEvents = new List<ActorVfxEventKeyframe>());
		}
		timeline.EyeLeadSeconds = Math.Clamp(timeline.EyeLeadSeconds, 0f, 1f);
		foreach (ActorAnimationKeyframe keyframe in timeline.Keyframes)
		{
			if (string.IsNullOrWhiteSpace(keyframe.Id))
			{
				keyframe.Id = Guid.NewGuid().ToString("N");
			}
			keyframe.Slot = Math.Clamp(keyframe.Slot, 0u, 13u);
			keyframe.Speed = ((!float.IsFinite(keyframe.Speed) || keyframe.Speed < 0f) ? 1f : keyframe.Speed);
		}
		foreach (ActorLipKeyframe lipKeyframe in timeline.LipKeyframes)
		{
			if (string.IsNullOrWhiteSpace(lipKeyframe.Id))
			{
				lipKeyframe.Id = Guid.NewGuid().ToString("N");
			}
			lipKeyframe.Preset = ActorLipPresets.NormalizeName(lipKeyframe.Preset);
			lipKeyframe.ActionTimelineId = ActorLipPresets.ResolveActionTimelineId(lipKeyframe.Preset, lipKeyframe.ActionTimelineId);
			lipKeyframe.Speed = ((!float.IsFinite(lipKeyframe.Speed) || lipKeyframe.Speed < 0f) ? 1f : lipKeyframe.Speed);
		}
		foreach (ActorGazeKeyframe gazeKeyframe in timeline.GazeKeyframes)
		{
			if (string.IsNullOrWhiteSpace(gazeKeyframe.Id))
			{
				gazeKeyframe.Id = Guid.NewGuid().ToString("N");
			}
			gazeKeyframe.Time = Math.Max(0f, gazeKeyframe.Time);
			if (!Enum.IsDefined(gazeKeyframe.Channel))
			{
				gazeKeyframe.Channel = ActorGazeChannel.Head;
			}
		}
		timeline.NativeEyeKeyframes ??= new List<NativeEyeKeyframe>();
		foreach (var eye in timeline.NativeEyeKeyframes)
		{
			if (eye.TrackingIntensity.HasValue) eye.TrackingIntensity = float.IsFinite(eye.TrackingIntensity.Value) ? Math.Clamp(eye.TrackingIntensity.Value, 0f, 100f) : null;
			if (string.IsNullOrWhiteSpace(eye.Id)) eye.Id = Guid.NewGuid().ToString("N");
			eye.Time = float.IsFinite(eye.Time) ? Math.Max(0f, eye.Time) : 0f;
			eye.LeftOpening = float.IsFinite(eye.LeftOpening) ? Math.Clamp(eye.LeftOpening, 0f, 100f) : 0f;
			eye.RightOpening = float.IsFinite(eye.RightOpening) ? Math.Clamp(eye.RightOpening, 0f, 100f) : 0f;
		}
		timeline.NativeEyeKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
		foreach (ActorVfxEventKeyframe vfxEvent in timeline.VfxEvents)
		{
			if (string.IsNullOrWhiteSpace(vfxEvent.Id))
			{
				vfxEvent.Id = Guid.NewGuid().ToString("N");
			}
			vfxEvent.Time = Math.Max(0f, vfxEvent.Time);
			vfxEvent.ResourcePath = (vfxEvent.ResourcePath ?? string.Empty).Trim();
			if (!Enum.IsDefined(vfxEvent.TargetMode))
			{
				vfxEvent.TargetMode = ActorVfxTargetMode.Self;
			}
		}
		timeline.Keyframes.Sort((ActorAnimationKeyframe a, ActorAnimationKeyframe b) =>
		{
			int num = a.Time.CompareTo(b.Time);
			int slotOrder = a.Slot.CompareTo(b.Slot);
			return num != 0 ? num : slotOrder != 0 ? slotOrder : a.Blend.CompareTo(b.Blend);
		});
		timeline.LipKeyframes.Sort((ActorLipKeyframe a, ActorLipKeyframe b) => a.Time.CompareTo(b.Time));
		timeline.GazeKeyframes.Sort((ActorGazeKeyframe a, ActorGazeKeyframe b) =>
		{
			int num = a.Time.CompareTo(b.Time);
			return (num != 0) ? num : a.Channel.CompareTo(b.Channel);
		});
		timeline.VfxEvents.Sort((ActorVfxEventKeyframe a, ActorVfxEventKeyframe b) => a.Time.CompareTo(b.Time));
	}

	private static CameraDofKeyframe CloneDofKeyframe(CameraDofKeyframe keyframe)
	{
		return new CameraDofKeyframe
		{
			Id = keyframe.Id,
			Time = keyframe.Time,
			Enabled = keyframe.Enabled,
			FocusDistance = keyframe.FocusDistance,
			UpdatedRendering = keyframe.UpdatedRendering,
			ManualFocus = keyframe.ManualFocus,
			FocusDistanceOverride = keyframe.FocusDistanceOverride,
			ReplayRecordedFocus = keyframe.ReplayRecordedFocus,
			NearFocusDistance = keyframe.NearFocusDistance,
			FarFocusDistance = keyframe.FarFocusDistance,
			FarBlurDistance = keyframe.FarBlurDistance,
			NearBlurRate = keyframe.NearBlurRate,
			FarBlurRate = keyframe.FarBlurRate,
			EffectMaskRate = keyframe.EffectMaskRate,
			FNumber = keyframe.FNumber,
			Interpolation = keyframe.Interpolation
		};
	}

	private static bool ValidOrbitAnchor(CameraOrbitAnchor value) =>
		IsFiniteVector(value.Position) && IsFiniteVector(value.LookAt);

	private static bool IsFiniteVector(Vector3 value) =>
		float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

	private static Quaternion NormalizeQuaternion(Quaternion value)
	{
		if (!(value.LengthSquared() > 1E-06f))
		{
			return Quaternion.Identity;
		}
		return Quaternion.Normalize(value);
	}
}


