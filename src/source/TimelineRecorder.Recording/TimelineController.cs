using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using TimelineRecorder.Entities;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Camera.NativeControl;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController : IDisposable
{
	private abstract record EditorUndoSnapshot;
	private sealed record TimelineEditSnapshot(CameraTimeline CameraTimeline, ActorTimeline ActorTimeline, ActorAnimationTimeline ActorAnimationTimeline,
		WorkspaceEditSnapshot? Workspace, WorldTimeline World, List<SceneObjectEntry> SceneObjects, List<TimelineKeyGroup> KeyGroups,
		BoneDraftHistory[] BoneDrafts, SceneAudioReference AudioReference, string? RootEditorRole, string? AnimationEditorRole) : EditorUndoSnapshot;


	private const float CameraPresetFollowSampleIntervalSeconds = 0.1f;

	private const int CameraPresetFollowMaximumSamples = 600;

	private const float CameraPresetAppendGapSeconds = 0.1f;

	private const float DirectorTimelineMinimumEditSeconds = 10f;

	private const float DirectorTimelineTailEditSeconds = 5f;

	private const float FrameworkGapThresholdSeconds = 1f;

	private readonly ICameraDriver cameraDriver;

	private readonly IActorRootDriver actorDriver;

	private readonly IActorAnimationDriver actorAnimationDriver;

	private readonly TimelineEntityManager entityManager = new TimelineEntityManager();
	private readonly List<TimelineKeyGroup> timelineKeyGroups = new();

	private readonly IPluginLog log;

	private readonly List<EditorUndoSnapshot> timelineUndoStack = new();

	private const int TimelineHistoryCapacity = 32;
	private readonly Stack<EditorUndoSnapshot> timelineRedoStack = new();

	private float cameraRecordTime;

	private float cameraRecordStartTime;
	private float cameraRecordDirectorStartTime;

	internal bool CameraRecordingStartFailed { get; private set; }
	internal int CameraRecordingMissedFrames { get; private set; }
	internal int CameraRecordingFrameworkGaps { get; private set; }
	internal float CameraRecordingLongestFrameworkGap { get; private set; }
	internal bool CameraRecordingFinalReadFailed { get; private set; }

	// Keep the existing track intact until an entire native parameter take is readable.
	private readonly List<CameraDofKeyframe> pendingDofRecording = new();
	private CameraDofKeyframe? pendingDofHold;
	private bool captureDofRecording, dofRecordingIncomplete;
	private string dofRecordingStatus = string.Empty;

	private void BeginDofRecording(float time)
	{
		pendingDofRecording.Clear();
		pendingDofHold = null;
		captureDofRecording = SyncCameraDofWithRecording && IsGposeDofAvailable;
		dofRecordingIncomplete = false;
		dofRecordingStatus = string.Empty;
		CaptureDofRecording(time);
	}

	private void CaptureDofRecording(float time)
	{
		if (!captureDofRecording || dofRecordingIncomplete) return;
		if (!float.IsFinite(time) || !cameraDofDriver.TryRead(out var frame))
		{
			dofRecordingIncomplete = true;
			dofRecordingStatus = "景深录制读取中断，未覆盖原景深轨道：" + cameraDofDriver.Status;
			return;
		}
		frame.Time = time;
		frame.Id = NewKeyframeId();
		frame.ReplayRecordedFocus = true;
		frame.Interpolation = KeyframeInterpolationMode.Smooth;
		if (pendingDofRecording.Count > 0 && SameDofParameters(pendingDofRecording[^1], frame))
		{
			pendingDofHold = frame;
			return;
		}
		if (pendingDofHold != null && pendingDofHold.Time > pendingDofRecording[^1].Time && pendingDofHold.Time < time)
			pendingDofRecording.Add(pendingDofHold);
		pendingDofHold = null;
		if (pendingDofRecording.Count > 0 && pendingDofRecording[^1].Time == time)
			pendingDofRecording[^1] = frame;
		else pendingDofRecording.Add(frame);
	}

	private void CommitDofRecording()
	{
		if (captureDofRecording && !dofRecordingIncomplete && pendingDofRecording.Count > 0)
		{
			if (pendingDofHold != null && pendingDofHold.Time > pendingDofRecording[^1].Time)
				pendingDofRecording.Add(pendingDofHold);
			float start = pendingDofRecording[0].Time, end = pendingDofHold?.Time ?? pendingDofRecording[^1].Time;
			var keys = CameraTimeline.DofKeyframes;
			CameraDofKeyframe? before = null, after = null;
			if (start > 0 && keys.Count > 0)
			{
				float time = MathF.BitDecrement(start);
				if (!keys.Any(key => key.Time == time) && TimelineMath.SampleCameraDof(CameraTimeline, time, out var sample))
				{
					sample.Id = NewKeyframeId();
					sample.Interpolation = KeyframeInterpolationMode.Smooth;
					before = sample;
				}
				pendingDofRecording[0].Interpolation = KeyframeInterpolationMode.Cut;
			}
			if (keys.Count > 0 && keys[^1].Time > end)
			{
				float time = MathF.BitIncrement(end);
				// Preserve the original suffix, including a key exactly one tick after the end.
				after = keys.FirstOrDefault(key => key.Time == time);
				if (after == null && TimelineMath.SampleCameraDof(CameraTimeline, time, out var sample))
				{
					sample.Id = NewKeyframeId();
					keys.Add(sample);
					after = sample;
				}
				if (after != null) after.Interpolation = KeyframeInterpolationMode.Cut;
			}
			keys.RemoveAll(k => k.Time >= start && k.Time <= end);
			if (before != null) keys.Add(before);
			keys.AddRange(pendingDofRecording);
			CameraTimeline.DofKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
			dofRecordingStatus = $"已记录 {pendingDofRecording.Count} 个景深参数采样。";
		}
		pendingDofRecording.Clear();
		pendingDofHold = null;
		captureDofRecording = false;
	}

	private static bool SameDofParameters(CameraDofKeyframe a, CameraDofKeyframe b) =>
		a.Enabled == b.Enabled && a.UpdatedRendering == b.UpdatedRendering && a.ManualFocus == b.ManualFocus
		&& a.FocusDistanceOverride == b.FocusDistanceOverride && a.FocusDistance == b.FocusDistance
		&& a.FNumber == b.FNumber && a.NearFocusDistance == b.NearFocusDistance
		&& a.FarFocusDistance == b.FarFocusDistance && a.FarBlurDistance == b.FarBlurDistance
		&& a.NearBlurRate == b.NearBlurRate && a.FarBlurRate == b.FarBlurRate && a.EffectMaskRate == b.EffectMaskRate;


	private bool cameraRecordUsesDirectorClock;

	private bool cameraRecordIncludesLens = true;

	private float cameraRecordElapsedTime;

	private float actorRecordTime;

	private float actorAnimationRecordTime;
	private TimelineActorEntity? singleRootRecordOwner, singleAnimationRecordOwner;
	private ActorBinding? singleAnimationRecordBinding;

	private float cameraPlaybackTime;

	private float actorPlaybackTime;
	private ActorBinding rootPlaybackBinding;
	private string rootPlaybackActorId;

	private float actorAnimationPlaybackTime;

	private float multiActorAnimationPlaybackTime;

	private float lastMultiActorAnimationPlaybackTime;

	private float actorWorkspacePlaybackTime;

	private float lastActorWorkspacePlaybackTime;

	private float actorWorkspaceAnimationPlaybackTime;

	private float lastActorWorkspaceAnimationPlaybackTime;

	private float actorWorkspaceRecordTime;

	private float directorPlaybackTime;

	private float lastDirectorPlaybackTime;

	private float directorCameraPlaybackTime;

	private float lastDirectorCameraPlaybackTime;

	private float directorActorRootPlaybackTime;

	private float lastDirectorActorRootPlaybackTime;

	private float directorActorAnimationPlaybackTime;

	private float lastDirectorActorAnimationPlaybackTime;

	private float playbackSpeed = 1f;

	private float cameraPlaybackSpeed = 1f;

	private float actorRootPlaybackSpeed = 1f;

	private float actorAnimationPlaybackSpeed = 1f;

	private HashSet<string>? actorWorkspacePlaybackEntityIds;

	private HashSet<string>? actorWorkspaceRecordingEntityIds;

	private readonly Dictionary<string, ActorRootKeyframe> lastActorWorkspaceRecordKeyframes = new Dictionary<string, ActorRootKeyframe>(StringComparer.Ordinal);

	private readonly Dictionary<string, Dictionary<uint, ActorAnimationKeyframe>> lastActorWorkspaceAnimationKeyframes = new Dictionary<string, Dictionary<uint, ActorAnimationKeyframe>>(StringComparer.Ordinal);

	private float lastActorAnimationPlaybackTime;
	private ActorBinding? singleAnimationBinding;
	private string? singleAnimationActorId;

	private CameraKeyframe? lastCameraKeyframe;

	private ActorRootKeyframe? lastActorKeyframe;

	private readonly Dictionary<uint, ActorAnimationKeyframe> lastActorAnimationKeyframes = new Dictionary<uint, ActorAnimationKeyframe>();

	private CameraLensKeyframe? lastCameraFovRecordKeyframe;

	private CameraLensKeyframe? lastCameraDistanceRecordKeyframe;

	private CameraKeyframe manualCameraFrame = new CameraKeyframe
	{
		Time = 0f,
		Kind = CameraKeyframeKind.Smooth,
		Fov = 0.78f,
		Distance = 5f
	};

	private ActorRootKeyframe manualActorFrame = new ActorRootKeyframe();

	private ActorAnimationKeyframe manualActorAnimationFrame = new ActorAnimationKeyframe
	{
		Speed = 1f,
		Interrupt = true
	};

	private ActorLipKeyframe manualActorLipFrame = new ActorLipKeyframe
	{
		Preset = "None",
		Speed = 1f
	};

	private readonly ICameraDofDriver cameraDofDriver;

	private readonly NativeEyeDriver nativeEyeDriver;
	private readonly Dictionary<string, NativeEyeDriver> nativeEyePlaybackDrivers = new(StringComparer.Ordinal);
	private string nativeEyePlaybackStatus = string.Empty;
	private bool evaluatingWorkspacePreview;
	private bool workspaceDofPreviewActive;
	private void ResetNativeEyePlaybackDrivers()
	{
		foreach (var driver in nativeEyePlaybackDrivers.Values) driver.Dispose();
		nativeEyePlaybackDrivers.Clear();
		nativeEyePlaybackStatus = string.Empty;
	}
	private NativeEyeKeyframe manualNativeEye = new() { TrackingIntensity = 0f };
	private sealed class WorkspaceEyeTake
	{
		public TimelineActorEntity Actor = null!;
		public ActorBinding Binding = null!;
		public NativeEyeDriver Driver = null!;
		public bool OwnsDriver, Failed, SceneGpose;
		public readonly List<NativeEyeKeyframe> Frames = new();
		public NativeEyeKeyframe? Hold;
	}
	private readonly List<WorkspaceEyeTake> workspaceEyeTakes = new();
	private void ClearWorkspaceEyeTakes()
	{
		foreach (var take in workspaceEyeTakes) if (take.OwnsDriver) take.Driver.Dispose();
		workspaceEyeTakes.Clear();
	}
	private void BeginWorkspaceEyeRecording(List<TimelineActorEntity> actors, float time)
	{
		ClearWorkspaceEyeTakes(); eyeRecordingStatus = string.Empty;
		if (!SyncEyelidsWithGaze || (!IsGPosing && !nativeEyeDriver.HasNativeActorAccess)) return;
		var selected = SelectedActorWorkspaceEntry;
		foreach (var actor in actors)
		{
			var sibling = nativeEyeDriver.CreatePlaybackSibling();
			if (sibling == null && actor.Id != selected?.Id) continue;
			workspaceEyeTakes.Add(new WorkspaceEyeTake { SceneGpose = IsGPosing, Actor = actor, Binding = CloneBinding(actor.Binding), Driver = sibling ?? nativeEyeDriver, OwnsDriver = sibling != null });
		}
		CaptureWorkspaceEyeRecording(time);
	}
	private void CaptureWorkspaceEyeRecording(float time)
	{
		foreach (var take in workspaceEyeTakes)
		{
			if (take.Failed || WorkspaceRecordingEnded(take.Actor.Id)) continue;
			take.Driver.SetBinding(take.Binding);
			if (take.SceneGpose != IsGPosing || !float.IsFinite(time) || !take.Driver.TryRead(out var frame))
			{ take.Failed = true; eyeRecordingStatus = "部分演员的眼开度读取失败，已保留其原轨道。"; continue; }
			var sample = ReadRecordedEyeControls(frame, take.Binding, take.Frames.Count != 0);
			if (sample == null) continue;
			frame = sample;
			frame.Id = NewKeyframeId(); frame.Time = time; frame.Interpolation = KeyframeInterpolationMode.Smooth;
			if (take.Frames.Count > 0 && SameEyeParameters(take.Frames[^1], frame)) { take.Hold = frame; continue; }
			if (take.Hold != null && take.Hold.Time > take.Frames[^1].Time && take.Hold.Time < time) take.Frames.Add(take.Hold);
			take.Hold = null;
			if (take.Frames.Count > 0 && take.Frames[^1].Time == time) take.Frames[^1] = frame;
			else take.Frames.Add(frame);
		}
	}
	private void FinishWorkspaceEyeRecording(float time, bool sampleFinal)
	{
		if (sampleFinal) CaptureWorkspaceEyeRecording(time);
		foreach (var take in workspaceEyeTakes)
		{
			if (take.Failed || take.Frames.Count == 0) continue;
			if (take.Hold != null && take.Hold.Time > take.Frames[^1].Time) take.Frames.Add(take.Hold);
			float start = take.Frames[0].Time, end = take.Hold?.Time ?? take.Frames[^1].Time;
			var target = take.Actor.AnimationTimeline;
			target.NativeEyeKeyframes.RemoveAll(k => k.Time >= start && k.Time <= end);
			target.NativeEyeKeyframes.AddRange(take.Frames.Select(CloneNativeEye));
			target.NativeEyeKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
			target.Duration = TimelineMath.ActorAnimationDuration(target);
		}
		ClearWorkspaceEyeTakes();
	}

	private readonly List<NativeEyeKeyframe> pendingNativeEye = new();
	private NativeEyeKeyframe? pendingNativeEyeHold;
	private bool nativeEyeRecording, nativeEyeReadFailed, nativeEyeRecordingSceneGpose;
	private string eyeRecordingStatus = string.Empty;
	private TimelineActorEntity? nativeEyeWorkspace;
	private ActorBinding? nativeEyeBinding;
	private void BeginNativeEyeRecording(TimelineActorEntity? selected)
	{
		pendingNativeEye.Clear(); pendingNativeEyeHold = null; nativeEyeReadFailed = false; eyeRecordingStatus = string.Empty; nativeEyeRecordingSceneGpose = IsGPosing; nativeEyeRecording = SyncEyelidsWithGaze && (IsGPosing || nativeEyeDriver.HasNativeActorAccess);
		nativeEyeWorkspace = selected != null && SameActorBinding(selected.Binding, ActorAnimationTimeline.Binding) ? selected : null;
		nativeEyeBinding = CloneBinding(ActorAnimationTimeline.Binding);
		CaptureNativeEyeRecording(0);
	}
	private void CaptureNativeEyeRecording(float time)
	{
		if (!nativeEyeRecording || nativeEyeReadFailed) return;
		nativeEyeDriver.SetBinding(nativeEyeBinding);
		if (nativeEyeRecordingSceneGpose != IsGPosing || !nativeEyeDriver.TryRead(out var frame) || !float.IsFinite(time)) { nativeEyeReadFailed = true; eyeRecordingStatus = "眼开度录制读取失败，保留原轨道。"; return; }
		var sample = ReadRecordedEyeControls(frame, nativeEyeBinding, pendingNativeEye.Count != 0);
		if (sample == null) return;
		frame = sample;
		frame.Id = NewKeyframeId(); frame.Time = time; frame.Interpolation = KeyframeInterpolationMode.Smooth;
		if (pendingNativeEye.Count > 0 && SameEyeParameters(pendingNativeEye[^1], frame)) { pendingNativeEyeHold = frame; return; }
		if (pendingNativeEyeHold != null && pendingNativeEyeHold.Time > pendingNativeEye[^1].Time && pendingNativeEyeHold.Time < time)
			pendingNativeEye.Add(pendingNativeEyeHold);
		pendingNativeEyeHold = null;
		if (pendingNativeEye.Count > 0 && pendingNativeEye[^1].Time == time) pendingNativeEye[^1] = frame;
		else pendingNativeEye.Add(frame);
	}
	private void FinishNativeEyeRecording(float time, bool sampleFinal)
	{
		if (sampleFinal) CaptureNativeEyeRecording(time);
		if (nativeEyeRecording && !nativeEyeReadFailed && pendingNativeEye.Count > 0)
		{
			if (pendingNativeEyeHold != null && pendingNativeEyeHold.Time > pendingNativeEye[^1].Time)
				pendingNativeEye.Add(pendingNativeEyeHold);
			float end = pendingNativeEyeHold?.Time ?? pendingNativeEye[^1].Time;
			void Commit(ActorAnimationTimeline target)
			{
				target.NativeEyeKeyframes.RemoveAll(k => k.Time >= 0 && k.Time <= end);
				target.NativeEyeKeyframes.AddRange(pendingNativeEye.Select(CloneNativeEye));
				target.NativeEyeKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
				target.Duration = TimelineMath.ActorAnimationDuration(target);
			}
			if (nativeEyeBinding != null && RecordingOwnerInEditor(nativeEyeWorkspace, nativeEyeBinding, ActorAnimationTimeline.Binding)) Commit(ActorAnimationTimeline);
			if (nativeEyeWorkspace != null && !ReferenceEquals(nativeEyeWorkspace.AnimationTimeline, ActorAnimationTimeline)) Commit(nativeEyeWorkspace.AnimationTimeline);
		}
		pendingNativeEye.Clear(); pendingNativeEye.TrimExcess(); pendingNativeEyeHold = null; nativeEyeRecording = false; nativeEyeWorkspace = null; nativeEyeBinding = null;
	}
	private NativeEyeKeyframe? ReadRecordedEyeControls(NativeEyeKeyframe live, ActorBinding binding, bool hadOverride)
	{
		bool authoredTracking = nativeEyeDriver.OwnsTrackingOverride(NativeEyeDriver.PlaybackKey(binding));
		return live.CopyLiveOverride(authoredTracking) ?? (hadOverride ? new NativeEyeKeyframe() : null);
	}

	private static bool SameEyeParameters(NativeEyeKeyframe a, NativeEyeKeyframe b) =>
		a.LiveTrackingOverride == b.LiveTrackingOverride && a.SameLiveControls(b);

	public NativeEyeKeyframe ManualNativeEye => manualNativeEye;
	public string NativeEyeStatus => !string.IsNullOrEmpty(nativeEyePlaybackStatus) ? nativeEyePlaybackStatus : !string.IsNullOrEmpty(eyeRecordingStatus) ? eyeRecordingStatus : nativeEyeDriver.Status;
	public bool ReadNativeEye() { if (!TryGetActorEditorBinding(out var binding)) return false; nativeEyeDriver.SetBinding(binding); if (!nativeEyeDriver.TryRead(out var value)) return false; manualNativeEye = value; return true; }
	public bool ApplyNativeEye() { if (!TryGetActorEditorBinding(out var binding)) return false; nativeEyeDriver.SetBinding(binding); return nativeEyeDriver.TryApply(manualNativeEye); }
	public void ResetNativeEyeTracking()
	{
		nativeEyeDriver.Reset();
		eyeRecordingStatus = string.Empty;
		if (!ReadNativeEye()) return;
		manualNativeEye.Tracking = false;
		manualNativeEye.TrackingIntensity = 0f;
		ApplyNativeEye();
	}
	public void AddNativeEyeKeyframe()
	{
		var frame = CloneNativeEye(manualNativeEye);
		frame.LiveTrackingOverride = frame.EffectiveTrackingIntensity > 0;
		frame.Id = NewKeyframeId(); frame.Time = NativeEyeState.CurrentTime;
		ActorAnimationTimeline.NativeEyeKeyframes.RemoveAll(k => Math.Abs(k.Time - frame.Time) < 0.0005f);
		ActorAnimationTimeline.NativeEyeKeyframes.Add(frame);
		ActorAnimationTimeline.NativeEyeKeyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
		ActorAnimationTimeline.Duration = TimelineMath.ActorAnimationDuration(ActorAnimationTimeline);
		CaptureCurrentAnimationToSelectedWorkspaceEntry();
	}
	private static NativeEyeKeyframe CloneNativeEye(NativeEyeKeyframe f) => new()
	{ Id=f.Id, Time=f.Time, Tracking=f.Tracking, TrackingIntensity=f.TrackingIntensity, ManualOpening=f.ManualOpening, LeftOpening=f.LeftOpening,
	  RightOpening=f.RightOpening, Interpolation=f.Interpolation, LiveTrackingOverride=f.LiveTrackingOverride };


	private CameraDofKeyframe manualCameraDofFrame = new CameraDofKeyframe
	{
		Enabled = true,
		FocusDistance = 10f
	};




	private readonly IActorGazeDriver actorGazeDriver;

	private readonly Dictionary<string, ActorAnimationTimeline> pendingWorkspaceGaze = new(StringComparer.Ordinal);
	private ActorAnimationTimeline? pendingSingleGaze;
	private string gazeRecordingStatus = string.Empty;
	private bool rootOwnsGazeRecording, rootOwnsAnimationRecording, rootOwnsCameraRecording, workspaceOwnsCameraRecording;
	private TimelineActorEntity? singleGazeWorkspace;

	private readonly Dictionary<ActorGazeChannel, ActorGazeKeyframe> lastActorGazeKeyframes = new Dictionary<ActorGazeChannel, ActorGazeKeyframe>();

	private readonly Dictionary<string, Dictionary<ActorGazeChannel, ActorGazeKeyframe>> lastActorWorkspaceGazeKeyframes = new Dictionary<string, Dictionary<ActorGazeChannel, ActorGazeKeyframe>>(StringComparer.Ordinal);

	private ActorGazeKeyframe manualActorGazeFrame = new ActorGazeKeyframe
	{
		Channel = ActorGazeChannel.Head,
		Enabled = true,
		Interpolation = KeyframeInterpolationMode.Smooth
	};

	private readonly IActorVfxDriver actorVfxDriver;

	private ActorVfxEventKeyframe manualActorVfxFrame = new ActorVfxEventKeyframe();

	public SmartKeyframeSettings SmartSettings { get; } = new SmartKeyframeSettings();

	public TimelineCameraEntity CameraEntity => entityManager.Camera;

	public CameraTimeline CameraTimeline
	{
		get
		{
			return CameraEntity.Timeline;
		}
		private set
		{
			CameraEntity.Timeline = value;
		}
	}

	public ActorTimeline ActorTimeline { get; private set; } = new ActorTimeline();

	public ActorAnimationTimeline ActorAnimationTimeline { get; private set; } = new ActorAnimationTimeline();

	public List<ActorAnimationTrack> ActorAnimationTracks { get; } = new List<ActorAnimationTrack>();

	public IReadOnlyList<TimelineActorEntity> ActorWorkspaceEntries => entityManager.ActorEntities;

	public IReadOnlyList<TimelineActorEntity> SelectedActorWorkspaceEntries => entityManager.SelectedActors;

	public bool CanPlayActorWorkspace
	{
		get
		{
			return ActorWorkspaceEntries.Any(HasWorkspacePlaybackContent) ||
				((ActorWorkspaceEntries.Count == 0 || SyncCameraWithActorPlayback) &&
					TimelineMath.CameraDuration(CameraTimeline) > 0f);
		}
	}

	private bool HasWorkspacePlaybackContent(TimelineActorEntity actor) =>
		(IsActorTrackEnabled(actor.Id, "root") && actor.RootTimeline.Keyframes.Any(key => !IsPlaybackHold(key.Id))) ||
		TimelineMath.HasActorAnimationContent(actor.AnimationTimeline);

	public TimelineState CameraState { get; } = new TimelineState();

	public TimelineState CameraLensState { get; } = new TimelineState();

	public TimelineState CameraFovState { get; } = new TimelineState();

	public TimelineState CameraDistanceState { get; } = new TimelineState();

	public TimelineState ActorState { get; } = new TimelineState();

	public TimelineState ActorAnimationState { get; } = new TimelineState();

	public TimelineState ActorLipState { get; } = new TimelineState();

	public TimelineState MultiActorAnimationState { get; } = new TimelineState();

	public TimelineState ActorWorkspaceState { get; } = new TimelineState();

	public string CameraPath { get; set; }

	public string ActorPath { get; set; }

	public string ActorAnimationPath { get; set; }

	public string SceneProjectPath { get; set; }

	public string SceneProjectStatusCn { get; private set; } = string.Empty;

	public string SceneProjectStatusEn { get; private set; } = string.Empty;

	public SceneProjectImportResult? LastSceneProjectImportResult { get; private set; }

	public bool IsCameraRecording { get; private set; }

	public bool IsActorRecording { get; private set; }

	public bool IsActorAnimationRecording { get; private set; }

	public bool IsCameraPlaying { get; private set; }

	public bool IsActorPlaying { get; private set; }

	public bool IsActorAnimationPlaying { get; private set; }

	public bool IsMultiActorAnimationPlaying { get; private set; }

	public bool IsActorWorkspacePlaying { get; private set; }

	public bool IsActorWorkspaceRecording { get; private set; }

	public bool IsDirectorPlaying { get; private set; }

	public bool SyncCameraWithActorPlayback { get; set; }

	public bool SyncActorAnimationWithActorPlayback { get; set; } = true;

	public bool SyncCameraWithActorRecording { get; set; }

	public bool SyncCameraLensWithActorRecording { get; set; }

	private bool syncCameraDofWithRecording = true;
	public bool SyncCameraDofWithRecording
	{
		get => syncCameraDofWithRecording;
		set
		{
			if (value == syncCameraDofWithRecording) return;
			syncCameraDofWithRecording = value;
			if (IsCameraRecording) BeginDofRecording(cameraRecordTime);
		}
	}

	public bool SyncActorAnimationWithActorRecording { get; set; } = true;

	public bool AllowFreeCamKeyboardInput { get; set; }

	public bool LiveCameraMonitor { get; set; } = true;
	private float liveCameraMonitorEditDelay;

	public bool LiveActorMonitor { get; set; } = true;

	public bool CameraLensKeyframesSyncPosition { get; set; }

	public bool CameraRecordPreserveDirectorOffset { get; set; } = true;

	public bool CameraPresetsFollowActorRoot { get; set; }


	public bool CameraBreathingOverlayEnabled { get; set; }

	public float CameraBreathingSpeed { get; set; } = 1f;

	public float CameraBreathingStrength { get; set; } = 1f;

	public bool LoopAllActorAnimationTracks { get; set; }

	public bool LoopActorWorkspacePlayback { get; set; }

	public bool LoopDirectorPlayback { get; set; }
	public bool ResetAnimationOnDirectorEnd { get; set; } = true;

	public bool SyncPlaybackSpeedWithCamera { get; set; } = true;

	public bool SyncPlaybackSpeedWithActorRoot { get; set; } = true;

	public bool SyncPlaybackSpeedWithActorAnimation { get; set; } = true;

	public float PlaybackSpeed
	{
		get
		{
			return playbackSpeed;
		}
		set
		{
			playbackSpeed = ClampPlaybackSpeed(value);
			CameraPlaybackSpeed = playbackSpeed;
			ActorRootPlaybackSpeed = playbackSpeed;
			ActorAnimationPlaybackSpeed = playbackSpeed;
		}
	}

	public float CameraPlaybackSpeed
	{
		get
		{
			return cameraPlaybackSpeed;
		}
		set
		{
			cameraPlaybackSpeed = ClampPlaybackSpeed(value);
			SyncDirectorPlaybackClocks(DirectorOwnsPlaybackClock ? directorPlaybackTime : DirectorCurrentTime);
		}
	}

	public float ActorRootPlaybackSpeed
	{
		get
		{
			return actorRootPlaybackSpeed;
		}
		set
		{
			actorRootPlaybackSpeed = ClampPlaybackSpeed(value);
			SyncDirectorPlaybackClocks(DirectorOwnsPlaybackClock ? directorPlaybackTime : DirectorCurrentTime);
		}
	}

	public float ActorAnimationPlaybackSpeed
	{
		get
		{
			return actorAnimationPlaybackSpeed;
		}
		set
		{
			actorAnimationPlaybackSpeed = ClampPlaybackSpeed(value);
			SyncDirectorPlaybackClocks(DirectorOwnsPlaybackClock ? directorPlaybackTime : DirectorCurrentTime);
		}
	}

	public float CameraPreviewTime { get; set; }

	public float ActorPreviewTime { get; set; }

	public float ManualCameraKeyTime { get; set; }

	public CameraKeyframe ManualCameraFrame => manualCameraFrame;

	public float ManualActorKeyTime { get; set; }

	public ActorRootKeyframe ManualActorFrame => manualActorFrame;

	public float ManualActorAnimationKeyTime { get; set; }

	public ActorAnimationKeyframe ManualActorAnimationFrame => manualActorAnimationFrame;

	public ActorLipKeyframe ManualActorLipFrame => manualActorLipFrame;

	public string CameraStatus => cameraDriver.Status;

	internal bool IsCameraAvailable => cameraDriver.IsAvailable;

	public IReadOnlyList<CameraPointerDiagnostic> CameraPointerDiagnostics
	{
		get
		{
			if (!(cameraDriver is IInspectableCameraDriver inspectableCameraDriver))
			{
				return Array.Empty<CameraPointerDiagnostic>();
			}
			return inspectableCameraDriver.GetCameraPointerDiagnostics();
		}
	}

	public NativeCameraSnapshot CameraSnapshot
	{
		get
		{
			if (!(cameraDriver is IInspectableCameraDriver inspectableCameraDriver))
			{
				return NativeCameraSnapshot.Unavailable("当前相机驱动没有原生相机诊断快照。");
			}
			return inspectableCameraDriver.GetCameraSnapshot();
		}
	}

	public string ActorStatus => actorDriver.Status;

	public string ActorRecordingStatus { get; private set; } = string.Empty;

	public string ActorAnimationStatus => actorAnimationDriver.Status;

	public ActorBinding? CurrentActorBinding => actorDriver.CurrentBinding;

	public IReadOnlyList<ActorBinding> AvailableActors => FilterSceneActorChoices(actorDriver.EnumerateActors());

	public string? SelectedActorAnimationTrackId { get; private set; }

	public string? SelectedActorWorkspaceEntryId { get; private set; }

	public TimelineActorEntity? SelectedActorWorkspaceEntry => entityManager.SelectedActor;

	public TimelineEntityManager EntityManager => entityManager;

	public bool IsCameraFreeCamEnabled => cameraDriver.IsFreeCameraEnabled;
	internal bool IsFocusTargetViewEnabled => cameraDriver.IsFocusTargetViewEnabled;

	internal bool ToggleFocusTargetView()
	{
		if (IsFocusTargetViewEnabled) return cameraDriver.SetFocusTargetView(false);
		if (!cameraDriver.SetFocusTargetView(true)) return false;
		StopCameraPlayback();
		cameraDriver.SetFreeCameraEnabled(false);
		return true;
	}

	internal bool SetFreeCameraCharacterLock(bool enabled) => cameraDriver.SetFreeCameraCharacterLock(enabled);

	public bool UseSafeCameraBackend
	{
		get
		{
			if (!(cameraDriver is SwitchingCameraDriver switchingCameraDriver))
			{
				return true;
			}
			return switchingCameraDriver.UseSafeCameraBackend;
		}
		set
		{
			if (cameraDriver is SwitchingCameraDriver switchingCameraDriver)
			{
				if (value)
				{
					StopCameraPlayback();
					cameraDriver.SetFreeCameraEnabled(enabled: false);
				}
				switchingCameraDriver.UseSafeCameraBackend = value;
				if (value)
				{
					switchingCameraDriver.EnableExperimentalCameraHooks = false;
				}
				else
				{
					switchingCameraDriver.ResetExperimentalFailure();
				}
			}
		}
	}

	public bool EnableExperimentalCameraHooks
	{
		get
		{
			if (cameraDriver is SwitchingCameraDriver switchingCameraDriver)
			{
				return switchingCameraDriver.EnableExperimentalCameraHooks;
			}
			return false;
		}
		set
		{
			if (cameraDriver is SwitchingCameraDriver switchingCameraDriver)
			{
				if (!value)
				{
					StopCameraPlayback();
					cameraDriver.SetFreeCameraEnabled(enabled: false);
					if (pausedPlayback is { Camera: true } paused)
						pausedPlayback = paused with { Camera = false };
					switchingCameraDriver.EnableExperimentalCameraHooks = false;
					switchingCameraDriver.UseSafeCameraBackend = true;
				}
				else
				{
					StopCameraPlayback();
					cameraDriver.SetFreeCameraEnabled(enabled: false);
					ReleaseCameraOutput();
					switchingCameraDriver.ResetExperimentalFailure();
					switchingCameraDriver.UseSafeCameraBackend = false;
					switchingCameraDriver.EnableExperimentalCameraHooks = true;
				}
			}
		}
	}

	public bool IsUsingExperimentalCameraBackend
	{
		get
		{
			if (cameraDriver is SwitchingCameraDriver switchingCameraDriver)
			{
				return switchingCameraDriver.IsUsingExperimentalBackend;
			}
			return false;
		}
	}

	private bool HasCameraMotionOrLens => CameraTimeline.Keyframes.Count > 0 ||
		TimelineMath.HasFovTrack(CameraTimeline) || TimelineMath.HasDistanceTrack(CameraTimeline);

	private bool CanApplySynchronizedActorCamera
	{
		get
		{
			if (SyncCameraWithActorPlayback && HasCameraMotionOrLens)
			{
				return IsUsingExperimentalCameraBackend;
			}
			return false;
		}
	}

	private bool CanApplyActorWorkspaceCamera
	{
		get
		{
			if (HasCameraMotionOrLens && IsUsingExperimentalCameraBackend)
			{
				if (!SyncCameraWithActorPlayback)
				{
					return !GetActorWorkspacePlaybackEntries().Any();
				}
				return true;
			}
			return false;
		}
	}

	public bool CanUndoTimelineEdit => timelineUndoStack.Count > 0;

	public bool CanRedoTimelineEdit => timelineRedoStack.Count != 0;

	private float CameraPlaybackScale
	{
		get
		{
			if (!SyncPlaybackSpeedWithCamera)
			{
				return 1f;
			}
			return CameraPlaybackSpeed;
		}
	}

	private float ActorRootPlaybackScale
	{
		get
		{
			if (!SyncPlaybackSpeedWithActorRoot)
			{
				return 1f;
			}
			return ActorRootPlaybackSpeed;
		}
	}

	private float ActorAnimationPlaybackScale
	{
		get
		{
			if (!SyncPlaybackSpeedWithActorAnimation)
			{
				return 1f;
			}
			return ActorAnimationPlaybackSpeed;
		}
	}

	public float DirectorDuration => GetDirectorDuration(includeCamera: true, out _);

	private float GetDirectorDuration(bool includeCamera, out float rootEnd)
	{
		float val = Math.Max(Math.Max(WorldTimeline.Duration, SceneObjectsDuration), ReferenceAudioEnd);
		if (includeCamera)
			val = Math.Max(val, ToDirectorCameraTime(TimelineMath.CameraDuration(CameraTimeline)));
		rootEnd = TimelineMath.ActorDuration(ActorTimeline);
		val = Math.Max(val, ToDirectorActorAnimationTime(TimelineMath.ActorAnimationDuration(ActorAnimationTimeline)));
		foreach (TimelineActorEntity actorWorkspaceEntry in ActorWorkspaceEntries)
		{
			rootEnd = Math.Max(rootEnd, TimelineMath.ActorDuration(actorWorkspaceEntry.RootTimeline));
			val = Math.Max(val, ToDirectorActorAnimationTime(TimelineMath.ActorAnimationDuration(actorWorkspaceEntry.AnimationTimeline)));
		}
		val = Math.Max(val, ToDirectorActorRootTime(rootEnd));
		if (val == 0 && sceneObjects.Any(entry => GetSceneCueId(entry, 0) != null) &&
		    !ActorAnimationTimeline.Keyframes.Any(frame => frame.ActionTimelineId != 0) &&
		    !ActorWorkspaceEntries.Any(actor => actor.AnimationTimeline.Keyframes.Any(frame => frame.ActionTimelineId != 0)))
			return 10f; // Standalone preview with no timed content.
		return val;
	}

	public float DirectorCurrentTime { get; private set; }

	public float DirectorViewDuration => Math.Max(10f, Math.Max(DirectorDuration, DirectorCurrentTime) + 5f);

	public ActorAnimationTrack? SelectedActorAnimationTrack
	{
		get
		{
			if (SelectedActorAnimationTrackId != null)
			{
				return ActorAnimationTracks.FirstOrDefault((ActorAnimationTrack track) => track.Id == SelectedActorAnimationTrackId);
			}
			return null;
		}
	}

	public TimelineState CameraDofState { get; } = new TimelineState();

	public CameraDofKeyframe ManualCameraDofFrame => manualCameraDofFrame;

	public string CameraDofStatus => string.IsNullOrEmpty(dofRecordingStatus) ? cameraDofDriver.Status : dofRecordingStatus;

	public bool IsGposeDofAvailable => cameraDofDriver.IsGPosing || cameraDofDriver.IsAvailable;

	public TimelineState NativeEyeState { get; } = new TimelineState();

	public TimelineState ActorGazeState { get; } = new TimelineState();

	public ActorGazeKeyframe ManualActorGazeFrame => manualActorGazeFrame;

	public ActorGazeEditMode ActorGazeEditMode { get; set; } = ActorGazeEditMode.Head;

	public bool SyncActorGazeWithActorRecording { get; set; } = true;
	public bool SyncEyelidsWithGaze { get; set; } = true;

	public bool IsGPosing => actorGazeDriver.IsGPosing;
	public bool IsActorGazePoseBlocked => actorGazeDriver.IsExternalPoseActive;

	public string ActorGazeStatus => string.IsNullOrEmpty(gazeRecordingStatus) ? actorGazeDriver.Status : gazeRecordingStatus;
	public void ReleaseLiveGaze()
	{
		var selected = SelectedActorWorkspaceEntry;
		var binding = selected?.Binding ?? actorDriver.CurrentBinding;
		if (binding == null) return;
		CancelGazeRestore(binding);
		if (selected != null && activeMirrorOutputs.TryGetValue(selected, out var mirror)) mirror.ReleaseLocalGaze();
		else actorGazeDriver.Reset(binding);
	}

	public TimelineState ActorVfxState { get; } = new TimelineState();

	public ActorVfxEventKeyframe ManualActorVfxFrame => manualActorVfxFrame;

	public string ActorVfxStatus => actorVfxDriver.Status;

	public TimelineController(ICameraDriver cameraDriver, IActorRootDriver actorDriver, IActorAnimationDriver actorAnimationDriver, IActorGazeDriver actorGazeDriver, ICameraDofDriver cameraDofDriver, IActorVfxDriver actorVfxDriver, string configDirectory, IPluginLog log, NativeEyeDriver nativeEyeDriver, IWorldDriver? worldDriver = null, IActorParameterDriver? parameterDriver = null, IActorSpawnDriver? actorSpawnDriver = null, IActorAppearanceDriver? appearanceDriver = null)
	{
		this.appearanceDriver=appearanceDriver;
		if(appearanceDriver!=null)appearanceDriver.ModelRedrawn+=OnAppearanceModelRedrawn;
		this.actorSpawnDriver = actorSpawnDriver;
		this.parameterDriver = parameterDriver;
		this.worldDriver = worldDriver;
		this.nativeEyeDriver = nativeEyeDriver;
		this.cameraDriver = cameraDriver;
		this.actorDriver = actorDriver;
		this.actorAnimationDriver = actorAnimationDriver;
		this.actorGazeDriver = actorGazeDriver;
		this.cameraDofDriver = cameraDofDriver;
		this.actorVfxDriver = actorVfxDriver;
		this.log = log;
		CameraPath = Path.Combine(configDirectory, "default.gcam");
		ActorPath = Path.Combine(configDirectory, "default.gactor");
		ActorAnimationPath = Path.Combine(configDirectory, "default.ganim");
		SceneProjectPath = Path.Combine(configDirectory, "default.gaaa");
	}

	private void EnsureExperimentalCameraForSynchronizedActorPlayback()
	{
		if (SyncCameraWithActorPlayback && HasCameraMotionOrLens && !IsUsingExperimentalCameraBackend)
		{
			EnableExperimentalCameraHooks = true;
		}
	}

	private void EnsureExperimentalCameraForActorWorkspacePlayback()
	{
		if (HasCameraMotionOrLens && !IsUsingExperimentalCameraBackend && (SyncCameraWithActorPlayback || !GetActorWorkspacePlaybackEntries().Any()))
		{
			EnableExperimentalCameraHooks = true;
		}
	}

	private void EnsureExperimentalCameraForTimelinePlayback()
	{
		if (!IsCameraRecording && HasCameraMotionOrLens && !IsUsingExperimentalCameraBackend)
		{
			EnableExperimentalCameraHooks = true;
		}
	}

	public void DeleteTimelineKeyframes(IEnumerable<string> keyIds)
	{
		HashSet<string> ids = keyIds.Where((string x) => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
		if (ids.Count != 0)
		{
			if (IsPoseKeySelection(ids)) { EditBoneKeyTimes(ids, null, recordUndo: true); return; }
			if (ids.Any(IsWorldTimingKey) && ids.All(id => IsWorldTimingKey(id) || IsSceneTimingKey(id) || IsRootTimingKey(id))) { DeleteWorldSceneKeys(ids); return; }
			PushTimelineUndoSnapshot(includeWorkspace: true);
			CameraTimeline.Keyframes.RemoveAll((CameraKeyframe x) => ids.Contains(TimelineKeyId("camera", x.Id)));
			CameraTimeline.LensKeyframes.RemoveAll((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("lens", x.Id)));
			CameraTimeline.FovKeyframes.RemoveAll((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("fov", x.Id)));
			CameraTimeline.DistanceKeyframes.RemoveAll((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("distance", x.Id)));
			CameraTimeline.DofKeyframes.RemoveAll((CameraDofKeyframe x) => ids.Contains(TimelineKeyId("dof", x.Id)));
			WorldTimeline.Keyframes.RemoveAll(x => ids.Contains(TimelineKeyId("world", x.Id)));
            DeleteSceneKeys(ids);
			DeleteActorWorkspaceTimelineKeys(ids);
			AfterTimelineBulkEdit();
		}
	}

	public void BeginTimelineEdit()
	{
		PushTimelineUndoSnapshot();
	}

	public void BeginTimelineKeyframeDragMove()
	{
		PushTimelineUndoSnapshot();
	}

	public void ClearTimelineKeySelection()
	{
		CameraState.SelectedKeyframeId = null;
		CameraLensState.SelectedKeyframeId = null;
		CameraFovState.SelectedKeyframeId = null;
		CameraDistanceState.SelectedKeyframeId = null;
		CameraDofState.SelectedKeyframeId = null;
		ActorState.SelectedKeyframeId = null;
		ActorAnimationState.SelectedKeyframeId = null;
		ActorLipState.SelectedKeyframeId = null;
		ActorGazeState.SelectedKeyframeId = null;
		NativeEyeState.SelectedKeyframeId = null;
		ActorVfxState.SelectedKeyframeId = null;
        ActorRaceState.SelectedKeyframeId=null;
	}

	public bool MoveTimelineKeyframes(IEnumerable<string> keyIds, float deltaSeconds, bool recordUndo = true)
	{
		if (!float.IsFinite(deltaSeconds) || Math.Abs(deltaSeconds) < .0001f) return false;
		return MoveResolvedTimelineKeys(ResolveTimelineKeyMoveIds(keyIds), deltaSeconds, recordUndo);
	}

	internal HashSet<string> ResolveTimelineKeyMoveIds(IEnumerable<string> keyIds)
	{
		var ids = keyIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
		if (ActorWorkspaceEntries.Count == 0)
		{
			ids.UnionWith(LinkedActorAnimationMoveIds(ActorAnimationTimeline, ids));
			return ids;
		}

		// Resolve each actor against the original selection. Legacy tokens only belong to the selected actor.
		var linked = new List<string>();
		foreach (var actor in ActorWorkspaceEntries)
		{
			var actorIds = TimelineKeyReference.ForActor(ids, actor.Id, actor.Id == SelectedActorWorkspaceEntry?.Id);
			string prefix = TimelineKeyReference.ActorPrefix(actor.Id);
			linked.AddRange(LinkedActorAnimationMoveIds(actor.AnimationTimeline, actorIds).Select(id => prefix + id));
		}
		ids.UnionWith(linked);
		return ids;
	}

	internal bool MoveResolvedTimelineKeys(HashSet<string> ids, float deltaSeconds, bool recordUndo)
	{
		if (ids.Count == 0 || !float.IsFinite(deltaSeconds) || Math.Abs(deltaSeconds) < .0001f) return false;
		deltaSeconds = Math.Max(deltaSeconds, -MinimumTimelineKeyTime(ids));
		if (Math.Abs(deltaSeconds) < 0.0001f) return false;
		if (IsPoseKeySelection(ids))
			return EditBoneKeyTimes(ids, (time, rate) => Math.Max(0, (float)(time + (double)deltaSeconds * rate)), recordUndo);
		if (ids.Any(IsWorldTimingKey) || ids.All(IsSceneTimingKey) ||
            (IsActorRecording || IsActorWorkspaceRecording) && ids.All(IsRootTimingKey))
			return RetimeMixedTimelineKeys(ids, time => Math.Max(0, time + deltaSeconds), 1, recordUndo, checkGroupCollisions: false);
		if (!CanMoveActorBoneKeys(ids, deltaSeconds * ActorAnimationPlaybackScale)) return false;
		if (recordUndo)
		{
			PushTimelineUndoSnapshot(includeWorkspace: true);
		}
		float num = deltaSeconds * CameraPlaybackScale;
		float actorRootDelta = deltaSeconds * ActorRootPlaybackScale;
		float actorAnimationDelta = deltaSeconds * ActorAnimationPlaybackScale;
		foreach (CameraKeyframe item in CameraTimeline.Keyframes.Where((CameraKeyframe x) => ids.Contains(TimelineKeyId("camera", x.Id))))
		{
			item.Time = Math.Max(0f, item.Time + num);
		}
		foreach (CameraLensKeyframe item2 in CameraTimeline.LensKeyframes.Where((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("lens", x.Id))))
		{
			item2.Time = Math.Max(0f, item2.Time + num);
		}
		foreach (CameraLensKeyframe item3 in CameraTimeline.FovKeyframes.Where((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("fov", x.Id))))
		{
			item3.Time = Math.Max(0f, item3.Time + num);
		}
		foreach (CameraLensKeyframe item4 in CameraTimeline.DistanceKeyframes.Where((CameraLensKeyframe x) => ids.Contains(TimelineKeyId("distance", x.Id))))
		{
			item4.Time = Math.Max(0f, item4.Time + num);
		}
		foreach (CameraDofKeyframe item5 in CameraTimeline.DofKeyframes.Where((CameraDofKeyframe x) => ids.Contains(TimelineKeyId("dof", x.Id))))
		{
			item5.Time = Math.Max(0f, item5.Time + num);
		}
		MoveActorWorkspaceTimelineKeys(ids, actorRootDelta, actorAnimationDelta);
        var changedScenes = ids.Any(IsSceneTimingKey)
            ? EditSceneKeyTimes((token, time) => ids.Contains(token) ? Math.Max(0, time + deltaSeconds) : null) : null;
		AfterTimelineBulkEdit(membershipChanged: false);
        if (changedScenes != null) RefreshRetimedSceneObjects(changedScenes);
		return true;
	}

	private void DeleteActorWorkspaceTimelineKeys(HashSet<string> ids)
	{
		var editorIds = SelectedActorWorkspaceEntry is { } selected ? TimelineKeyReference.ForActor(ids, selected.Id, true) : ids;
		ActorTimeline.Keyframes.RemoveAll((ActorRootKeyframe x) => editorIds.Contains(TimelineKeyId("root", x.Id)));
		ActorAnimationTimeline.Keyframes.RemoveAll((ActorAnimationKeyframe x) => editorIds.Contains(TimelineKeyId("anim", x.Id)));
		ActorAnimationTimeline.LipKeyframes.RemoveAll((ActorLipKeyframe x) => editorIds.Contains(TimelineKeyId("lip", x.Id)));
		ActorAnimationTimeline.GazeKeyframes.RemoveAll((ActorGazeKeyframe x) => editorIds.Contains(TimelineKeyId("gaze", x.Id)));
		RemoveActorBoneKeys(ActorAnimationTimeline, editorIds);
		ActorAnimationTimeline.NativeEyeKeyframes.RemoveAll(x => editorIds.Contains(TimelineKeyId("native_eye", x.Id)));
		ActorAnimationTimeline.ParameterKeyframes.RemoveAll(x => editorIds.Contains(TimelineKeyId("params", x.Id)));
		ActorAnimationTimeline.RaceKeyframes.RemoveAll(x => editorIds.Contains(TimelineKeyId("race", x.Id)));
		ActorAnimationTimeline.VfxEvents.RemoveAll((ActorVfxEventKeyframe x) => editorIds.Contains(TimelineKeyId("vfx", x.Id)));
		foreach (TimelineActorEntity actorWorkspaceEntry in ActorWorkspaceEntries)
		{
			var actorIds = TimelineKeyReference.ForActor(ids, actorWorkspaceEntry.Id, actorWorkspaceEntry.Id == SelectedActorWorkspaceEntry?.Id);
			actorWorkspaceEntry.RootTimeline.Keyframes.RemoveAll((ActorRootKeyframe x) => actorIds.Contains(TimelineKeyId("root", x.Id)));
			actorWorkspaceEntry.AnimationTimeline.Keyframes.RemoveAll((ActorAnimationKeyframe x) => actorIds.Contains(TimelineKeyId("anim", x.Id)));
			actorWorkspaceEntry.AnimationTimeline.LipKeyframes.RemoveAll((ActorLipKeyframe x) => actorIds.Contains(TimelineKeyId("lip", x.Id)));
			actorWorkspaceEntry.AnimationTimeline.GazeKeyframes.RemoveAll((ActorGazeKeyframe x) => actorIds.Contains(TimelineKeyId("gaze", x.Id)));
			RemoveActorBoneKeys(actorWorkspaceEntry.AnimationTimeline, TimelineKeyReference.ForActor(ids, actorWorkspaceEntry.Id,
				actorWorkspaceEntry.Id == SelectedActorWorkspaceEntry?.Id));
			actorWorkspaceEntry.AnimationTimeline.NativeEyeKeyframes.RemoveAll(x => actorIds.Contains(TimelineKeyId("native_eye", x.Id)));
			actorWorkspaceEntry.AnimationTimeline.ParameterKeyframes.RemoveAll(x => actorIds.Contains(TimelineKeyId("params", x.Id)));
		actorWorkspaceEntry.AnimationTimeline.RaceKeyframes.RemoveAll(x => actorIds.Contains(TimelineKeyId("race", x.Id)));
			actorWorkspaceEntry.AnimationTimeline.VfxEvents.RemoveAll((ActorVfxEventKeyframe x) => actorIds.Contains(TimelineKeyId("vfx", x.Id)));
		}
		RefreshCurrentEditorsFromSelectedWorkspace();
	}

	private void MoveActorWorkspaceTimelineKeys(HashSet<string> ids, float actorRootDelta, float actorAnimationDelta)
	{
		if (ActorWorkspaceEntries.Count == 0)
		{
			MoveBoneKeys(ActorAnimationTimeline, ids, actorAnimationDelta);
			foreach (var key in ActorAnimationTimeline.ParameterKeyframes.Where(k => ids.Contains(TimelineKeyId("params", k.Id)))) key.Time = Math.Max(0, key.Time + actorAnimationDelta);
			foreach(var key in ActorAnimationTimeline.RaceKeyframes.Where(k => ids.Contains(TimelineKeyId("race", k.Id)))) key.Time=Math.Max(0,key.Time+actorAnimationDelta);
			foreach (ActorRootKeyframe item in ActorTimeline.Keyframes.Where((ActorRootKeyframe x) => ids.Contains(TimelineKeyId("root", x.Id))))
			{
				item.Time = Math.Max(0f, item.Time + actorRootDelta);
			}
			foreach (ActorAnimationKeyframe item2 in ActorAnimationTimeline.Keyframes.Where((ActorAnimationKeyframe x) => ids.Contains(TimelineKeyId("anim", x.Id))))
			{
				item2.Time = Math.Max(0f, item2.Time + actorAnimationDelta);
			}
			foreach (ActorLipKeyframe item3 in ActorAnimationTimeline.LipKeyframes.Where((ActorLipKeyframe x) => ids.Contains(TimelineKeyId("lip", x.Id))))
			{
				item3.Time = Math.Max(0f, item3.Time + actorAnimationDelta);
			}
			foreach (ActorGazeKeyframe item4 in ActorAnimationTimeline.GazeKeyframes.Where((ActorGazeKeyframe x) => ids.Contains(TimelineKeyId("gaze", x.Id))))
			{
				item4.Time = Math.Max(0f, item4.Time + actorAnimationDelta);
			}
			foreach (NativeEyeKeyframe item5 in ActorAnimationTimeline.NativeEyeKeyframes.Where(x => ids.Contains(TimelineKeyId("native_eye", x.Id))))
			{
				item5.Time = Math.Max(0f, item5.Time + actorAnimationDelta);
			}
			{
				foreach (ActorVfxEventKeyframe item6 in ActorAnimationTimeline.VfxEvents.Where((ActorVfxEventKeyframe x) => ids.Contains(TimelineKeyId("vfx", x.Id))))
				{
					item6.Time = Math.Max(0f, item6.Time + actorAnimationDelta);
				}
				return;
			}
		}
		foreach (TimelineActorEntity actorWorkspaceEntry in ActorWorkspaceEntries)
		{
			var actorIds = TimelineKeyReference.ForActor(ids, actorWorkspaceEntry.Id, actorWorkspaceEntry.Id == SelectedActorWorkspaceEntry?.Id);
			if (actorWorkspaceEntry.Id == SelectedActorWorkspaceEntry?.Id)
			{
				MoveBoneKeys(ActorAnimationTimeline, actorIds, actorAnimationDelta);
				actorWorkspaceEntry.AnimationTimeline.BoneTracks = ActorAnimationTimeline.BoneTracks.Select(track => track.Clone()).ToList();
				actorWorkspaceEntry.AnimationTimeline.RenderedBoneTakes = ActorAnimationTimeline.RenderedBoneTakes
					.Select(static take => take with { }).ToList();
			}
			else MoveBoneKeys(actorWorkspaceEntry.AnimationTimeline, TimelineKeyReference.ForActor(ids, actorWorkspaceEntry.Id, false), actorAnimationDelta);
			foreach (var key in actorWorkspaceEntry.AnimationTimeline.ParameterKeyframes.Where(k => actorIds.Contains(TimelineKeyId("params", k.Id)))) key.Time = Math.Max(0, key.Time + actorAnimationDelta);
			foreach(var key in actorWorkspaceEntry.AnimationTimeline.RaceKeyframes.Where(k => actorIds.Contains(TimelineKeyId("race", k.Id)))) key.Time=Math.Max(0,key.Time+actorAnimationDelta);
			foreach (ActorRootKeyframe item7 in actorWorkspaceEntry.RootTimeline.Keyframes.Where((ActorRootKeyframe x) => actorIds.Contains(TimelineKeyId("root", x.Id))))
			{
				item7.Time = Math.Max(0f, item7.Time + actorRootDelta);
			}
			foreach (ActorAnimationKeyframe item8 in actorWorkspaceEntry.AnimationTimeline.Keyframes.Where((ActorAnimationKeyframe x) => actorIds.Contains(TimelineKeyId("anim", x.Id))))
			{
				item8.Time = Math.Max(0f, item8.Time + actorAnimationDelta);
			}
			foreach (ActorLipKeyframe item9 in actorWorkspaceEntry.AnimationTimeline.LipKeyframes.Where((ActorLipKeyframe x) => actorIds.Contains(TimelineKeyId("lip", x.Id))))
			{
				item9.Time = Math.Max(0f, item9.Time + actorAnimationDelta);
			}
			foreach (ActorGazeKeyframe item10 in actorWorkspaceEntry.AnimationTimeline.GazeKeyframes.Where((ActorGazeKeyframe x) => actorIds.Contains(TimelineKeyId("gaze", x.Id))))
			{
				item10.Time = Math.Max(0f, item10.Time + actorAnimationDelta);
			}
			foreach (NativeEyeKeyframe item11 in actorWorkspaceEntry.AnimationTimeline.NativeEyeKeyframes.Where(x => actorIds.Contains(TimelineKeyId("native_eye", x.Id))))
			{
				item11.Time = Math.Max(0f, item11.Time + actorAnimationDelta);
			}
			foreach (ActorVfxEventKeyframe item12 in actorWorkspaceEntry.AnimationTimeline.VfxEvents.Where((ActorVfxEventKeyframe x) => actorIds.Contains(TimelineKeyId("vfx", x.Id))))
			{
				item12.Time = Math.Max(0f, item12.Time + actorAnimationDelta);
			}
		}
		RefreshCurrentEditorsFromSelectedWorkspace();
	}

	private void RefreshCurrentEditorsFromSelectedWorkspace()
	{
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			ActorTimeline = CloneActorTimeline(selectedActorWorkspaceEntry.RootTimeline);
			ActorAnimationTimeline = CloneActorAnimationTimeline(selectedActorWorkspaceEntry.AnimationTimeline);
			ActorTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			ActorAnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
		}
	}

	public void UndoTimelineEdit()
	{
		if (timelineUndoStack.Count == 0) return;
		var snapshot = timelineUndoStack[^1];
		if (snapshot is GroupTimeHistory group)
		{
			if (!SwapGroupTimeHistory(group, out var counterpart)) return;
			timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
			timelineRedoStack.Push(counterpart);
			return;
		}
		if (snapshot is BoneTrackHistory paste)
		{
			if (!SwapBoneTrackHistory(paste, out var counterpart)) return;
			timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
			timelineRedoStack.Push(counterpart);
			return;
		}
		if (snapshot is BoneKeyHistory keys)
		{
			if (!RestoreBoneKeyHistory(keys)) return;
			timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
			timelineRedoStack.Push(keys with { Undo = false });
			return;
		}
		if (snapshot is WorldKeyHistory world)
		{
			if (!SwapWorldKeyHistory(world, out var counterpart)) return;
			timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
			timelineRedoStack.Push(counterpart);
			return;
		}
		if (snapshot is ActorTrackPasteHistory actorTracks)
		{
			if (!SwapActorTrackPaste(actorTracks, out var counterpart)) return;
			timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
			timelineRedoStack.Push(counterpart);
			return;
		}
        if (snapshot is PeerAnimationPasteHistory peer)
        {
            if (!SwapPeerAnimationPaste(peer, out var counterpart)) return;
            timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
            timelineRedoStack.Push(counterpart);
            return;
        }
		timelineRedoStack.Push(CaptureEditorCounterpart(snapshot));
		timelineUndoStack.RemoveAt(timelineUndoStack.Count - 1);
		RestoreEditorSnapshot(snapshot);
	}

	public void RedoTimelineEdit()
	{
		if (!timelineRedoStack.TryPeek(out var snapshot)) return;
		if (snapshot is GroupTimeHistory group)
		{
			if (!SwapGroupTimeHistory(group, out var counterpart)) return;
			timelineRedoStack.Pop();
			PushEditorUndoSnapshot(counterpart, clearRedo: false);
			return;
		}
		if (snapshot is BoneTrackHistory paste)
		{
			if (!SwapBoneTrackHistory(paste, out var counterpart)) return;
			timelineRedoStack.Pop();
			PushEditorUndoSnapshot(counterpart, clearRedo: false);
			return;
		}
		if (snapshot is BoneKeyHistory keys)
		{
			if (!RestoreBoneKeyHistory(keys)) return;
			timelineRedoStack.Pop();
			PushEditorUndoSnapshot(keys with { Undo = true }, clearRedo: false);
			return;
		}
		if (snapshot is WorldKeyHistory world)
		{
			if (!SwapWorldKeyHistory(world, out var counterpart)) return;
			timelineRedoStack.Pop();
			PushEditorUndoSnapshot(counterpart, clearRedo: false);
			return;
		}
		if (snapshot is ActorTrackPasteHistory actorTracks)
		{
			if (!SwapActorTrackPaste(actorTracks, out var counterpart)) return;
			timelineRedoStack.Pop();
			PushEditorUndoSnapshot(counterpart, clearRedo: false);
			return;
		}
        if (snapshot is PeerAnimationPasteHistory peer)
        {
            if (!SwapPeerAnimationPaste(peer, out var counterpart)) return;
            timelineRedoStack.Pop();
            PushEditorUndoSnapshot(counterpart, clearRedo: false);
            return;
        }
		timelineRedoStack.Pop();
		PushEditorUndoSnapshot(CaptureEditorCounterpart(snapshot), clearRedo: false);
		RestoreEditorSnapshot(snapshot);
	}

	private EditorUndoSnapshot CaptureEditorCounterpart(EditorUndoSnapshot snapshot) => snapshot switch
	{
		BoneDraftHistory bone => CaptureBoneDraftCounterpart(bone),
		SceneFrameEditorHistory scene => CaptureSceneEditorCounterpart(scene),
		FurnitureGroupHistory furniture => new FurnitureGroupHistory(furniture.Members.Select(CaptureSceneEditorCounterpart).ToArray()),
		SceneTransferHistory transfer => CaptureSceneTransferCounterpart(transfer),
		TimelineEditSnapshot timeline => CreateTimelineEditSnapshot(timeline.Workspace != null, timeline.Workspace?.ActorScope,
			timeline.Workspace?.Kind ?? WorkspaceEditKind.Tracks),
		_ => throw new InvalidOperationException("Unknown editor history type."),
	};

	private void RestoreEditorSnapshot(EditorUndoSnapshot snapshot)
	{
		if (snapshot is BoneDraftHistory bone) RestoreBoneDraftHistory(bone);
		else if (snapshot is SceneFrameEditorHistory scene) RestoreSceneEditorHistory(scene);
		else if (snapshot is FurnitureGroupHistory furniture)
			foreach (var member in furniture.Members) RestoreSceneEditorHistory(member);
		else if (snapshot is SceneTransferHistory transfer) RestoreSceneTransferHistory(transfer);
		else if (snapshot is TimelineEditSnapshot timeline) RestoreTimelineEditSnapshot(timeline);
	}

	public void Dispose()
	{
		LocalMapLayers.Dispose();
		StopAll(resetWorld: true);
		ReleaseNativeVfxRecording();
		ClearWorkspaceEyeTakes();
		timelineUndoStack.Clear(); timelineRedoStack.Clear();
		timelineKeyClipboard.Clear(); timelineKeyClipboard.TrimExcess();motionObservations.Clear();
		if (cameraDriver is IDisposable disposable)
		{
			disposable.Dispose();
		}
		if(actorAnimationDriver is IDisposable animationDisposable)animationDisposable.Dispose();
		actorGazeDriver.Dispose();

		nativeEyeDriver.Dispose();
		cameraDofDriver.Dispose();
		actorVfxDriver.Dispose();
        sceneObjectDriver?.Dispose();
        CancelReferenceAudioLoad();
        referenceAudioOutput.Dispose();
        boneDriver?.Dispose();
		parameterDriver?.Dispose();
		worldDriver?.Dispose();
		if(appearanceDriver!=null){appearanceDriver.ModelRedrawn-=OnAppearanceModelRedrawn;appearanceDriver.Dispose();}
		pendingAppearanceRestores.Clear();pendingGazeRestores.Clear();
		actorSpawnDriver?.Dispose();
	}

	public void Update(float deltaSeconds)
	{
		var measure = BeginRootRecordingFrameMeasure();
		try { UpdateCore(deltaSeconds); }
		finally { EndRootRecordingFrameMeasure(measure); }
	}

	private void UpdateCore(float deltaSeconds)
	{
		bool frameworkGap = deltaSeconds > FrameworkGapThresholdSeconds;
		// Recorder clocks track actual elapsed time. Run one normal sample at
		// the resumed update so a synchronized take does not shorten the gap.
		if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f &&
			(!frameworkGap || IsCameraRecording || IsActorRecording || IsActorWorkspaceRecording ||
			 IsActorAnimationRecording || IsParameterRecording || IsNativeBoneRecording || IsActorPoseRecording || IsSceneVfxRecording))
		{
			actorSpawnDriver?.Update();
            SynchronizeActorSceneBindings(deltaSeconds);
            // The game's pose callback can finish the previous tick between framework updates.
            if (IsActorPoseRecording) UpdateActorPoseRecording(beforeClockAdvance: true);
            UpdateSceneObjects(deltaSeconds);
			UpdateCloneAnimations();
            UpdatePendingVisibility();
			appearanceDriver?.Update();
            UpdateGazeRestores();
			if (!frameworkGap) cameraDriver.UpdateFreeCamera(AllowFreeCamKeyboardInput ? deltaSeconds : 0f);
			if (IsCameraRecording && !cameraRecordUsesDirectorClock)
			{
				UpdateCameraRecording(deltaSeconds);
			}
			if (IsActorRecording)
			{
				UpdateActorRecording(deltaSeconds);
			}
			if (IsActorWorkspaceRecording)
			{
				UpdateActorWorkspaceRecording(deltaSeconds);
			}
			if (IsActorAnimationRecording)
			{
				UpdateActorAnimationRecording(deltaSeconds);
			}
			UpdateNativeVfxRecording();
			UpdateSceneVfxRecording(deltaSeconds);
			// The camera may follow a role whose group runs on an independent clock.
			UpdateGroupPlayback(deltaSeconds);
			if (IsCameraPlaying)
			{
				UpdateCameraPlayback(deltaSeconds);
			}
			if (IsActorPlaying)
			{
				UpdateActorPlayback(deltaSeconds);
			}
			if (IsActorAnimationPlaying)
			{
				UpdateActorAnimationPlayback(deltaSeconds);
			}
			if (IsMultiActorAnimationPlaying)
			{
				UpdateMultiActorAnimationPlayback(deltaSeconds);
			}
			if (IsActorWorkspacePlaying)
			{
				UpdateActorWorkspacePlayback(deltaSeconds);
			}
			// A completed audio load can change this frame's stop or loop boundary.
			PollReferenceAudioLoad();
			bool advancingDirector = IsDirectorPlaying;
			if (advancingDirector)
			{
				// Read the active native action before dispatching the next interval's events.
				ObserveAnimationClocks(deltaSeconds);
				UpdateDirectorPlayback(deltaSeconds);
			}
			if (IsCameraRecording && cameraRecordUsesDirectorClock)
			{
				UpdateCameraRecording(deltaSeconds);
			}
			liveCameraMonitorEditDelay = Math.Max(0f, liveCameraMonitorEditDelay - deltaSeconds);
			if (LiveCameraMonitor && CameraState.SelectedKeyframeId == null && liveCameraMonitorEditDelay <= 0 && !IsCameraRecording && !IsCameraPlaying)
			{
				ReadCurrentCameraToManual();
			}
			if (LiveActorMonitor && !IsActorRecording && !IsActorPlaying && !IsActorWorkspaceRecording && !IsActorWorkspacePlaying)
			{
				ReadCurrentActorToManual();
			}
            UpdateManualAnimationLoops(deltaSeconds);
            UpdateMutedTracks();
            actorAnimationDriver.UpdatePlaybackControls();
            if (!advancingDirector) ObserveAnimationClocks(deltaSeconds);
            UpdateOneShotCompletion();
			actorGazeDriver.Update();
			UpdateDirectWorld(deltaSeconds);
			worldDriver?.Update();
			UpdateParameterRecording(deltaSeconds);
			UpdateNativeBoneRecording(deltaSeconds);
			parameterDriver?.Update();
			PublishBonePreview();
			UpdateActorPoseRecording();
			UpdateReferenceAudio();

		}
	}

	public void StopAll() => StopAll(resetWorld: false);

	private void StopAll(bool resetWorld)
	{
		StopSceneVfxRecording();
		SuppressAppearanceMotionRestore();
		ClearPlaybackPause();ClearGroupPlayback();ClearManualAnimationLoops();
		StopActorPoseRecord();
		CancelNativeBoneRecord();
		CancelNativeBoneRecordConversion();
        oneShots.Clear();oneShotTails=Array.Empty<OneShotTail>();directorCompleted=false;
		if (resetWorld) StopDirectWorld();
		ReleaseBonePreview();
        ReleaseSceneObjectOutput();
		StopParameterRecording();
		StopCameraRecord();
		StopActorRecord();
		StopActorWorkspaceRecord();
		StopActorAnimationRecord();
		StopCameraPlayback();
		StopActorPlayback();
		StopActorAnimationPlayback();
		StopAllActorAnimationPlayback();
		StopActorWorkspacePlayback();
		StopDirectorPlayback(keepWorldPreview: false, resetWorld: resetWorld);
		if(!preserveCameraDuringCleanup)cameraDriver.SetFreeCameraEnabled(enabled: false);
		actorGazeDriver.ResetAll();

		nativeEyeDriver.Reset();
		ReleaseDofOutput();
		actorVfxDriver.Reset();
		parameterDriver?.ResetAll();
	}

	public void StopAllAndResetActorAnimation()
	{
		StopAll();
		ResetPlaybackSpeed();
		EnableExperimentalCameraHooks = false;
		ResetActorAnimationState();
	}

	public void StopForSceneChange()
	{
		restoreSceneObjectsWhenReady = true;
		sceneObjectLayoutReady = false;
		ReleaseNativeVfxRecording();
		CancelFurniturePasteForSceneChange();
		pendingAppearanceRestores.Clear();pendingGazeRestores.Clear();appearanceOwner=null;
		try
		{
			cameraDriver.SetFocusTargetView(false);
			StopAll(resetWorld: true);
		}
		finally
		{
			try
			{
				actorAnimationDriver.ResetAll();
			}
			finally
			{
				actorDriver.ForgetSceneState();
                pendingAppearanceRestores.Clear();pendingGazeRestores.Clear();racePlayback.Clear();appearanceOwner=null;
			}
		}
	}

	public void StopAllAndResetActorState()
	{
		StopAll();
		ResetPlaybackSpeed();
		EnableExperimentalCameraHooks = false;
		ResetActorRootState();
		ResetActorAnimationState();
		RestoreCameraDefaults();
	}

	public void ResetPlaybackSpeed()
	{
		playbackSpeed = 1f;
		CameraPlaybackSpeed = 1f;
		ActorRootPlaybackSpeed = 1f;
		ActorAnimationPlaybackSpeed = 1f;
	}

	public float ToDirectorCameraTime(float timelineTime)
	{
		return Math.Max(0f, timelineTime) / CameraPlaybackScale;
	}

	public float ToDirectorActorRootTime(float timelineTime)
	{
		return Math.Max(0f, timelineTime) / ActorRootPlaybackScale;
	}

	public float ToDirectorActorAnimationTime(float timelineTime)
	{
		return Math.Max(0f, timelineTime) / ActorAnimationPlaybackScale;
	}

	public float ToDirectorTrackTime(string track, float timelineTime)
	{
		if (TrackParameter(track) != null || track == "params") return ToDirectorActorAnimationTime(timelineTime);
		switch (track)
		{
		case "lens":
		case "fov":
		case "dof":
		case "camera":
		case "distance":
			return ToDirectorCameraTime(timelineTime);
		case "root":
			return ToDirectorActorRootTime(timelineTime);
		case "anim":
		case "blend":
		case "race":
		case "gaze":
		case "native_eye":
		case "vfx":
		case ActorBoneLanes.All:
		case ActorBoneLanes.Body:
		case ActorBoneLanes.Face:
		case ActorBoneLanes.Rendered:
		case "lip":
			return ToDirectorActorAnimationTime(timelineTime);
		default:
			return Math.Max(0f, timelineTime);
		}
	}

	private float CameraTimelineTimeFromDirector(float directorTime)
	{
		return Math.Max(0f, directorTime) * CameraPlaybackScale;
	}

	private float CameraTransportTimeFromDirector(float directorTime)
	{
		float time = CameraTimelineTimeFromDirector(directorTime);
		float end = TimelineMath.CameraDuration(CameraTimeline);
		// The displayed last frame can round down when converted back to camera time.
		return time < end && directorTime >= ToDirectorCameraTime(end) ? end : time;
	}

	internal float ActorRootTimelineTimeFromDirector(float directorTime)
	{
		return Math.Max(0f, directorTime) * ActorRootPlaybackScale;
	}

	internal float ActorAnimationTimelineTimeFromDirector(float directorTime)
	{
		return Math.Max(0f, directorTime) * ActorAnimationPlaybackScale;
	}

	// Two adjacent actor keys may project to the same float on the director ruler.
	private float ActorAnimationTimeAtDisplay(float displayTime) =>
		displayTime == directorPlaybackTime && ToDirectorActorAnimationTime(directorActorAnimationPlaybackTime) == displayTime
			? directorActorAnimationPlaybackTime : ActorAnimationTimelineTimeFromDirector(displayTime);

	private bool DirectorOwnsPlaybackClock => IsDirectorPlaying || pausedPlayback?.Director == true || directorCompleted;

	private void SyncDirectorPlaybackClocks(float time, float? actorAnimationTime = null, float? exactRootTime = null, float? exactCameraTime = null)
	{
		float animationTime = actorAnimationTime ?? ActorAnimationTimeAtDisplay(time);
		float cameraTime = exactCameraTime ??
			(time == directorPlaybackTime && ToDirectorCameraTime(directorCameraPlaybackTime) == time
				? directorCameraPlaybackTime : CameraTransportTimeFromDirector(time));
		float rootTime = exactRootTime ??
			(time == directorPlaybackTime && ToDirectorActorRootTime(directorActorRootPlaybackTime) == time
				? directorActorRootPlaybackTime : ActorRootTimelineTimeFromDirector(time));
		directorPlaybackTime = Math.Max(0f, time);
		lastDirectorPlaybackTime = directorPlaybackTime;
		directorCameraPlaybackTime = cameraTime;
		lastDirectorCameraPlaybackTime = directorCameraPlaybackTime;
		directorActorRootPlaybackTime = rootTime;
		lastDirectorActorRootPlaybackTime = directorActorRootPlaybackTime;
		directorActorAnimationPlaybackTime = animationTime;
		lastDirectorActorAnimationPlaybackTime = directorActorAnimationPlaybackTime;
	}

	private static float ClampPlaybackSpeed(float speed)
	{
		return Math.Clamp(speed, 0.05f, 4f);
	}

	public void SetDirectorCurrentTime(float time, bool evaluate) => SetPlaybackCursor(time, evaluate, actorPanel: false);

	internal void SetActorRootKeyCursor(float rootTime) =>
		SetPlaybackCursor(ToDirectorActorRootTime(rootTime), evaluate: false, actorPanel: false, exactRootTime: rootTime);

	internal void SeekActorBoneKey(float actorTime) => SeekActorPoseKey(actorTime, ToDirectorActorAnimationTime(actorTime), followEdit: false);

	private void SeekActorPoseKey(float actorTime, float displayTime, bool followEdit, float? exactRootTime = null)
	{
		if (IsActorRecording || IsActorWorkspaceRecording || !float.IsFinite(actorTime) || actorTime < 0 || !float.IsFinite(displayTime)) return;
		if (SelectedActorWorkspaceEntry is { } actor && (groupActorPlaybacks.ContainsKey(actor.Id) || HasSeparateActorTransport(actor)))
			PreviewActorBoneKey(actor, actorTime, displayTime, followEdit, exactRootTime);
		else
			SetPlaybackCursor(displayTime, evaluate: true, actorPanel: false, boneKeyTime: actorTime,
				keepDraftOf: followEdit ? SelectedActorWorkspaceEntry : null, exactRootTime: exactRootTime);
	}

	private void SetPlaybackCursor(float time, bool evaluate, bool actorPanel, float? boneKeyTime = null, TimelineActorEntity? keepDraftOf = null,
		float? exactRootTime = null, ActorRootKeyframe viewportRootKey = null, float? exactCameraTime = null,
		bool sampleViewportRoot = false)
	{
		if (!float.IsFinite(time)) return;
		viewportRootKeyPreview = null;
		time = Math.Max(0f, time);
		bool scene = !actorPanel || IsDirectorPlaying || pausedPlayback?.Director == true;
		bool camera = scene || SyncCameraWithActorPlayback;
		exactRootTime = viewportRootKey?.Time ?? exactRootTime;
		float rootTime = exactRootTime ?? ActorRootTimelineTimeFromDirector(time);
		float animationTime = boneKeyTime ?? (evaluate ? ActorAnimationTimelineTimeFromDirector(time) : ActorAnimationTimeAtDisplay(time));
		float cameraTime = exactCameraTime ?? CameraTransportTimeFromDirector(time);
		if (evaluate)
		{
			if (directorCompleted) ReleaseDirectorEndHolds();
			directorCompleted = false;
			PausePlayback(freezeAnimations: true, includeCamera: camera);
			PrepareBoneDraftsForSeek(rootTime, animationTime, keepDraftOf);
			previewBoneTracks = scrubbingBoneTracks = true;
		}
		DirectorCurrentTime = time;
		// A passive selection moves the displayed cursor without redirecting running transports.
		bool scopedActors = IsActorPlaying || IsActorWorkspacePlaying || IsActorAnimationPlaying || IsMultiActorAnimationPlaying ||
			pausedPlayback is { Actor: true } or { Workspace: true } or { Animation: true } or { Multi: true };
		if (!scopedActors && !directorCompleted && (evaluate || !DirectorOwnsPlaybackClock))
		{
			// Selecting a key can move the editor clock before the viewport evaluates the seek.
			if (!evaluate && animationTime != directorActorAnimationPlaybackTime)
				poseTimeBeforePassiveCursor ??= directorActorAnimationPlaybackTime;
			SyncDirectorPlaybackClocks(time, animationTime, rootTime, cameraTime);
		}
		if (evaluate) SeekPausedPlaybackClocks(rootTime, animationTime, cameraTime, camera);
		if (camera)
		{
			CameraState.CurrentTime = CameraPreviewTime = ManualCameraKeyTime = cameraTime;
			ResetManualCameraArrivalModeOutsideSelectedKeyframe();
			CameraDofState.CurrentTime = cameraTime;
			CameraLensState.CurrentTime = CameraFovState.CurrentTime = CameraDistanceState.CurrentTime = cameraTime;
			manualCameraDofFrame.Time = cameraTime;
		}
		ActorState.CurrentTime = rootTime;
		ActorPreviewTime = ActorState.CurrentTime;
		ManualActorKeyTime = ActorState.CurrentTime;
		SetActorAnimationEditorTime(animationTime);
		ActorWorkspaceState.CurrentTime = ActorState.CurrentTime;
		if (!evaluate) return;
		TimelineActorEntity viewportRootActor = null;
		if ((viewportRootKey != null || sampleViewportRoot) && SelectedActorWorkspaceEntry is { } actor)
		{
			viewportRootActor = actor;
			viewportRootKeyPreview = (actor.Id, viewportRootKey?.Id, rootTime);
			ActorState.SelectedKeyframeId = viewportRootKey?.Id;
			manualActorFrame = viewportRootKey == null
				? TimelineMath.Sample(ActorTimeline, rootTime)
				: CloneActorFrame(viewportRootKey);
			if (viewportRootKey != null) manualActorFrame.Position += ActorTimeline.AuthoredPositionOffset;
			manualActorFrame.Time = rootTime;
			if (!IsMirrorActorPinned(actor)) actorDriver.TryApply(actor.Binding, CloneActorFrame(manualActorFrame));
		}
		if (scene)
		{
			heldScenePlaybackFrame = null;
			EvaluateSceneObjects(DirectorCurrentTime, recoverEndedVfx: true);
			if (HasSceneEditorPreviewAtCursor && SelectedSceneObject is { } selectedScene)
				ApplySceneEditorPreview(selectedScene, SceneObjectEditorFrame(selectedScene));
			ApplyWorldAtTime(DirectorCurrentTime, takeTimelineEnvironment: true);
			// Depth of field uses the post-effect driver even with native camera motion disabled.
			if (IsUsingExperimentalCameraBackend) ApplyCameraAtTime(cameraTime, rootTime, previewDof: true);
			else ApplyCameraDofAtTime(cameraTime, preview: true);
		}
		else if (camera && CanApplyActorWorkspaceCamera)
		{
			ApplyCameraAtTime(cameraTime, rootTime, previewDof: true);
			workspaceDofPreviewActive |= CameraTimeline.DofKeyframes.Count > 0;
		}
		else if (SyncCameraWithActorPlayback) workspaceDofPreviewActive |= ApplyCameraDofAtTime(cameraTime, preview: true);
		if (pausedPlayback?.Actor == true)
		{
			if ((viewportRootActor == null || !RootPlaybackOwns(viewportRootActor)) &&
				TryGetRootPlaybackTimelines(out var root, out _) && root.Keyframes.Count > 0 && ActorLaneEnabled(rootPlaybackBinding, "root"))
				ApplyActorRootAndMount(rootPlaybackBinding, TimelineMath.Sample(root, actorPlaybackTime));
		}
		else if (pausedPlayback is not { Animation: true } and not { Multi: true })
		{
			if (ActorWorkspaceEntries.Count == 0) PreviewActorAt(rootTime);
			else
			{
				if (!actorPanel) SyncActorWorkspaceDuration(normalizeTracks: false);
				ActorWorkspaceState.CurrentTime = rootTime;
				ApplyActorWorkspaceAtTime(rootTime, viewportRootActor);
			}
		}
		if (actorPanel && ActorWorkspaceEntries.Count > 0 && viewportRootActor == null) ReadCurrentActorToManual();
		bool previousPreview = evaluatingWorkspacePreview;
		evaluatingWorkspacePreview |= actorPanel;
		try { PreviewActorAnimationsAtCursor(animationTime, includeVfx: actorPanel); }
		finally { evaluatingWorkspacePreview = previousPreview; }
		PublishBonePreview();
	}

	private void SetActorAnimationEditorTime(float time)
	{
		ActorAnimationState.CurrentTime = ActorLipState.CurrentTime = ActorGazeState.CurrentTime =
			NativeEyeState.CurrentTime = ActorVfxState.CurrentTime = ManualActorAnimationKeyTime = time;
	}

	public void PlayDirector() => PlayDirector(restartAtEnd: true);

	private void PlayDirector(bool restartAtEnd)
	{
		roomWorldDirectorEdit++;
		StopSceneVfxRecording();
		cameraReleasedForTransport = false;
		if (directorCompleted)
		{
			bool restart = restartAtEnd && Math.Abs(DirectorCurrentTime - directorPlaybackTime) <= .0005f;
			ClearPlaybackPause();
			directorCompleted = false;
			if (restart) SetDirectorCurrentTime(0, false);
		}
        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        CaptureOneShotTails();
        if (ResumePausedPlayback())
        {
            scrubbingBoneTracks = false;
            PublishBonePreview();
            return;
        }
        poseTimeBeforePassiveCursor = null;
        foreach (var actor in GetActorWorkspacePlaybackEntries(null))
        {
            ReleaseActorBoneKeyPreview(actor);
            HandPoseToPlayback(actor, actor.AnimationTimeline);
        }
        ClearCompletedRenderedTakeActors();
        previewBoneTracks = true;
        scrubbingBoneTracks = false;
        sceneObjectDriver?.SetPaused(false);
        oneShots.Clear();
		ClearManualAnimationLoops();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		bool freeBeforeDirector = cameraDriver.IsFreeCameraEnabled || restoreFreeCameraAfterCamera;
		StopActorPlayback(); StopActorAnimationPlayback();
		StopAllActorAnimationPlayback(); StopActorWorkspacePlayback();
		directorOwnsCamera = !IsCameraRecording && HasEnabledCameraPlayback;
		restoreFreeCameraAfterDirector = directorOwnsCamera && freeBeforeDirector;
		if (directorOwnsCamera)
		{
			StopCameraPlayback();
			cameraDriver.SetFreeCameraEnabled(false);
		}
		directorAuthoredEnd = GetDirectorDuration(includeCamera: !IsCameraRecording, out _);
		float directorDuration = Math.Max(directorAuthoredEnd, GetDirectorClipPlaybackEnd());
		roomWorldDirectorDuration = directorDuration;
		if (!restartAtEnd && DirectorCurrentTime > directorDuration)
		{
			IsDirectorPlaying = false;
			StopReferenceAudio();
			return;
		}
		if (directorDuration > 0 || (!IsCameraRecording && (HasCameraMotionOrLens || CameraTimeline.DofKeyframes.Count > 0)) ||
			WorldTimeline.Keyframes.Count > 0 || ActorTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(ActorAnimationTimeline) ||
			ActorWorkspaceEntries.Any(a => a.RootTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(a.AnimationTimeline)))
		{
			EnsureExperimentalCameraForTimelinePlayback();
			SyncActorWorkspaceDuration();
			float startTime = Math.Clamp(DirectorCurrentTime, 0f, directorDuration);
			if (restartAtEnd && directorDuration > 0 && startTime >= directorDuration &&
				!oneShotTails.Any(t => ToDirectorActorAnimationTime(t.Frame.Time) >= directorDuration))
				startTime = 0;
			DirectorCurrentTime = startTime;
			SyncDirectorPlaybackClocks(DirectorCurrentTime);
			IsDirectorPlaying = true;
			ClearCompletedRenderedTakeActors();
			ApplyDirectorAtTime(directorCameraPlaybackTime, directorCameraPlaybackTime, directorActorRootPlaybackTime, directorActorRootPlaybackTime, directorActorAnimationPlaybackTime, directorActorAnimationPlaybackTime, initialTrigger: true);
			PublishBonePreview();
		}
	}

	public void StopDirectorPlayback()
	{
		MarkRenderedTakesCompleted(ActorWorkspaceEntries);
		MarkRenderedTakesCompleted(ActorAnimationTimeline.Binding);
		ReleaseBonePreview();
		StopDirectorPlayback(keepWorldPreview: false);
	}

	private void StopDirectorPlayback(bool keepWorldPreview, bool resetWorld = true,
		IReadOnlyCollection<ActorBinding>? preservedAnimationBindings = null)
	{
		if (IsDirectorPlaying || pausedPlayback?.Director == true)
		{
			foreach (var actor in GetActorWorkspacePlaybackEntries()) ReleaseStoppedActorTransport(actor.Binding);
			if (GetActorAnimationPlaybackBinding() is { } binding) ReleaseStoppedActorTransport(binding);
			if (pausedPlayback is { Director: true } paused) FinishPlaybackStop(paused with { Director = false });
		}
		ReleaseDirectorEndHolds();
		directorCompleted = false;
		bool restoreFree = directorOwnsCamera && restoreFreeCameraAfterDirector;
		directorOwnsCamera = restoreFreeCameraAfterDirector = false;
		StopReferenceAudio();
		ResetLocalActorParameters();
		if (resetWorld)
		{
			ReleaseTimelineWorld();
			ApplyWorldOutput();
		}
		ResetNativeEyePlaybackDrivers();
		IsDirectorPlaying = false;
		ReleaseSceneObjectOutput(keepWorldPreview);
		if (groupActorPlaybacks.Count == 0)
			ResetLocalActorAnimations(preservedAnimationBindings);
		else ResetActorWorkspaceAnimationStates(GetActorWorkspacePlaybackEntries(), preservedAnimationBindings);
		FinishCameraOutput(restoreFree);
		ReleaseLocalPlaybackGaze();

		nativeEyeDriver.Reset();
		ReleaseDofOutput();
		actorVfxDriver.ReleaseLocalEvents();
        ResetRacePlayback();
	}

	public void StartCameraRecord()
	{
		if (PrepareCameraRecording(out var frame))
		{
			cameraRecordUsesDirectorClock = false;
			cameraRecordIncludesLens = true;
			var previousDof = CameraTimeline.DofKeyframes.Select(CloneCameraDofFrame).ToList();
			CameraTimeline = new CameraTimeline { DofKeyframes = previousDof, RouteColor = CameraTimeline.RouteColor };
			CameraState.CurrentTime = 0f;
			CameraState.SelectedKeyframeId = null;
			cameraRecordStartTime = 0f;
			cameraRecordDirectorStartTime = 0f;
			cameraRecordTime = 0f;
			cameraRecordElapsedTime = 0f;
			frame.Time = 0f;
			frame.Id = NewKeyframeId();
			frame.Kind = CameraKeyframeKind.Recorded;
			frame.Interpolation = KeyframeInterpolationMode.Smooth;
			CameraTimeline.Keyframes.Add(frame);
			lastCameraKeyframe = frame;
			lastCameraFovRecordKeyframe = null;
			lastCameraDistanceRecordKeyframe = null;
			RecordCameraLensKeyframe(frame, force: true);
			BeginDofRecording(cameraRecordTime);
			SyncCameraStateDuration();
		}
	}

	public void StartCameraRecordFromDirectorCurrentTime()
	{
		StartCameraRecordFromDirectorCurrentTime(startDirectorPlayback: true, includeLens: true);
	}

	private void StartCameraRecordFromDirectorCurrentTime(bool startDirectorPlayback, bool includeLens,
		IReadOnlyCollection<ActorBinding>? preservedAnimationBindings = null)
	{
		float num = Math.Max(0f, DirectorCurrentTime);
		float num2 = CameraTimelineTimeFromDirector(num);
		if (!PrepareCameraRecording(out var frame)) return;
		SetDirectorCurrentTime(num, evaluate: false);
		if (startDirectorPlayback)
		{
			PlayDirector(restartAtEnd: false);
		}
		else
		{
			StopDirectorPlayback(keepWorldPreview: false, preservedAnimationBindings: preservedAnimationBindings);
		}
		float firstTime = (CameraRecordPreserveDirectorOffset ? num2 : 0f);
		var motion = CameraTimeline.Keyframes;
		bool authoredCut = motion.Exists(key => key.Time == firstTime &&
			(key.Kind == CameraKeyframeKind.Cut || key.Interpolation == KeyframeInterpolationMode.Cut));
		float leftTime = firstTime > 0f ? MathF.BitDecrement(firstTime) : 0f;
		bool keepMotionPrefix = firstTime > 0f && motion.Count > 0;
		var boundary = keepMotionPrefix ? TimelineMath.SampleCameraRecordingBoundary(CameraTimeline, leftTime) : null;
		float fov = TimelineMath.HasFovTrack(CameraTimeline) ? TimelineMath.SampleFov(CameraTimeline, leftTime) : boundary?.Fov ?? frame.Fov;
		float distance = TimelineMath.HasDistanceTrack(CameraTimeline) ? TimelineMath.SampleDistance(CameraTimeline, leftTime) : boundary?.Distance ?? frame.Distance;
		bool fovCut = false, distanceCut = false;
		if (includeLens)
		{
			fovCut = PreserveCameraLensPrefix(CameraTimeline.FovKeyframes, firstTime, authoredCut, leftTime, fov, distance);
			distanceCut = PreserveCameraLensPrefix(CameraTimeline.DistanceKeyframes, firstTime, authoredCut, leftTime, fov, distance);
			CameraTimeline.LensKeyframes.RemoveAll(x => x.Time >= firstTime);
		}
		int firstRemoved = motion.FindIndex(key => key.Time >= firstTime);
		if (firstRemoved >= 0)
		{
			TimelineMath.PreserveCameraPrefixTangent(CameraTimeline, firstRemoved);
			motion.RemoveRange(firstRemoved, motion.Count - firstRemoved);
		}
		if (boundary != null && (motion.Count == 0 || motion[^1].Time < leftTime))
		{
			boundary.Id = NewKeyframeId();
			motion.Add(boundary);
		}
		CameraState.CurrentTime = firstTime;
		CameraState.SelectedKeyframeId = null;
		CameraPreviewTime = firstTime;
		ManualCameraKeyTime = firstTime;
		cameraRecordStartTime = firstTime;
		cameraRecordDirectorStartTime = num;
		cameraRecordTime = firstTime;
		cameraRecordElapsedTime = 0f;
		cameraRecordUsesDirectorClock = true;
		cameraRecordIncludesLens = includeLens;
		frame.Time = firstTime;
		frame.Id = NewKeyframeId();
		frame.Kind = CameraKeyframeKind.Recorded;
		frame.Interpolation = authoredCut || keepMotionPrefix ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Curve;
		CameraTimeline.Keyframes.Add(frame);
		lastCameraKeyframe = frame;
		lastCameraFovRecordKeyframe = null;
		lastCameraDistanceRecordKeyframe = null;
		if (cameraRecordIncludesLens)
		{
			RecordCameraLensKeyframe(frame, force: true, fovCut, distanceCut);
		}
		ReleaseDofOutput();
		BeginDofRecording(cameraRecordTime);
		SyncCameraStateDuration();
	}

	private bool PreserveCameraLensPrefix(List<CameraLensKeyframe> track, float start, bool motionCut,
		float leftTime, float fov, float distance)
	{
		bool hasOldLens = track.Count > 0 || CameraTimeline.LensKeyframes.Count > 0 || CameraTimeline.Keyframes.Count > 0;
		bool cut = track.Count > 0
			? track.Exists(key => key.Time == start && key.Interpolation == KeyframeInterpolationMode.Cut)
			: CameraTimeline.LensKeyframes.Count > 0
				? CameraTimeline.LensKeyframes.Exists(key => key.Time == start && key.Interpolation == KeyframeInterpolationMode.Cut)
				: motionCut;
		if (start > 0 && track.Count == 0)
		{
			if (CameraTimeline.LensKeyframes.Count > 0)
				track.AddRange(CameraTimeline.LensKeyframes.Select(CloneCameraLensFrame));
			else
				track.AddRange(CameraTimeline.Keyframes.Select(key => new CameraLensKeyframe
				{
					Id = NewKeyframeId(), Time = key.Time, Fov = key.Fov, Distance = key.Distance,
					Interpolation = key.Kind == CameraKeyframeKind.Cut ? KeyframeInterpolationMode.Cut : key.Interpolation
				}));
		}
		track.RemoveAll(key => key.Time >= start);
		bool keepPrefix = start > 0f && hasOldLens;
		if (keepPrefix && (track.Count == 0 || track[^1].Time < leftTime))
		{
			track.Add(new CameraLensKeyframe
			{
				Id = NewKeyframeId(), Time = leftTime, Fov = fov, Distance = distance
			});
		}
		return cut || keepPrefix;
	}

	private bool PrepareCameraRecording(out CameraKeyframe frame)
	{
		CameraRecordingStartFailed = !TryReadCameraRecordingFrame(out frame);
		if (CameraRecordingStartFailed) return false;
		StopCameraRecord();
		CameraRecordingMissedFrames = 0;
		CameraRecordingFrameworkGaps = 0;
		CameraRecordingLongestFrameworkGap = 0f;
		CameraRecordingFinalReadFailed = false;
		if (directorOwnsCamera) FinishDirectorCameraOutput();
		else StopCameraPlayback();
		IsCameraRecording = true;
		if (pausedPlayback is { Camera: true } suspended)
			pausedPlayback = suspended with { Camera = false };
		return true;
	}

	public void StopCameraRecord() => StopCameraRecord(sampleFinal: true);

	private void StopCameraRecord(bool sampleFinal)
	{
		if (IsCameraRecording)
		{
			if (sampleFinal) CaptureFinalCameraRecordingFrame();
			if (sampleFinal) CaptureDofRecording(cameraRecordTime);
			CommitDofRecording();
			IsCameraRecording = false;
			rootOwnsCameraRecording = workspaceOwnsCameraRecording = false;
			cameraRecordUsesDirectorClock = false;
			cameraRecordIncludesLens = true;
			cameraRecordStartTime = 0f;
			cameraRecordDirectorStartTime = 0f;
			cameraRecordElapsedTime = 0f;
			CameraTimeline.Duration = TimelineMath.CameraDuration(CameraTimeline);
			SyncCameraStateDuration();
		}
	}

	private bool TryReadCameraRecordingFrame(out CameraKeyframe frame)
	{
		if (!cameraDriver.TryRead(out frame)) return false;
		float aim = Vector3.DistanceSquared(frame.Position, frame.LookAt);
		return ActorRootKeyframe.IsFinitePosition(frame.Position) && ActorRootKeyframe.IsFinitePosition(frame.LookAt) &&
			float.IsFinite(aim) && aim > 1e-8f && float.IsFinite(frame.HorizontalRotation) && float.IsFinite(frame.VerticalRotation) &&
			float.IsFinite(frame.Roll) &&
			float.IsFinite(frame.Fov) && frame.Fov > 0 && float.IsFinite(frame.Distance) && frame.Distance > 0;
	}

	private void CaptureFinalCameraRecordingFrame()
	{
		CameraRecordingFinalReadFailed = !TryReadCameraRecordingFrame(out var frame);
		if (CameraRecordingFinalReadFailed) return;
		var last = lastCameraKeyframe;
		if (last == null || last.Time < cameraRecordTime)
		{
			AppendRecordedCameraSample(frame);
			return;
		}
		var keys = CameraTimeline.Keyframes;
		if (last.Time != cameraRecordTime || keys.Count == 0 || !ReferenceEquals(keys[^1], last)) return;

		frame.Time = last.Time;
		frame.Id = last.Id;
		frame.Kind = last.Kind;
		frame.Interpolation = last.Interpolation;
		keys[^1] = lastCameraKeyframe = frame;
		if (!cameraRecordIncludesLens) return;
		var fov = CameraTimeline.FovKeyframes;
		if (fov.Count > 0 && fov[^1].Time == frame.Time) fov[^1].Fov = frame.Fov;
		var distance = CameraTimeline.DistanceKeyframes;
		if (distance.Count > 0 && distance[^1].Time == frame.Time) distance[^1].Distance = frame.Distance;
	}

	public void SaveCamera()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(CameraPath) ?? ".");
		TimelineIo.NormalizeCamera(CameraTimeline);
		TimelineIo.SaveCamera(CameraPath, AuthoredCameraClone(CameraTimeline));
	}

	public void SaveSceneProject()
	{
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		SceneProjectFile sceneProjectFile = BuildSceneProject();
		TimelineIo.SaveSceneProject(SceneProjectPath, sceneProjectFile, ValidateSceneRenderedTakes);
		SceneProjectStatusCn = $"工程已保存：相机轨道 + {sceneProjectFile.Actors.Count} 位演员。演员动作按列表 1..{sceneProjectFile.Actors.Count} 固定编号。";
		SceneProjectStatusEn = $"Project saved: camera tracks and {sceneProjectFile.Actors.Count} actor slots. Actor data is fixed to list slots 1..{sceneProjectFile.Actors.Count}.";
	}

	public SceneProjectImportResult LoadSceneProject() => LoadSceneProject(SceneProjectPath, SceneProjectSections.All);

	public SceneProjectImportResult LoadSceneProject(string path, SceneProjectSections sections)
	{
		if (sections == SceneProjectSections.None || (sections & ~SceneProjectSections.All) != 0)
			throw new ArgumentOutOfRangeException(nameof(sections));
		SceneProjectFile project = TimelineIo.LoadSceneProject(path);
		if (sections.HasFlag(SceneProjectSections.Actors)) ValidateSceneRenderedTakes(project);
		var groups = sections == SceneProjectSections.All ? ReadSceneKeyGroups(project) : [];
		if (sections == SceneProjectSections.All) StopAll(resetWorld: true);
		else
		{
			StopTimelineForEdit(resetWorld: sections.HasFlag(SceneProjectSections.World));
			sceneObjectDriver?.SetPaused(false);
		}
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		SceneProjectImportResult sceneProjectImportResult = ApplySceneProject(project, path, sections, groups);
		LastSceneProjectImportResult = sceneProjectImportResult;
		if (sections == SceneProjectSections.All)
		{
			timelineUndoStack.Clear();
			timelineRedoStack.Clear();
			SceneProjectPath = path;
		}
		string value = ((sceneProjectImportResult.MissingActorSlots.Count == 0) ? "无" : string.Join(", ", sceneProjectImportResult.MissingActorSlots));
		string value2 = ((sceneProjectImportResult.MissingActorSlots.Count == 0) ? "none" : string.Join(", ", sceneProjectImportResult.MissingActorSlots));
		SceneProjectStatusCn = $"工程已导入：按列表顺序写入 {sceneProjectImportResult.ImportedActorCount}/{sceneProjectImportResult.ProjectActorCount} 位演员；缺少槽位：{value}；相机跟随重绑：{sceneProjectImportResult.RemappedCameraActorLinks}；新建虚拟角色 {sceneProjectImportResult.CreatedVirtualActors}；外观未恢复槽位 {string.Join(", ",sceneProjectImportResult.FailedAppearanceSlots)}。";
		SceneProjectStatusEn = $"Project imported by actor-list order: {sceneProjectImportResult.ImportedActorCount}/{sceneProjectImportResult.ProjectActorCount} actor slots; missing slots: {value2}; camera follow links remapped: {sceneProjectImportResult.RemappedCameraActorLinks}; created virtual actors: {sceneProjectImportResult.CreatedVirtualActors}; appearance not restored: {string.Join(", ",sceneProjectImportResult.FailedAppearanceSlots)}.";
		return sceneProjectImportResult;
	}

	public void LoadCamera()
	{
		CameraTimeline = TimelineIo.LoadCamera(CameraPath);
		SyncCameraStateDuration();
		if (CameraTimeline.Keyframes.Count > 0)
		{
			List<CameraKeyframe> keyframes = CameraTimeline.Keyframes;
			ManualCameraKeyTime = keyframes[keyframes.Count - 1].Time;
			List<CameraKeyframe> keyframes2 = CameraTimeline.Keyframes;
			manualCameraFrame = CloneCameraFrame(keyframes2[keyframes2.Count - 1]);
			SelectCameraKeyframe(CameraTimeline.Keyframes.Count - 1, preview: false);
		}
		if (CameraTimeline.DofKeyframes.Count > 0)
		{
			SelectCameraDofKeyframe(CameraTimeline.DofKeyframes.Count - 1, preview: false);
		}
	}

	public void PlayCamera()
	{
		cameraReleasedForTransport = false;
		if (IsDirectorPlaying) StopDirectorPlayback();
		StopCameraRecord();
		bool restoreFreeCamera = cameraDriver.IsFreeCameraEnabled;
		if (HasEnabledCameraPlayback)
		{
			EnsureExperimentalCameraForTimelinePlayback();
			cameraDriver.SetFreeCameraEnabled(enabled: false);
		}
		float duration = TimelineMath.CameraDuration(CameraTimeline);
		if (duration <= 0f)
		{
			if (restoreFreeCamera) cameraDriver.SetFreeCameraEnabled(true);
			return;
		}
		restoreFreeCameraAfterCamera = restoreFreeCamera && HasEnabledCameraPlayback;
		cameraPlaybackTime = Math.Clamp(CameraState.CurrentTime, 0f, duration);
		CameraState.CurrentTime = cameraPlaybackTime;
		CameraPreviewTime = cameraPlaybackTime;
		cameraPlaybackOwnsOutput = false;
		IsCameraPlaying = true;
		if (!ApplyCameraAtTime(cameraPlaybackTime) && HasCameraMotionOrLens)
			StopCameraPlayback();
	}

	public void StopCameraPlayback()
	{
		bool restoreFree = restoreFreeCameraAfterCamera;
		restoreFreeCameraAfterCamera = false;
		if (pausedPlayback is { Camera: true } paused) FinishPlaybackStop(paused with { Camera = false });
		IsCameraPlaying = false;
		cameraPlaybackOwnsOutput = false;
		FinishCameraOutput(restoreFree);
		ReleaseDofOutput();
	}

	public bool ReadCurrentCameraToManual()
	{
		if (!cameraDriver.TryRead(out CameraKeyframe frame))
		{
			return false;
		}
		CameraKeyframeKind kind = manualCameraFrame.Kind;
		KeyframeInterpolationMode interpolation = manualCameraFrame.Interpolation;
		frame.Time = ManualCameraKeyTime;
		frame.ArcOffsetHorizontal = manualCameraFrame.ArcOffsetHorizontal;
		frame.ArcOffsetVertical = manualCameraFrame.ArcOffsetVertical;
		frame.Kind = kind;
		frame.Interpolation = interpolation;
		// The camera backend reports a world-space pose, without timeline metadata.
		// Retain the shot's actor link when reading/overwriting a following key,
		// and rebase it at this time so the already visible offset is not added twice.
		if (manualCameraFrame.FollowActorRoot && manualCameraFrame.FollowActorBinding != null)
		{
			frame.FollowActorRoot = true;
			frame.FollowActorBinding = CloneBinding(manualCameraFrame.FollowActorBinding);
			frame.FollowRootPosition = TryGetFollowActorRoot(frame.FollowActorBinding, ActorRootTimeForCameraTimelineTime(frame.Time), out var rootPosition)
				? rootPosition : manualCameraFrame.FollowRootPosition;
		}
		manualCameraFrame = frame;
		return true;
	}

	public void PauseLiveCameraMonitorForManualEdit()
	{
		// Keep the user's live-monitor setting enabled during direct edits.
		liveCameraMonitorEditDelay = 0.25f;
	}

	public void SetCameraFreeCamEnabled(bool enabled)
	{
		if (!enabled)
		{
			ReleaseCameraControl();
			return;
		}
		cameraDriver.SetFocusTargetView(false);
		StopCameraPlayback();
		if (cameraDriver is SwitchingCameraDriver && !IsUsingExperimentalCameraBackend)
			EnableExperimentalCameraHooks = true;
		cameraDriver.SetFreeCameraEnabled(true);
	}

	public void ReleaseCameraControl()
	{
		cameraReleasedForTransport = CameraTransportActive;
		restoreFreeCameraAfterCamera = restoreFreeCameraAfterDirector = false;
		cameraPlaybackOwnsOutput = rootPlaybackOwnsCamera = directorOwnsCamera = workspaceOwnsCamera = false;
		IsCameraPlaying = false;
		if (pausedPlayback is { Camera: true } paused) FinishPlaybackStop(paused with { Camera = false });
		try { cameraDriver.SetFocusTargetView(false); }
		finally
		{
			try { cameraDriver.StopPlayback(); }
			finally
			{
				dofPreviewActive = false;
				cameraDofDriver.Reset();
			}
		}
	}

	public bool ApplyManualCamera()
	{
		CameraKeyframe cameraKeyframe = CloneCameraFrame(manualCameraFrame);
		cameraKeyframe.Time = ManualCameraKeyTime;
		ApplyActorRootFollow(cameraKeyframe, null);
		if (cameraDriver is SwitchingCameraDriver && !IsUsingExperimentalCameraBackend)
			EnableExperimentalCameraHooks = true;
		if (!cameraDriver.TrySetManualFrame(cameraKeyframe)) return false;
		manualCameraFrame = CloneCameraFrame(cameraKeyframe);
		return true;
	}

	public bool RestoreCameraDefaults()
	{
		cameraDriver.SetFocusTargetView(false);
		if (IsDirectorPlaying) StopDirectorPlayback();
		StopCameraPlayback();
		cameraDriver.SetFreeCameraEnabled(false);
		ReleaseCameraOutput();
		EnableExperimentalCameraHooks = false;
		bool restored = cameraDriver.TryRestoreDefaults();
		liveCameraMonitorEditDelay = 0f;
		LiveCameraMonitor = true;
		return ReadCurrentCameraToManual() && restored;
	}


	public void AddManualCameraKeyframe()
	{
		CameraKeyframe cameraKeyframe = CloneCameraFrame(manualCameraFrame);
		cameraKeyframe.TrimmedIncomingCurve = null;
		cameraKeyframe.IncomingTangents = null;
		cameraKeyframe.IncomingOrbit = null;
		cameraKeyframe.Time = EnsureUniqueCameraTime(Math.Max(0f, ManualCameraKeyTime));
		cameraKeyframe.Id = NewKeyframeId();
		cameraKeyframe.Interpolation = CameraInterpolationFromKind(cameraKeyframe.Kind);
		CameraTimeline.Keyframes.Add(cameraKeyframe);
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe.Id, CameraState.PreviewOnSelect);
	}

	public void OverwriteManualCameraKeyframe(int index)
	{
		CameraKeyframe cameraKeyframe = CloneCameraFrame(manualCameraFrame);
		cameraKeyframe.TrimmedIncomingCurve = null;
		cameraKeyframe.IncomingTangents = null;
		cameraKeyframe.IncomingOrbit = null;
		cameraKeyframe.Time = Math.Max(0f, ManualCameraKeyTime);
		if (index >= 0 && index < CameraTimeline.Keyframes.Count)
		{
			cameraKeyframe.Id = CameraTimeline.Keyframes[index].Id;
			CameraTimeline.Keyframes[index] = cameraKeyframe;
		}
		else
		{
			cameraKeyframe.Id = NewKeyframeId();
			CameraTimeline.Keyframes.Add(cameraKeyframe);
		}
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe.Id, CameraState.PreviewOnSelect);
	}

	public void OverwriteManualCameraKeyframeAtTime()
	{
		CameraKeyframe frame = CloneCameraFrame(manualCameraFrame);
		frame.TrimmedIncomingCurve = null;
		frame.IncomingTangents = null;
		frame.IncomingOrbit = null;
		frame.Time = Math.Max(0f, ManualCameraKeyTime);
		OverwriteCameraKeyAtTime(CameraTimeline.Keyframes, frame);
		SortCameraTimeline();
		SelectCameraKeyframeById(frame.Id, CameraState.PreviewOnSelect);
	}

	public void LoadCameraKeyframeToManual(int index)
	{
		if (index >= 0 && index < CameraTimeline.Keyframes.Count)
		{
			manualCameraFrame = CloneCameraFrame(CameraTimeline.Keyframes[index]);
			ShowCameraKeyTime(manualCameraFrame.Time);
		}
	}

	private void ShowCameraKeyTime(float time)
	{
		CameraState.CurrentTime = CameraPreviewTime = ManualCameraKeyTime = time;
		CameraLensState.CurrentTime = CameraFovState.CurrentTime = CameraDistanceState.CurrentTime = time;
		CameraDofState.CurrentTime = manualCameraDofFrame.Time = time;
		DirectorCurrentTime = ToDirectorCameraTime(time);
		if (!DirectorOwnsPlaybackClock) SyncDirectorPlaybackClocks(DirectorCurrentTime, exactCameraTime: time);
	}

	private static void OverwriteCameraKeyAtTime<T>(List<T> keys, T frame) where T : ITimedKeyframe
	{
		int target = FindClosestTimedKey(keys, frame.Time);
		if (target < 0)
		{
			frame.Id = NewKeyframeId();
			keys.Add(frame);
			return;
		}
		frame.Id = keys[target].Id;
		frame.Time = keys[target].Time;
		keys[target] = frame;
	}

	private static int FindClosestTimedKey<T>(List<T> keys, float time) where T : ITimedKeyframe
	{
		int target = -1;
		float closest = .0005f;
		for (int index = 0; index < keys.Count; index++)
		{
			float distance = MathF.Abs(keys[index].Time - time);
			if (distance >= closest) continue;
			closest = distance;
			target = index;
			if (distance == 0) break;
		}
		return target;
	}

	public void DeleteCameraKeyframe(int index)
	{
		if (index >= 0 && index < CameraTimeline.Keyframes.Count)
		{
			ForgetGroupMember("camera", CameraTimeline.Keyframes[index].Id);
			CameraTimeline.Keyframes.RemoveAt(index);
			CameraTimeline.Duration = TimelineMath.CameraDuration(CameraTimeline);
			SyncCameraStateDuration();
		}
	}

	public void DeleteCameraKeyframes(IEnumerable<int> indexes)
	{
		foreach (int item in from x in indexes.Distinct()
			orderby x descending
			select x)
		{
			if (item >= 0 && item < CameraTimeline.Keyframes.Count)
			{
				ForgetGroupMember("camera", CameraTimeline.Keyframes[item].Id);
				CameraTimeline.Keyframes.RemoveAt(item);
			}
		}
		CameraTimeline.Duration = TimelineMath.CameraDuration(CameraTimeline);
		SyncCameraStateDuration();
	}

	public void ClearCameraTimeline()
	{
		bool previous=preserveCameraDuringCleanup;preserveCameraDuringCleanup=true;
		try
		{
		StopCameraPlayback();
		CameraTimeline = new CameraTimeline { RouteColor = CameraTimeline.RouteColor };
		CameraState.CurrentTime = 0f;
		CameraState.Duration = 0f;
		CameraState.SelectedKeyframeId = null;
		CameraLensState.SelectedKeyframeId = null;
		CameraFovState.SelectedKeyframeId = null;
		CameraDistanceState.SelectedKeyframeId = null;
		CameraDofState.SelectedKeyframeId = null;
		CameraDofState.CurrentTime = 0f;
		CameraDofState.Duration = 0f;
		ReleaseDofOutput();
		CameraPreviewTime = 0f;
		}
		finally{preserveCameraDuringCleanup=previous;}
	}

	public void ClearCameraFovDistanceTrack()
	{
		CameraTimeline.LensKeyframes.Clear();
		CameraTimeline.FovKeyframes.Clear();
		CameraTimeline.DistanceKeyframes.Clear();
		CameraLensState.CurrentTime = 0f;
		CameraLensState.Duration = 0f;
		CameraLensState.SelectedKeyframeId = null;
		CameraFovState.CurrentTime = 0f;
		CameraFovState.Duration = 0f;
		CameraFovState.SelectedKeyframeId = null;
		CameraDistanceState.CurrentTime = 0f;
		CameraDistanceState.Duration = 0f;
		CameraDistanceState.SelectedKeyframeId = null;
		SyncCameraStateDuration();
	}

	public void AddCameraLensKeyframeAtCurrentTime()
	{
		bool cameraLensKeyframesSyncPosition = CameraLensKeyframesSyncPosition;
		CameraLensKeyframesSyncPosition = false;
		try
		{
			AddCameraFovKeyframeAtCurrentTime();
			AddCameraDistanceKeyframeAtCurrentTime();
		}
		finally
		{
			CameraLensKeyframesSyncPosition = cameraLensKeyframesSyncPosition;
		}
		if (cameraLensKeyframesSyncPosition)
		{
			OverwriteManualCameraKeyframeAtTime();
		}
	}

	public void AddCameraFovKeyframeAtCurrentTime()
	{
		if (CameraLensKeyframesSyncPosition)
		{
			AddCameraLensKeyframeAtCurrentTime();
			return;
		}
		ManualCameraKeyTime = CameraState.CurrentTime;
		CameraLensKeyframe cameraLensKeyframe = CreateManualCameraLensKeyframe(EnsureUniqueCameraFovTime(Math.Max(0f, ManualCameraKeyTime)));
		CameraTimeline.FovKeyframes.Add(cameraLensKeyframe);
		SortCameraTimeline();
		SelectCameraFovKeyframeById(cameraLensKeyframe.Id, CameraFovState.PreviewOnSelect);
	}

	public void AddCameraDistanceKeyframeAtCurrentTime()
	{
		if (CameraLensKeyframesSyncPosition)
		{
			AddCameraLensKeyframeAtCurrentTime();
			return;
		}
		ManualCameraKeyTime = CameraState.CurrentTime;
		CameraLensKeyframe cameraLensKeyframe = CreateManualCameraLensKeyframe(EnsureUniqueCameraDistanceTime(Math.Max(0f, ManualCameraKeyTime)));
		CameraTimeline.DistanceKeyframes.Add(cameraLensKeyframe);
		SortCameraTimeline();
		SelectCameraDistanceKeyframeById(cameraLensKeyframe.Id, CameraDistanceState.PreviewOnSelect);
	}

	public void OverwriteCameraLensKeyframeAtCurrentTime()
	{
		OverwriteCameraFovKeyframeAtCurrentTime();
		OverwriteCameraDistanceKeyframeAtCurrentTime();
	}

	public void OverwriteCameraFovKeyframeAtCurrentTime()
	{
		ManualCameraKeyTime = CameraState.CurrentTime;
		CameraLensKeyframe frame = CreateManualCameraLensKeyframe(Math.Max(0f, ManualCameraKeyTime));
		OverwriteCameraKeyAtTime(CameraTimeline.FovKeyframes, frame);
		SortCameraTimeline();
		SelectCameraFovKeyframeById(frame.Id, CameraFovState.PreviewOnSelect);
		if (CameraLensKeyframesSyncPosition)
		{
			OverwriteManualCameraKeyframeAtTime();
		}
	}

	public void OverwriteCameraDistanceKeyframeAtCurrentTime()
	{
		ManualCameraKeyTime = CameraState.CurrentTime;
		CameraLensKeyframe frame = CreateManualCameraLensKeyframe(Math.Max(0f, ManualCameraKeyTime));
		OverwriteCameraKeyAtTime(CameraTimeline.DistanceKeyframes, frame);
		SortCameraTimeline();
		SelectCameraDistanceKeyframeById(frame.Id, CameraDistanceState.PreviewOnSelect);
		if (CameraLensKeyframesSyncPosition)
		{
			OverwriteManualCameraKeyframeAtTime();
		}
	}

	public void DeleteSelectedCameraLensKeyframe()
	{
		DeleteSelectedCameraFovKeyframe();
		DeleteSelectedCameraDistanceKeyframe();
	}

	public void DeleteSelectedCameraFovKeyframe()
	{
		string id = CameraFovState.SelectedKeyframeId;
		int num = (string.IsNullOrEmpty(id) ? (-1) : CameraTimeline.FovKeyframes.FindIndex((CameraLensKeyframe x) => x.Id == id));
		if (num >= 0)
		{
			ForgetGroupMember("fov", CameraTimeline.FovKeyframes[num].Id);
			CameraTimeline.FovKeyframes.RemoveAt(num);
			CameraFovState.SelectedKeyframeId = null;
			SyncCameraStateDuration();
		}
	}

	public void DeleteSelectedCameraDistanceKeyframe()
	{
		string id = CameraDistanceState.SelectedKeyframeId;
		int num = (string.IsNullOrEmpty(id) ? (-1) : CameraTimeline.DistanceKeyframes.FindIndex((CameraLensKeyframe x) => x.Id == id));
		if (num >= 0)
		{
			ForgetGroupMember("distance", CameraTimeline.DistanceKeyframes[num].Id);
			CameraTimeline.DistanceKeyframes.RemoveAt(num);
			CameraDistanceState.SelectedKeyframeId = null;
			SyncCameraStateDuration();
		}
	}

	public void SelectCameraLensKeyframe(int index, bool preview)
	{
		SelectCameraFovKeyframe(index, preview);
		SelectCameraDistanceKeyframe(index, preview);
	}

	public void SelectCameraFovKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < CameraTimeline.FovKeyframes.Count)
		{
			CameraLensKeyframe cameraLensKeyframe = CameraTimeline.FovKeyframes[index];
			CameraFovState.SelectedKeyframeId = cameraLensKeyframe.Id;
			manualCameraFrame.Fov = cameraLensKeyframe.Fov;
			ShowCameraKeyTime(cameraLensKeyframe.Time);
			if (preview)
			{
				ApplyCameraAtTime(cameraLensKeyframe.Time);
			}
		}
	}

	public void SelectCameraDistanceKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < CameraTimeline.DistanceKeyframes.Count)
		{
			CameraLensKeyframe cameraLensKeyframe = CameraTimeline.DistanceKeyframes[index];
			CameraDistanceState.SelectedKeyframeId = cameraLensKeyframe.Id;
			manualCameraFrame.Distance = cameraLensKeyframe.Distance;
			ShowCameraKeyTime(cameraLensKeyframe.Time);
			if (preview)
			{
				ApplyCameraAtTime(cameraLensKeyframe.Time);
			}
		}
	}

	public bool PreviewCameraAt(float time)
	{
		CameraPreviewTime = Math.Max(0f, time);
		CameraState.CurrentTime = CameraPreviewTime;
		if (!CameraTransportReleased) EnsureExperimentalCameraForTimelinePlayback();
		return ApplyCameraAtTime(CameraPreviewTime, previewDof: true);
	}

	public void SetCameraCurrentTime(float time, bool evaluate)
	{
		time = Math.Max(0f, time);
		SetPlaybackCursor(ToDirectorCameraTime(time), evaluate: false, actorPanel: false, exactCameraTime: time);
		if (evaluate) PreviewCameraAt(CameraState.CurrentTime);
	}

	public void AddCameraKeyframeAtCurrentTime()
	{
		ManualCameraKeyTime = CameraState.CurrentTime;
		if (LiveCameraMonitor)
		{
			ReadCurrentCameraToManual();
		}
		AddManualCameraKeyframe();
		if (CameraLensKeyframesSyncPosition)
		{
			AddCameraLensKeyframeAtCurrentTime();
		}
	}

	public void OverwriteCameraKeyframeAtCurrentTime()
	{
		ManualCameraKeyTime = CameraState.CurrentTime;
		if (LiveCameraMonitor)
		{
			ReadCurrentCameraToManual();
		}
		OverwriteManualCameraKeyframeAtTime();
	}

	public void AddCameraMotionPreset(CameraMotionPreset preset, float duration, float distance, float orbitDegrees)
	{
		if (preset == CameraMotionPreset.FixedCut)
		{
			AddFixedCameraCutPreset(duration);
			return;
		}
		duration = Math.Clamp(duration, 0.1f, 120f);
		distance = Math.Clamp(MathF.Abs(distance), 0.01f, 200f);
		orbitDegrees = Math.Clamp(MathF.Abs(orbitDegrees), 1f, 359f);
		float startTime = CameraTimelineTimeFromDirector(DirectorCurrentTime);
		float endTime = startTime + duration * CameraPlaybackScale;
		CameraKeyframe cameraKeyframe = CloneCameraFrame(manualCameraFrame);
		cameraKeyframe.Time = startTime;
		cameraKeyframe.TrimmedIncomingCurve = null;
		cameraKeyframe.IncomingTangents = null;
		cameraKeyframe.IncomingOrbit = null;
		Vector3 position = default;
		ActorBinding cameraPresetFollowBinding = GetCameraPresetFollowBinding();
		bool flag = CameraPresetsFollowActorRoot && cameraPresetFollowBinding != null && TryGetFollowActorRoot(cameraPresetFollowBinding, ActorRootTimeForCameraTimelineTime(startTime), out position);
		if (flag)
		{
			cameraKeyframe.LookAt = position;
			UpdateCameraAnglesFromLookAt(cameraKeyframe);
		}
		if (preset == CameraMotionPreset.HandheldBreathing)
		{
			AddHandheldCameraMotionPreset(cameraKeyframe, flag ? cameraPresetFollowBinding : null, position, startTime, endTime, distance);
			return;
		}
		int num = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - startTime) < 0.0005f);
		if (num >= 0)
		{
			CameraKeyframe cameraKeyframe2 = CameraTimeline.Keyframes[num];
			cameraKeyframe.Id = cameraKeyframe2.Id;
			cameraKeyframe.Kind = cameraKeyframe2.Kind;
			cameraKeyframe.Interpolation = cameraKeyframe2.Interpolation;
		}
		else
		{
			cameraKeyframe.Id = NewKeyframeId();
			cameraKeyframe.Kind = CameraKeyframeKind.Smooth;
			cameraKeyframe.Interpolation = KeyframeInterpolationMode.Smooth;
		}
		if (flag)
		{
			AddActorFollowingCameraMotionPreset(preset, cameraKeyframe, cameraPresetFollowBinding, position, startTime, endTime, distance, orbitDegrees);
			return;
		}
		cameraKeyframe.FollowActorRoot = false;
		cameraKeyframe.FollowActorBinding = null;
		cameraKeyframe.FollowRootPosition = default;
		CameraKeyframe cameraKeyframe3 = CloneCameraFrame(cameraKeyframe);
		cameraKeyframe3.Id = NewKeyframeId();
		cameraKeyframe3.Time = endTime;
		cameraKeyframe3.Kind = CameraKeyframeKind.Smooth;
		cameraKeyframe3.Interpolation = KeyframeInterpolationMode.Smooth;
		Vector3 vector = cameraKeyframe3.LookAt - cameraKeyframe3.Position;
		float num2 = vector.Length();
		Vector3 vector2 = ((num2 > 0.0001f) ? (vector / num2) : Vector3.UnitZ);
		Vector3 value = Vector3.Cross(vector2, Vector3.UnitY);
		value = ((!(value.LengthSquared() > 1E-06f)) ? Vector3.UnitX : Vector3.Normalize(value));
		bool flag2 = false;
		switch (preset)
		{
		case CameraMotionPreset.OrbitLeft:
			cameraKeyframe3.Position = cameraKeyframe3.LookAt + RotateAroundY(cameraKeyframe3.Position - cameraKeyframe3.LookAt, (0f - orbitDegrees) * (float)Math.PI / 180f);
			cameraKeyframe3.Kind = CameraKeyframeKind.OrbitLeft;
			break;
		case CameraMotionPreset.OrbitRight:
			cameraKeyframe3.Position = cameraKeyframe3.LookAt + RotateAroundY(cameraKeyframe3.Position - cameraKeyframe3.LookAt, orbitDegrees * (float)Math.PI / 180f);
			cameraKeyframe3.Kind = CameraKeyframeKind.OrbitRight;
			break;
		case CameraMotionPreset.OrbitUp:
			cameraKeyframe3.Position = cameraKeyframe3.LookAt + RotateVerticalOrbit(cameraKeyframe3.Position - cameraKeyframe3.LookAt, orbitDegrees * (float)Math.PI / 180f);
			cameraKeyframe3.Kind = CameraKeyframeKind.OrbitUp;
			break;
		case CameraMotionPreset.OrbitDown:
			cameraKeyframe3.Position = cameraKeyframe3.LookAt + RotateVerticalOrbit(cameraKeyframe3.Position - cameraKeyframe3.LookAt, (0f - orbitDegrees) * (float)Math.PI / 180f);
			cameraKeyframe3.Kind = CameraKeyframeKind.OrbitDown;
			break;
		case CameraMotionPreset.DollyIn:
			cameraKeyframe3.Position += vector2 * Math.Min(distance, Math.Max(0f, num2 - 0.05f));
			break;
		case CameraMotionPreset.DollyOut:
			cameraKeyframe3.Position -= vector2 * distance;
			break;
		case CameraMotionPreset.CraneUp:
			cameraKeyframe3.Position += Vector3.UnitY * distance;
			if (!flag)
			{
				cameraKeyframe3.LookAt += Vector3.UnitY * distance;
			}
			break;
		case CameraMotionPreset.CraneDown:
			cameraKeyframe3.Position -= Vector3.UnitY * distance;
			if (!flag)
			{
				cameraKeyframe3.LookAt -= Vector3.UnitY * distance;
			}
			break;
		case CameraMotionPreset.TruckLeft:
			cameraKeyframe3.Position -= value * distance;
			if (!flag)
			{
				cameraKeyframe3.LookAt -= value * distance;
			}
			break;
		case CameraMotionPreset.TruckRight:
			cameraKeyframe3.Position += value * distance;
			if (!flag)
			{
				cameraKeyframe3.LookAt += value * distance;
			}
			break;
		case CameraMotionPreset.PanLeft:
			cameraKeyframe3.LookAt = cameraKeyframe3.Position + RotateAroundY(vector, orbitDegrees * (float)Math.PI / 180f);
			break;
		case CameraMotionPreset.PanRight:
			cameraKeyframe3.LookAt = cameraKeyframe3.Position + RotateAroundY(vector, (0f - orbitDegrees) * (float)Math.PI / 180f);
			break;
		case CameraMotionPreset.DollyZoomIn:
		{
			float num3 = Math.Min(distance, Math.Max(0f, num2 - 0.05f));
			cameraKeyframe3.Position += vector2 * num3;
			cameraKeyframe3.Fov = CalculateDollyZoomFov(cameraKeyframe.Fov, num2, Math.Max(0.05f, num2 - num3));
			flag2 = true;
			break;
		}
		case CameraMotionPreset.DollyZoomOut:
			cameraKeyframe3.Position -= vector2 * distance;
			cameraKeyframe3.Fov = CalculateDollyZoomFov(cameraKeyframe.Fov, num2, num2 + distance);
			flag2 = true;
			break;
		}
		UpdateCameraAnglesFromLookAt(cameraKeyframe3);
		PushTimelineUndoSnapshot();
		if (num >= 0)
		{
			CameraTimeline.Keyframes[num] = cameraKeyframe;
		}
		else
		{
			CameraTimeline.Keyframes.Add(cameraKeyframe);
		}
		int num4 = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - endTime) < 0.0005f);
		if (num4 >= 0)
		{
			cameraKeyframe3.Id = CameraTimeline.Keyframes[num4].Id;
			CameraTimeline.Keyframes[num4] = cameraKeyframe3;
		}
		else
		{
			CameraTimeline.Keyframes.Add(cameraKeyframe3);
		}
		if (flag2)
		{
			UpsertCameraPresetFov(startTime, cameraKeyframe.Fov, endTime, cameraKeyframe3.Fov);
		}
		if (CameraBreathingOverlayEnabled) ApplyPresetBreathing(startTime, endTime);
		manualCameraFrame = CloneCameraFrame(cameraKeyframe3);
		ManualCameraKeyTime = cameraKeyframe3.Time;
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe3.Id, CameraState.PreviewOnSelect);
		AdvanceAfterCameraPreset(cameraKeyframe3.Time);
	}

	public void AddFixedCameraCutPreset(float duration = .1f)
	{
		float startTime = CameraTimelineTimeFromDirector(DirectorCurrentTime);
		float endTime = startTime + Math.Clamp(duration, .1f, 120f) * CameraPlaybackScale;
		int num = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - startTime) < 0.0005f);
		CameraKeyframe cameraKeyframe = ((num >= 0) ? CameraTimeline.Keyframes[num] : CameraTimeline.Keyframes.LastOrDefault((CameraKeyframe x) => x.Time <= startTime + 0.0005f));
		CameraKeyframe cameraKeyframe2 = ((cameraKeyframe != null) ? CloneCameraFrame(cameraKeyframe) : CloneCameraFrame(manualCameraFrame));
		cameraKeyframe2.Time = startTime;
		cameraKeyframe2.Id = ((num >= 0) ? CameraTimeline.Keyframes[num].Id : NewKeyframeId());
		CameraKeyframe cameraKeyframe3 = (cameraDriver.TryRead(out CameraKeyframe frame) ? frame : CloneCameraFrame(manualCameraFrame));
		cameraKeyframe3.Time = endTime;
		cameraKeyframe3.Id = NewKeyframeId();
		cameraKeyframe3.Kind = CameraKeyframeKind.Cut;
		cameraKeyframe3.Interpolation = KeyframeInterpolationMode.Cut;
		UpdateCameraAnglesFromLookAt(cameraKeyframe3);
		PushTimelineUndoSnapshot();
		if (num >= 0)
		{
			CameraTimeline.Keyframes[num] = cameraKeyframe2;
		}
		else
		{
			CameraTimeline.Keyframes.Add(cameraKeyframe2);
		}
		int num2 = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - endTime) < 0.0005f);
		if (num2 >= 0)
		{
			cameraKeyframe3.Id = CameraTimeline.Keyframes[num2].Id;
			CameraTimeline.Keyframes[num2] = cameraKeyframe3;
		}
		else
		{
			CameraTimeline.Keyframes.Add(cameraKeyframe3);
		}
		manualCameraFrame = CloneCameraFrame(cameraKeyframe3);
		ManualCameraKeyTime = cameraKeyframe3.Time;
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe3.Id, CameraState.PreviewOnSelect);
		AdvanceAfterCameraPreset(cameraKeyframe3.Time);
	}

	public void OverwriteSelectedCameraKeyframe()
	{
		int num = FindSelectedCameraIndex();
		if (num >= 0)
		{
			OverwriteManualCameraKeyframe(num);
		}
	}

	public void DeleteSelectedCameraKeyframe()
	{
		int num = FindSelectedCameraIndex();
		if (num >= 0)
		{
			DeleteCameraKeyframe(num);
			CameraState.SelectedKeyframeId = null;
		}
	}

	public void SelectPreviousCameraKeyframe()
	{
		int num = FindSelectedCameraIndex();
		if (num < 0)
		{
			num = CameraTimeline.Keyframes.Count;
		}
		SelectCameraKeyframe(Math.Max(0, num - 1), CameraState.PreviewOnSelect);
	}

	public void SelectNextCameraKeyframe()
	{
		int num = FindSelectedCameraIndex();
		SelectCameraKeyframe(Math.Min(CameraTimeline.Keyframes.Count - 1, num + 1), CameraState.PreviewOnSelect);
	}

	public void MoveSelectedCameraKeyframeTime(float time)
	{
		int num = FindSelectedCameraIndex();
		if (num >= 0)
		{
			string id = CameraTimeline.Keyframes[num].Id;
			CameraTimeline.Keyframes[num].Time = Math.Max(0f, time);
			SortCameraTimeline();
			SelectCameraKeyframeById(id, CameraState.PreviewOnSelect);
		}
	}

	public void SelectCameraKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < CameraTimeline.Keyframes.Count)
		{
			CameraKeyframe cameraKeyframe = CameraTimeline.Keyframes[index];
			CameraState.SelectedKeyframeId = cameraKeyframe.Id;
			LoadCameraKeyframeToManual(index);
			if (preview)
			{
				var authored = manualCameraFrame;
				PreviewCameraAt(cameraKeyframe.Time);
				manualCameraFrame = authored;
			}
		}
	}

	public void BindCurrentActor()
	{
		if (actorDriver.TryBindCurrentTarget() && actorDriver.CurrentBinding != null)
		{
			ActorTimeline.Binding = actorDriver.CurrentBinding;
			ActorAnimationTimeline.Binding = actorDriver.CurrentBinding;
		}
	}

	public void BindActor(ActorBinding binding)
	{
		if (actorDriver.TryBindActor(binding) && actorDriver.CurrentBinding != null)
		{
			ActorTimeline.Binding = actorDriver.CurrentBinding;
			ActorAnimationTimeline.Binding = actorDriver.CurrentBinding;
		}
	}

	public TimelineActorEntity CreateVirtualActor()
	{
		CaptureEditorsBeforeActorSelection();
		TimelineActorEntity timelineActorEntity = entityManager.CreateActor($"Virtual Actor {ActorWorkspaceEntries.Count + 1:000}");
		RebindWorkspaceGazeRoles();
		SelectedActorWorkspaceEntryId = timelineActorEntity.Id;
		LoadSelectedWorkspaceEntryToEditors();
		SyncActorWorkspaceDuration();
		return timelineActorEntity;
	}

	public TimelineActorEntity? AddCurrentTargetWorkspaceEntry()
	{
		BindCurrentActor();
		if (actorDriver.CurrentBinding != null)
		{
			return AddActorWorkspaceEntry(actorDriver.CurrentBinding);
		}
		return null;
	}

	public TimelineActorEntity AddActorWorkspaceEntry(ActorBinding binding)
	{
		SynchronizeActorSceneBindings();
        TimelineActorEntity timelineActorEntity = FindSceneActorEntry(binding);
		if (timelineActorEntity != null)
		{
			CaptureEditorsBeforeActorSelection();
			entityManager.TrySelect(timelineActorEntity.Id);
			SelectedActorWorkspaceEntryId = timelineActorEntity.Id;
			LoadSelectedWorkspaceEntryToEditors();
			return timelineActorEntity;
		}
		CaptureEditorsBeforeActorSelection();
		string displayName = (string.IsNullOrWhiteSpace(binding.Name) ? $"Virtual Actor {ActorWorkspaceEntries.Count + 1:000}" : binding.Name);
		TimelineActorEntity timelineActorEntity2 = entityManager.CreateActor(displayName, binding);
		RebindWorkspaceGazeRoles();
		SelectedActorWorkspaceEntryId = timelineActorEntity2.Id;
		LoadSelectedWorkspaceEntryToEditors();
		SyncActorWorkspaceDuration();
        actorBindingPoll=0;SynchronizeActorSceneBindings();
		return timelineActorEntity2;
	}

	public void SelectActorWorkspaceEntry(string id)
	{
		if (ActorWorkspaceEntries.Any((TimelineActorEntity entry) => entry.Id == id))
		{
			CaptureEditorsBeforeActorSelection();
			if (entityManager.TrySelect(id))
			{
				SelectedActorWorkspaceEntryId = SelectedActorWorkspaceEntry?.Id;
				LoadSelectedWorkspaceEntryToEditors();
			}
		}
	}

	public void ToggleActorWorkspaceEntrySelection(string id)
	{
		if (!ActorWorkspaceEntries.Any((TimelineActorEntity entry) => entry.Id == id))
		{
			return;
		}
		CaptureEditorsBeforeActorSelection();
		if (entityManager.TryToggleSelected(id))
		{
			if (SelectedActorWorkspaceEntry == null && ActorWorkspaceEntries.Count > 0)
			{
				entityManager.TrySelect(ActorWorkspaceEntries[0].Id);
			}
			SelectedActorWorkspaceEntryId = SelectedActorWorkspaceEntry?.Id;
			LoadSelectedWorkspaceEntryToEditors();
		}
	}

	public void SelectActorWorkspaceEntryRange(int startIndex, int endIndex)
	{
		if (ActorWorkspaceEntries.Count != 0)
		{
			CaptureEditorsBeforeActorSelection();
			int num = Math.Clamp(Math.Min(startIndex, endIndex), 0, ActorWorkspaceEntries.Count - 1);
			int num2 = Math.Clamp(Math.Max(startIndex, endIndex), 0, ActorWorkspaceEntries.Count - 1);
			entityManager.ClearSelected();
			for (int i = num; i <= num2; i++)
			{
				entityManager.AddSelected(ActorWorkspaceEntries[i]);
			}
			SelectedActorWorkspaceEntryId = SelectedActorWorkspaceEntry?.Id;
			LoadSelectedWorkspaceEntryToEditors();
		}
	}

	public void ClearActorWorkspaceSelection()
	{
		StopActorPoseRecord();
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		entityManager.ClearSelected();
		SelectedActorWorkspaceEntryId = null;
		EndNativeBoneRecordingIfTargetChanged();
	}

	internal Action<TimelineActorEntity>? NotifyRoomActorDeletion { get; set; }

	public void RemoveSelectedActorWorkspaceEntry()
	{
		if (SelectedActorWorkspaceEntry is { } actor)
		{
			NotifyRoomActorDeletion?.Invoke(actor);
			RemoveActorWorkspaceEntry(actor, stopWorkspacePlayback: true);
		}
	}

	internal bool TryRemoveActorWorkspaceEntry(string id)
	{
		var actor = ActorWorkspaceEntries.FirstOrDefault(entry => entry.Id == id);
		if (actor == null || IsMirrorActorPinned(actor)) return false;
		if (!ReferenceEquals(actor, SelectedActorWorkspaceEntry)) CaptureCurrentEditorsToSelectedWorkspaceEntry();
		NotifyRoomActorDeletion?.Invoke(actor);
		RemoveActorWorkspaceEntry(actor, stopWorkspacePlayback: HasWorkspacePlaybackContent(actor));
		return true;
	}

	internal void RemoveMirrorVirtualActor(TimelineActorEntity actor)
	{
		if (ActorWorkspaceEntries.Contains(actor) &&
			(IsTransientRoomActor(actor) || IsRetainedRoomActor(actor) || OwnsMirrorVirtualActor(actor) ||
				OwnsNativeRoomEntity(actor.Binding)))
			RemoveActorWorkspaceEntry(actor, stopWorkspacePlayback: HasWorkspacePlaybackContent(actor));
	}

	private void RemoveActorWorkspaceEntry(TimelineActorEntity actor, bool stopWorkspacePlayback)
	{
		var removed = new[] { actor };
		if (stopWorkspacePlayback && (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true)) StopActorWorkspacePlayback();
		FinishRecordingsForRemovedActors(removed);
		ReleaseActorReferencesBeforeRemoval(removed);
		DeleteOwnedVirtualActor(actor);
		entityManager.RemoveActor(actor);
		RefreshEditorsAfterActorRemoval(removed);
	}

	public void RemoveSelectedActorWorkspaceEntries()
	{
		List<TimelineActorEntity> list = SelectedActorWorkspaceEntries.ToList();
		if (list.Count != 0)
		{
			if (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) StopActorWorkspacePlayback();
			FinishRecordingsForRemovedActors(list);
			ReleaseActorReferencesBeforeRemoval(list);
			foreach (var actor in list)
			{
				NotifyRoomActorDeletion?.Invoke(actor);
				DeleteOwnedVirtualActor(actor);
			}
			entityManager.RemoveActors(list);
			RefreshEditorsAfterActorRemoval(list);
		}
	}

	public void ClearActorWorkspaceEntries()
	{
		var removed = ActorWorkspaceEntries.Where(actor => !IsMirrorActorPinned(actor)).ToArray();
		if (removed.Length != 0)
		{
			if (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) StopActorWorkspacePlayback();
			FinishRecordingsForRemovedActors(removed);
			ReleaseActorReferencesBeforeRemoval(removed);
			foreach (var actor in removed)
			{
				NotifyRoomActorDeletion?.Invoke(actor);
				DeleteOwnedVirtualActor(actor);
			}
			entityManager.RemoveActors(removed);
			RefreshEditorsAfterActorRemoval(removed);
		}
	}

	private void RefreshEditorsAfterActorRemoval(IEnumerable<TimelineActorEntity> removed)
	{
		SelectedActorWorkspaceEntryId = SelectedActorWorkspaceEntry?.Id;
		if (IsActorPoseRecording && !PoseRecordBindingMatches()) StopActorPoseRecord();
		RebindWorkspaceGazeRoles();
		foreach (var actor in removed)
		{
			ReleaseDirectorEndHolds(actor.Binding);
			ReleaseActorBoneKeyPreview(actor);
			boneDrafts.Remove(actor.Id);
		}
		var removedIds = removed.Select(actor => actor.Id).ToHashSet(StringComparer.Ordinal);
		RebaseTimelineHistory(SceneProjectSections.None, removedIds, new(StringComparer.Ordinal), hadWorkspaceActors: true);
		RetargetSceneEffects(removedIds);
		if (ActorWorkspaceEntries.Count == 0)
		{
			ActorTimeline = new ActorTimeline();
			ActorAnimationTimeline = new ActorAnimationTimeline();
			ClearTimelineKeySelection();
			SyncActorStateDuration();
			SyncActorAnimationStateDuration();
		}
		else
			LoadSelectedWorkspaceEntryToEditors();
		SyncActorWorkspaceDuration();
		PublishBonePreview();
	}

	private void RebindWorkspaceGazeRoles()
	{
		var actors = ActorWorkspaceEntries;
		foreach (var actor in actors)
			foreach (var gaze in actor.AnimationTimeline.GazeKeyframes)
			{
				if (gaze.NativeMode != 1 || gaze.TargetActorSlot <= 0) continue;
				int index = gaze.TargetActorSlot - 1;
				gaze.NativeTargetId = index < actors.Count ? GazeTargetId(actors[index].Binding) : 0;
			}
	}

	public void BindSelectedWorkspaceEntry(ActorBinding binding)
	{
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			CaptureCurrentEditorsToSelectedWorkspaceEntry();
			bool rebound = !SameSceneBinding(selectedActorWorkspaceEntry.Binding, binding);
			if (rebound)
			{
				ApplyActorSceneBinding(selectedActorWorkspaceEntry, binding);
				RetargetSceneEffects(new HashSet<string>(StringComparer.Ordinal) { selectedActorWorkspaceEntry.Id });
			}
			RebindWorkspaceGazeRoles();
			if (string.IsNullOrWhiteSpace(selectedActorWorkspaceEntry.DisplayName) || selectedActorWorkspaceEntry.DisplayName.StartsWith("Virtual Actor ", StringComparison.Ordinal))
			{
				selectedActorWorkspaceEntry.DisplayName = (string.IsNullOrWhiteSpace(binding.Name) ? selectedActorWorkspaceEntry.DisplayName : binding.Name);
			}
			BindActor(binding);
			LoadSelectedWorkspaceEntryToEditors();
			SyncActorWorkspaceDuration();
			if (rebound) PublishBonePreview();
		}
	}

	public void CaptureCurrentRootToSelectedWorkspaceEntry(bool normalizeTracks = true)
	{
		if (IsActorWorkspaceRecording)
		{
			RefreshCurrentEditorsFromSelectedWorkspace();
			ActorRecordingStatus = "同步录制中：请停止录制后再修改轨道。";
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.RootTimeline = CloneActorTimeline(ActorTimeline);
			selectedActorWorkspaceEntry.RootTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			SyncActorWorkspaceDuration(normalizeTracks);
		}
	}

	public void LoadSelectedWorkspaceRootToCurrent()
	{
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			ActorTimeline = CloneActorTimeline(selectedActorWorkspaceEntry.RootTimeline);
			ActorTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			ActorState.CurrentTime = 0f;
			ActorState.SelectedKeyframeId = null;
			SyncActorStateDuration();
			if (selectedActorWorkspaceEntry.Binding.ObjectIndex != 0 || selectedActorWorkspaceEntry.Binding.GameObjectId != 0L || selectedActorWorkspaceEntry.Binding.EntityId != 0)
			{
				BindActor(selectedActorWorkspaceEntry.Binding);
			}
		}
	}

	public void CaptureCurrentAnimationToSelectedWorkspaceEntry()
	{
		if (IsActorWorkspaceRecording)
		{
			RefreshCurrentEditorsFromSelectedWorkspace();
			ActorRecordingStatus = "同步录制中：请停止录制后再修改轨道。";
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.AnimationTimeline = CloneActorAnimationTimeline(ActorAnimationTimeline);
			selectedActorWorkspaceEntry.AnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			SyncActorWorkspaceDuration();
		}
	}

	public void LoadSelectedWorkspaceAnimationToCurrent()
	{
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			ActorAnimationTimeline = CloneActorAnimationTimeline(selectedActorWorkspaceEntry.AnimationTimeline);
			ActorAnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			ActorAnimationState.CurrentTime = 0f;
			ActorAnimationState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
			if (selectedActorWorkspaceEntry.Binding.ObjectIndex != 0 || selectedActorWorkspaceEntry.Binding.GameObjectId != 0L || selectedActorWorkspaceEntry.Binding.EntityId != 0)
			{
				BindActor(selectedActorWorkspaceEntry.Binding);
			}
		}
	}

	public void CaptureCurrentEditorsToSelectedWorkspaceEntry() => CaptureCurrentEditorsToSelectedWorkspaceEntry(normalizeTracks: true);

	private void CaptureCurrentEditorsToSelectedWorkspaceEntry(bool normalizeTracks)
	{
		// Workspace recording writes directly to actor timelines. The editor is a
		// snapshot and must never replace those live targets during a selection change.
		if (IsActorWorkspaceRecording)
		{
			RefreshCurrentEditorsFromSelectedWorkspace();
			return;
		}
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.RootTimeline = CloneActorTimeline(ActorTimeline);
			selectedActorWorkspaceEntry.AnimationTimeline = CloneActorAnimationTimeline(ActorAnimationTimeline);
			selectedActorWorkspaceEntry.RootTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			selectedActorWorkspaceEntry.AnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			SyncActorWorkspaceDuration(normalizeTracks);
		}
	}

	public void LoadSelectedWorkspaceEntryToEditors()
	{
		viewportRootKeyPreview = null;
		bool captureEnded = EndNativeBoneRecordingIfTargetChanged(publishPreview: false);
		if (IsActorPoseRecording && !PoseRecordBindingMatches()) StopActorPoseRecord();
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			ActorTimeline = CloneActorTimeline(selectedActorWorkspaceEntry.RootTimeline);
			ActorTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			ActorAnimationTimeline = CloneActorAnimationTimeline(selectedActorWorkspaceEntry.AnimationTimeline);
			ActorAnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			ActorState.SelectedKeyframeId = null;
			ActorAnimationState.SelectedKeyframeId = null;
			SyncActorStateDuration();
			SyncActorAnimationStateDuration();
			if (selectedActorWorkspaceEntry.BoneKeyPreviewTime is { } keyTime)
				DisplayActorBoneKeyTime(keyTime, ToDirectorActorAnimationTime(keyTime), selectedActorWorkspaceEntry.RootKeyPreviewTime);
			else if (ActorWorkspaceEntries.Any(actor => actor.BoneKeyPreviewTime.HasValue))
			{
				var sample = ActorAnimationPlaybackSample(selectedActorWorkspaceEntry);
				if (sample.Playing) SetActorAnimationEditorTime(sample.Time);
			}
			if (selectedActorWorkspaceEntry.Binding.ObjectIndex != 0 || selectedActorWorkspaceEntry.Binding.GameObjectId != 0L || selectedActorWorkspaceEntry.Binding.EntityId != 0)
			{
				BindActor(selectedActorWorkspaceEntry.Binding);
				ReadCurrentActorToManual();
			}
		}
		if (captureEnded) PublishBonePreview();
	}

	public void PlayActorWorkspace()
	{
		PlayActorWorkspaceInternal(null);
	}

	public void PlaySelectedActorWorkspace()
	{
		HashSet<string> hashSet = SelectedActorWorkspaceEntries.Select((TimelineActorEntity entry) => entry.Id).ToHashSet(StringComparer.Ordinal);
		if (hashSet.Count != 0)
		{
			PlayActorWorkspaceInternal(hashSet);
		}
	}

	private void PlayActorWorkspaceInternal(HashSet<string>? playbackEntityIds)
	{
		cameraReleasedForTransport = false;
		CaptureCurrentEditorsToSelectedWorkspaceEntry();
		var entries = ActorWorkspaceEntries.Where(actor => playbackEntityIds == null || playbackEntityIds.Contains(actor.Id)).ToList();
		if (!entries.Any(HasWorkspacePlaybackContent) &&
			!((entries.Count == 0 || SyncCameraWithActorPlayback) && TimelineMath.CameraDuration(CameraTimeline) > 0) &&
			!(SyncCameraWithActorPlayback && (CameraTimeline.Keyframes.Count > 0 || CameraTimeline.DofKeyframes.Count > 0 || HasCameraMotionOrLens))) return;
		StopActorTransportsForSwitch(includeRoot: true);
		foreach (var actor in entries) StopGroupActorPlayback(actor.Id);
		actorWorkspacePlaybackEntityIds = playbackEntityIds;
		SyncActorWorkspaceDuration(normalizeTracks: false);
		if (ActorWorkspaceState.Duration > 0f || GetActorWorkspacePlaybackEntries().Any(entry =>
			entry.RootTimeline.Keyframes.Count > 0 || TimelineMath.HasActorAnimationContent(entry.AnimationTimeline)))
		{
			EnsureExperimentalCameraForActorWorkspacePlayback();
			workspaceOwnsCamera = CanApplyActorWorkspaceCamera && HasEnabledCameraPlayback &&
				!cameraDriver.IsFreeCameraEnabled && !IsCameraRecording;
			actorWorkspacePlaybackTime = 0f;
			lastActorWorkspacePlaybackTime = actorWorkspacePlaybackTime;
			actorWorkspaceAnimationPlaybackTime = actorWorkspacePlaybackTime;
			lastActorWorkspaceAnimationPlaybackTime = actorWorkspaceAnimationPlaybackTime;
			ActorWorkspaceState.CurrentTime = actorWorkspacePlaybackTime;
			DirectorCurrentTime = 0f;
			IsActorWorkspacePlaying = true;
			scrubbingBoneTracks = false;
			foreach (var entry in GetActorWorkspacePlaybackEntries())
			{
				ReleaseActorBoneKeyPreview(entry);
				HandPoseToPlayback(entry, entry.AnimationTimeline);
				completedRenderedTakeActorIds.Remove(entry.Id);
			}
			ResetActorWorkspaceAnimationStates(GetActorWorkspacePlaybackEntries());
			ApplyActorWorkspaceAtTime(actorWorkspacePlaybackTime);
			if (CanApplyActorWorkspaceCamera)
			{
				ApplyCameraAtTime(CameraTimeForActorRootTime(actorWorkspacePlaybackTime), actorWorkspacePlaybackTime);
			}
			else if (SyncCameraWithActorPlayback)
			{
				ApplyCameraDofAtTime(CameraTimeForActorRootTime(actorWorkspacePlaybackTime));
			}
			TriggerActorWorkspaceAnimationsAtOrBefore(actorWorkspaceAnimationPlaybackTime);
			ApplyActorWorkspaceGazeAtTime(actorWorkspaceAnimationPlaybackTime);
			PublishBonePreview();
		}
	}

	public void StopActorWorkspacePlayback() => StopActorWorkspacePlayback(preservedAnimationBindings: null);

	private void StopActorWorkspacePlayback(IReadOnlyCollection<ActorBinding>? preservedAnimationBindings, bool keepCamera = false)
	{
		bool wasPlaying = IsActorWorkspacePlaying || pausedPlayback?.Workspace == true;
		bool scoped = wasPlaying && (actorWorkspacePlaybackEntityIds != null || groupActorPlaybacks.Count != 0);
		var participants = GetActorWorkspacePlaybackEntries().ToArray();
		if (wasPlaying)
		{
			MarkRenderedTakesCompleted(participants);
			foreach (var actor in participants)
			{
				ReleaseStoppedActorTransport(actor.Binding);
				if (!scoped) continue;
				parameterDriver?.Reset(actor.Binding);
				ResetNativeEyeForBinding(actor.Binding);
				ResetRacePlayback(actor.Binding);
			}
			if (!scoped) ResetLocalActorParameters();
		}
		if (pausedPlayback is { Workspace: true } paused) FinishPlaybackStop(paused with { Workspace = false });
		if (workspaceOwnsCamera && !keepCamera && !IsCameraRecording)
			FinishCameraOutput(restoreFree: false);
		workspaceOwnsCamera = false;
		if (!keepCamera && ((wasPlaying && SyncCameraWithActorPlayback) || workspaceDofPreviewActive)) ReleaseDofOutput();
		workspaceDofPreviewActive = false;
		IsActorWorkspacePlaying = false;
		ResetActorWorkspaceAnimationStates(participants, preservedAnimationBindings);
		actorWorkspacePlaybackEntityIds = null;
		if (!scoped)
		{
			ResetNativeEyePlaybackDrivers();
			ReleaseLocalPlaybackGaze();
			nativeEyeDriver.Reset();
			if (wasPlaying) ResetRacePlayback();
		}
	}

	public void StartActorWorkspaceRecord()
	{
		StartActorWorkspaceRecordInternal(null);
	}

	public void StartSelectedActorWorkspaceRecord()
	{
		HashSet<string> hashSet = SelectedActorWorkspaceEntries.Select((TimelineActorEntity entry) => entry.Id).ToHashSet(StringComparer.Ordinal);
		if (hashSet.Count != 0)
		{
			StartActorWorkspaceRecordInternal(hashSet);
		}
	}

	private void StartActorWorkspaceRecordInternal(HashSet<string>? recordingEntityIds)
	{
		RunPreservingBonePreview(() => StartActorWorkspaceRecordCore(recordingEntityIds));
	}

	private void StartActorWorkspaceRecordCore(HashSet<string>? recordingEntityIds)
	{
		// Commit a take before starting another one; otherwise its buffered
		// gaze and eye samples would be discarded by initialization below.
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		List<TimelineActorEntity> list = ((recordingEntityIds != null && recordingEntityIds.Count > 0) ? ActorWorkspaceEntries.Where((TimelineActorEntity entry) => recordingEntityIds.Contains(entry.Id)).ToList() : ActorWorkspaceEntries.ToList());
		if (list.Count == 0)
		{
			ActorRecordingStatus = "同步录制未开始：工作区里没有可录制单位。";
			return;
		}
		IReadOnlyCollection<ActorBinding>? preservedAnimationBindings = SyncActorAnimationWithActorRecording
			? list.Select(static entry => entry.Binding).ToArray()
			: null;
		StopActorWorkspacePlayback(preservedAnimationBindings);
		StopDirectorPlayback(keepWorldPreview: false, preservedAnimationBindings: preservedAnimationBindings);
		StopActorRecord();
		rootRecordingUpdateDiagnostics = RootRecordingDiagnosticsEnabled ? new RootRecordingUpdateDiagnostics() : null;
		actorWorkspaceRecordingEntityIds = list.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
		actorWorkspaceRecordTime = Math.Max(0f, DirectorCurrentTime);
		float rootTime = ActorRootTimelineTimeFromDirector(actorWorkspaceRecordTime);
		float animationTime = ActorAnimationTimelineTimeFromDirector(actorWorkspaceRecordTime);
		ActorWorkspaceState.CurrentTime = rootTime;
		lastActorWorkspaceRecordKeyframes.Clear();
		workspaceRootRecordingStates.Clear();
		lastActorWorkspaceAnimationKeyframes.Clear();
		lastActorWorkspaceGazeKeyframes.Clear();
		pendingWorkspaceGaze.Clear(); gazeRecordingStatus = string.Empty;
		List<string> list2 = new List<string>();
		var editorRootBinding = actorDriver.CurrentBinding;
		try
		{
			foreach (TimelineActorEntity item in list)
			{
				var rootState = CreateRootRecordingState(item.Binding);
				workspaceRootRecordingStates[item.Id] = rootState;
				if (item.Binding.ObjectIndex == 0 && item.Binding.GameObjectId == 0L && item.Binding.EntityId == 0)
				{
					RecordRootReadFailure(rootState);
					list2.Add(item.DisplayName);
					continue;
				}
				if (SyncActorAnimationWithActorRecording)
				{
					UpdateActorWorkspaceAnimationRecording(item, animationTime);
				}
				if (SyncActorGazeWithActorRecording)
				{
					InitializeActorWorkspaceGazeRecording(item, animationTime);
				}
				if (!TryReadRootRecordingSample(rootState, item.Binding, rootTime,
					bindActor: true, out ActorRootKeyframe frame))
				{
					list2.Add(item.DisplayName);
					continue;
				}
				item.RootTimeline.Binding = CloneBinding(item.Binding);
				frame.Interpolation = KeyframeInterpolationMode.Smooth;
				ReplaceWorkspaceRootSuffix(item.RootTimeline, frame);
				frame.Id = NewKeyframeId();
				var recorded = CloneActorFrame(frame);
				recorded.Position -= item.RootTimeline.AuthoredPositionOffset;
				item.RootTimeline.Keyframes.Add(recorded);
				item.RootTimeline.Duration = Math.Max(item.RootTimeline.Duration, frame.Time);
				// The live comparison key must stay in world space.
				lastActorWorkspaceRecordKeyframes[item.Id] = CloneActorFrame(frame);
				RecordRootKeyframeDecision(rootState, RootKeyframeDecision.Initial);
			}
		}
		finally { RestoreWorkspaceRecordingRootBinding(editorRootBinding); }
		BeginWorkspaceEyeRecording(list, animationTime);
		BeginParameterRecording(list, animationTime, workspace: true);
		bool gazeReadable = pendingWorkspaceGaze.Values.Any(pending => pending.GazeKeyframes.Count > 0);
		bool eyeReadable = workspaceEyeTakes.Any(t => !t.Failed && t.Frames.Count > 0);
		IsActorWorkspaceRecording = lastActorWorkspaceRecordKeyframes.Count > 0 || lastActorWorkspaceAnimationKeyframes.Count > 0 ||
			gazeReadable || eyeReadable || IsParameterRecording;
		if (!IsActorWorkspaceRecording)
		{
			rootRecordingUpdateDiagnostics = null;
			if (pendingWorkspaceGaze.Count > 0) gazeRecordingStatus = $"{pendingWorkspaceGaze.Count} 个演员的注视读取失败，原轨道已保留。";
			pendingWorkspaceGaze.Clear(); ClearWorkspaceEyeTakes();
		}
		ActorRecordingStatus = (IsActorWorkspaceRecording ? $"同步录制中：根位移 {lastActorWorkspaceRecordKeyframes.Count}/{list.Count} 个单位，起点 {actorWorkspaceRecordTime:0.000}s。" : $"同步录制未开始：无法读取任何单位。失败 {list2.Count}/{list.Count}。");
		if (!IsActorWorkspaceRecording && !string.IsNullOrEmpty(gazeRecordingStatus)) ActorRecordingStatus += " " + gazeRecordingStatus;
		if (!IsActorWorkspaceRecording && !string.IsNullOrEmpty(eyeRecordingStatus)) ActorRecordingStatus += " " + eyeRecordingStatus;
		workspaceOwnsCameraRecording = false;
		if (IsActorWorkspaceRecording && SyncCameraWithActorRecording && !IsCameraRecording)
		{
			StartCameraRecordFromDirectorCurrentTime(startDirectorPlayback: false, SyncCameraLensWithActorRecording,
				preservedAnimationBindings: preservedAnimationBindings);
			workspaceOwnsCameraRecording = IsCameraRecording;
		}
		SyncActorWorkspaceRecordingDuration();
	}

	public void StopActorWorkspaceRecord() => StopActorWorkspaceRecord(sampleFinal: true);

	private void StopActorWorkspaceRecord(bool sampleFinal)
	{
		if (parameterWorkspace) StopParameterRecording();
		if (IsActorWorkspaceRecording)
		{
			if (sampleFinal) UpdateNativeVfxRecording();
			IsActorWorkspaceRecording = false;
			List<TimelineActorEntity> list = GetActorWorkspaceRecordingEntries().ToList();
			float animationTime = ActorAnimationTimelineTimeFromDirector(actorWorkspaceRecordTime);
			FinishWorkspaceEyeRecording(animationTime, sampleFinal);
			if (sampleFinal)
				foreach (var actor in list) if (pendingWorkspaceGaze.ContainsKey(actor.Id)) UpdateActorWorkspaceGazeRecording(actor, animationTime);
			FinishWorkspaceGazeRecording(list);
			List<string> missingRootActors = new();
			foreach (var entry in list)
			{
				if (!workspaceRootRecordingStates.TryGetValue(entry.Id, out var rootState) ||
					CommitLastRootSample(entry.RootTimeline, rootState) == null)
					missingRootActors.Add(entry.DisplayName);
			}
			RefreshCurrentEditorsFromSelectedWorkspace();
			ActorRecordingStatus = $"同步录制已停止：根位移成功采集 {list.Count - missingRootActors.Count}/{list.Count} 个单位。";
			if (missingRootActors.Count > 0)
				ActorRecordingStatus += $" 未采集到根位移：{string.Join("、", missingRootActors)}。";
			if (!string.IsNullOrEmpty(gazeRecordingStatus)) ActorRecordingStatus += " " + gazeRecordingStatus;
			if (!string.IsNullOrEmpty(eyeRecordingStatus)) ActorRecordingStatus += " " + eyeRecordingStatus;
			string rootDiagnostics = RootRecordingDiagnosticSummary(workspaceRootRecordingStates.Values);
			if (!string.IsNullOrEmpty(rootDiagnostics)) ActorRecordingStatus += " " + rootDiagnostics;
			rootRecordingUpdateDiagnostics = null;
			actorWorkspaceRecordingEntityIds = null;
			workspaceRootRecordingStates.Clear();
			lastActorWorkspaceRecordKeyframes.Clear();
			lastActorWorkspaceAnimationKeyframes.Clear();
			lastActorWorkspaceGazeKeyframes.Clear();
			if (workspaceOwnsCameraRecording) StopCameraRecord(sampleFinal);
			workspaceOwnsCameraRecording = false;
			SyncActorWorkspaceRecordingDuration();
		}
	}

	private static ActorRootKeyframe? CommitLastRootSample(ActorTimeline timeline, RootRecordingState? state)
	{
		if (state?.LastSample is not { } sample) return null;
		var final = CloneActorFrame(sample);
		final.Time = state.LastSampleTime;
		// The final recorded sample also came from the world-space driver.
		// Do not add the authored XYZ offset again when replaying the tail.
		final.Position -= timeline.AuthoredPositionOffset;
		int index = timeline.Keyframes.FindLastIndex(frame => frame.Time == final.Time);
		if (index >= 0)
		{
			final.Id = timeline.Keyframes[index].Id;
			final.Interpolation = timeline.Keyframes[index].Interpolation;
			timeline.Keyframes[index] = final;
		}
		else
		{
			final.Interpolation = KeyframeInterpolationMode.Smooth;
			int next = timeline.Keyframes.FindIndex(frame => frame.Time > final.Time);
			timeline.Keyframes.Insert(next < 0 ? timeline.Keyframes.Count : next, final);
			PromoteRootBoundary(state);
		}
		timeline.Duration = TimelineMath.ActorDuration(timeline);
		return final;
	}

	public void SetActorWorkspaceCurrentTime(float time, bool evaluate)
	{
		SyncActorWorkspaceDuration(normalizeTracks: false);
		float rootTime = Math.Clamp(time, 0f, Math.Max(0f, ActorWorkspaceState.Duration));
		SetPlaybackCursor(ToDirectorActorRootTime(rootTime), evaluate, actorPanel: true);
	}

	public void AddActorAnimationTrack(ActorBinding binding)
	{
		if (ActorAnimationTracks.Any((ActorAnimationTrack track) => SameActor(track.Binding, binding)))
		{
			ActorAnimationTrack actorAnimationTrack = ActorAnimationTracks.First((ActorAnimationTrack track) => SameActor(track.Binding, binding));
			SelectedActorAnimationTrackId = actorAnimationTrack.Id;
			return;
		}
		ActorAnimationTrack actorAnimationTrack2 = new ActorAnimationTrack
		{
			Binding = CloneBinding(binding),
			Timeline = new ActorAnimationTimeline
			{
				Binding = CloneBinding(binding)
			}
		};
		ActorAnimationTracks.Add(actorAnimationTrack2);
		SelectedActorAnimationTrackId = actorAnimationTrack2.Id;
		SyncMultiActorAnimationDuration();
	}

	public void RemoveSelectedActorAnimationTrack()
	{
		ActorAnimationTrack selectedActorAnimationTrack = SelectedActorAnimationTrack;
		if (selectedActorAnimationTrack != null)
		{
			ActorAnimationTracks.Remove(selectedActorAnimationTrack);
			SelectedActorAnimationTrackId = ActorAnimationTracks.FirstOrDefault()?.Id;
			SyncMultiActorAnimationDuration();
		}
	}

	public void SelectActorAnimationTrack(string id)
	{
		if (ActorAnimationTracks.Any((ActorAnimationTrack track) => track.Id == id))
		{
			SelectedActorAnimationTrackId = id;
		}
	}

	public void CaptureCurrentAnimationTimelineToSelectedTrack()
	{
		ActorAnimationTrack selectedActorAnimationTrack = SelectedActorAnimationTrack;
		if (selectedActorAnimationTrack != null)
		{
			selectedActorAnimationTrack.Timeline = CloneActorAnimationTimeline(ActorAnimationTimeline);
			selectedActorAnimationTrack.Timeline.Binding = CloneBinding(selectedActorAnimationTrack.Binding);
			SyncMultiActorAnimationDuration();
		}
	}

	public void LoadSelectedTrackToCurrentAnimationTimeline()
	{
		ActorAnimationTrack selectedActorAnimationTrack = SelectedActorAnimationTrack;
		if (selectedActorAnimationTrack != null)
		{
			ActorAnimationTimeline = CloneActorAnimationTimeline(selectedActorAnimationTrack.Timeline);
			ActorAnimationTimeline.Binding = CloneBinding(selectedActorAnimationTrack.Binding);
			ActorAnimationState.CurrentTime = 0f;
			ActorAnimationState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void PlayAllActorAnimationTracks()
	{
		if (ActorAnimationTracks.Any(track => TimelineMath.HasActorAnimationContent(track.Timeline)))
		{
			StopActorTransportsForSwitch();
			BeginMultiActorPlaybackHold();
			multiActorAnimationPlaybackTime = ((MultiActorAnimationState.CurrentTime >= MultiActorAnimationState.Duration) ? 0f : Math.Max(0f, MultiActorAnimationState.CurrentTime));
			lastMultiActorAnimationPlaybackTime = multiActorAnimationPlaybackTime;
			IsMultiActorAnimationPlaying = true;
			scrubbingBoneTracks = false;
			foreach (var track in ActorAnimationTracks)
			{
				if (ActorWorkspaceEntries.FirstOrDefault(actor => SameSceneBinding(actor.Binding, track.Binding)) is { } owner)
					ReleaseActorBoneKeyPreview(owner, multiActorAnimationPlaybackTime, track.Timeline);
				SetRenderedTakesCompleted(track.Binding, false);
			}
			TriggerAllActorAnimationTracksAtOrBefore(multiActorAnimationPlaybackTime);
			ApplyAllActorAnimationTrackGazesAtTime(multiActorAnimationPlaybackTime);
		}
	}

	public void StopAllActorAnimationPlayback()
	{
		bool wasPlaying = IsMultiActorAnimationPlaying || pausedPlayback?.Multi == true;
		if (wasPlaying)
		{
			foreach (var track in ActorAnimationTracks)
			{
				MarkRenderedTakesCompleted(track.Binding);
				ReleaseStoppedActorTransport(track.Binding);
			}
		}
		if (pausedPlayback is { Multi: true } paused) FinishPlaybackStop(paused with { Multi = false });
		if (!wasPlaying && rootPlaybackBinding == null) ResetNativeEyePlaybackDrivers();
		IsMultiActorAnimationPlaying = false;
		foreach (var track in ActorAnimationTracks)
		{
			if (IsGroupPlaybackBinding(track.Binding) || IsMirrorBindingReserved(track.Binding)) continue;
			actorAnimationDriver.TryReset(track.Binding);
			ReleasePlaybackGaze(track.Binding);
			if (wasPlaying)
			{
				parameterDriver?.Reset(track.Binding);
				ResetNativeEyeForBinding(track.Binding);
				ResetRacePlayback(track.Binding);
				ReturnAnimationToRootPlayback(track.Binding);
			}
		}
		EndPlaybackHold(ref multiPlaybackHoldId);
	}

	public void StartActorRecord() => RunPreservingBonePreview(StartActorRecordCore);

	private void StartActorRecordCore()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		if (!EnsureManualRootActorBinding() || actorDriver.CurrentBinding is not { } binding)
		{
			ActorRecordingStatus = "角色录制未开始：无法读取当前角色。";
			return;
		}
		rootRecordingUpdateDiagnostics = RootRecordingDiagnosticsEnabled ? new RootRecordingUpdateDiagnostics() : null;
		actorRootRecordingState = CreateRootRecordingState(binding);
		if (!TryReadRootRecordingSample(actorRootRecordingState, binding,
			0f, bindActor: false, out ActorRootKeyframe frame))
		{
			actorRootRecordingState = null;
			rootRecordingUpdateDiagnostics = null;
			ActorRecordingStatus = "角色录制未开始：无法读取当前角色。";
			return;
		}
		if (IsActorPlaying || pausedPlayback?.Actor == true || !SyncActorAnimationWithActorRecording)
			StopActorPlayback(SyncActorAnimationWithActorRecording ? actorRootRecordingState.Binding : null);
		ActorTimeline = new ActorTimeline
		{
			TrajectoryColor = ActorTimeline.TrajectoryColor,
			Binding = actorDriver.CurrentBinding
		};
		var selectedActorWorkspaceEntry = singleRootRecordOwner = RecordingOwner(actorRootRecordingState.Binding);
		if (selectedActorWorkspaceEntry != null && SameActorBinding(selectedActorWorkspaceEntry.Binding, actorDriver.CurrentBinding))
		{
			selectedActorWorkspaceEntry.RootTimeline = new ActorTimeline
			{
				TrajectoryColor = ActorTimeline.TrajectoryColor,
				Binding = CloneBinding(selectedActorWorkspaceEntry.Binding)
			};
		}
		ActorState.CurrentTime = 0f;
		ActorState.SelectedKeyframeId = null;
		actorRecordTime = 0f;
		frame.Time = 0f;
		frame.Id = NewKeyframeId();
		frame.Interpolation = KeyframeInterpolationMode.Smooth;
		ActorTimeline.Keyframes.Add(frame);
		lastActorKeyframe = frame;
		RecordRootKeyframeDecision(actorRootRecordingState, RootKeyframeDecision.Initial);
		if (selectedActorWorkspaceEntry != null && SameActorBinding(selectedActorWorkspaceEntry.Binding, ActorTimeline.Binding))
		{
			ActorRootKeyframe item = CloneActorFrame(frame);
			selectedActorWorkspaceEntry.RootTimeline.Keyframes.Add(item);
			selectedActorWorkspaceEntry.RootTimeline.Duration = 0f;
		}
		SetDirectorRecordingDisplayTime(0);
		IsActorRecording = true;
		ActorRecordingStatus = "正在录制角色：" + ActorTimeline.Binding.Name + "，0.000s，关键帧 1。";
		SyncActorStateDuration();
		rootOwnsCameraRecording = rootOwnsAnimationRecording = false;
		if (SyncCameraWithActorRecording && !IsCameraRecording)
		{
			StartCameraRecordFromDirectorCurrentTime(startDirectorPlayback: false, SyncCameraLensWithActorRecording,
				preservedAnimationBindings: SyncActorAnimationWithActorRecording ? [actorRootRecordingState.Binding] : null);
			rootOwnsCameraRecording = IsCameraRecording;
		}
		if (SyncActorAnimationWithActorRecording && !IsActorAnimationRecording)
		{
			StartActorAnimationRecord();
			rootOwnsAnimationRecording = IsActorAnimationRecording;
		}
		rootOwnsGazeRecording = SyncActorGazeWithActorRecording && !IsActorAnimationRecording;
		if (rootOwnsGazeRecording)
		{
			if (TimelineMath.HasActorAnimationContent(ActorAnimationTimeline) && !SameActorBinding(ActorAnimationTimeline.Binding, ActorTimeline.Binding))
			{
				rootOwnsGazeRecording = false;
				gazeRecordingStatus = "当前动画轨道属于其他演员，未覆盖注视轨道。";
			}
			else
			{
				ActorAnimationTimeline.Binding = CloneBinding(ActorTimeline.Binding);
				InitializeSingleActorGazeRecording(ActorTimeline.Binding, 0f);
			}
		}
	}

	public void StopActorRecord() => StopActorRecord(sampleFinal: true);

	private void StopActorRecord(bool sampleFinal)
	{
		if (IsActorRecording)
		{
			if (sampleFinal) UpdateNativeVfxRecording();
			IsActorRecording = false;
			if (rootOwnsGazeRecording)
			{
				if (sampleFinal && pendingSingleGaze != null)
					UpdateSingleActorGazeRecording(pendingSingleGaze.Binding, ActorAnimationTimelineTimeFromDirector(ToDirectorActorRootTime(actorRecordTime)));
				FinishSingleGazeRecording();
				rootOwnsGazeRecording = false;
			}
			var target = singleRootRecordOwner?.RootTimeline ?? ActorTimeline;
			var final = CommitLastRootSample(target, actorRootRecordingState);
			if (final != null && actorRootRecordingState is { } state && !ReferenceEquals(target, ActorTimeline) &&
				RecordingOwnerInEditor(singleRootRecordOwner, state.Binding, ActorTimeline.Binding))
			{
				var mirrored = CommitLastRootSample(ActorTimeline, state);
				if (mirrored != null) mirrored.Id = final.Id;
			}
			ActorRecordingStatus = $"角色录制已停止：{target.Keyframes.Count} 个根位移关键帧。";
			singleRootRecordOwner = null;
			SyncActorStateDuration();
			if (actorRootRecordingState is { } rootState)
			{
				string rootDiagnostics = RootRecordingDiagnosticSummary([rootState]);
				if (!string.IsNullOrEmpty(rootDiagnostics)) ActorRecordingStatus += " " + rootDiagnostics;
			}
			actorRootRecordingState = null;
			rootRecordingUpdateDiagnostics = null;
			if (rootOwnsCameraRecording) StopCameraRecord(sampleFinal);
			if (rootOwnsAnimationRecording) StopActorAnimationRecord(sampleFinal);
			rootOwnsCameraRecording = rootOwnsAnimationRecording = false;
		}
	}

	public void SaveActor()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(ActorPath) ?? ".");
		TimelineIo.NormalizeActor(ActorTimeline);
		TimelineIo.SaveActor(ActorPath, AuthoredRootClone(ActorTimeline));
	}

	public void LoadActor()
	{
		ActorTimeline = TimelineIo.LoadActor(ActorPath);
		SyncActorStateDuration();
		if (ActorTimeline.Keyframes.Count > 0)
		{
			List<ActorRootKeyframe> keyframes = ActorTimeline.Keyframes;
			ManualActorKeyTime = keyframes[keyframes.Count - 1].Time;
			List<ActorRootKeyframe> keyframes2 = ActorTimeline.Keyframes;
			manualActorFrame = CloneActorFrame(keyframes2[keyframes2.Count - 1]);
			SelectActorKeyframe(ActorTimeline.Keyframes.Count - 1, preview: false);
		}
	}

	public void StartActorAnimationRecord()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		if (!TryGetActorEditorBinding(out var binding)) return;
		if (!actorAnimationDriver.TryReadAll(binding, out IReadOnlyList<ActorAnimationKeyframe> frames) || frames.Count == 0)
		{
			// Native gaze and eye parameters are independent of animation IDs.
			// Keep existing animation data intact when that reader is unavailable.
			if (!IsGPosing && (!SyncActorGazeWithActorRecording || !TryReadActorGaze(binding, RecordingOwner(binding), out _))) return;
			bool hasExisting = ActorAnimationTimeline.Keyframes.Count > 0 || ActorAnimationTimeline.LipKeyframes.Count > 0
				|| ActorAnimationTimeline.GazeKeyframes.Count > 0 || ActorAnimationTimeline.NativeEyeKeyframes.Count > 0
				|| ActorAnimationTimeline.VfxEvents.Count > 0;
			if (hasExisting && !SameActorBinding(ActorAnimationTimeline.Binding, binding))
			{
				eyeRecordingStatus = "动画读取不可用，当前轨道属于其他演员；请先选择对应演员，原轨道未改动。";
				return;
			}
			if (IsActorAnimationPlaying) StopActorAnimationPlayback(binding);
			singleAnimationRecordOwner = RecordingOwner(binding);
			singleAnimationRecordBinding = CloneBinding(binding);
			ActorAnimationTimeline.Binding = CloneBinding(binding);
			actorAnimationRecordTime = 0f;
			lastActorAnimationKeyframes.Clear();
			ActorAnimationState.CurrentTime = 0f;
			ManualActorAnimationKeyTime = 0f;
			if (SyncActorGazeWithActorRecording) InitializeSingleActorGazeRecording(binding, 0f);
			if (!IsActorRecording) SetDirectorRecordingDisplayTime(0);
			IsActorAnimationRecording = true;
			BeginNativeEyeRecording(SelectedActorWorkspaceEntry);
			if (string.IsNullOrEmpty(eyeRecordingStatus))
				eyeRecordingStatus = IsGPosing ? "动画 ID 当前无法读取，正在记录眼开度；注视按同步开关记录。" : "动画 ID 当前无法读取，正在记录普通场景的注视参数。";
			return;
		}
		if (IsActorAnimationPlaying || pausedPlayback?.Animation == true) StopActorAnimationPlayback(binding);
		var selectedActorWorkspaceEntry = singleAnimationRecordOwner = RecordingOwner(binding);
		singleAnimationRecordBinding = CloneBinding(binding);
		if (!SameActorBinding(ActorAnimationTimeline.Binding, singleAnimationRecordBinding))
			ActorAnimationTimeline = new ActorAnimationTimeline();
		ActorAnimationTimeline.Binding = CloneBinding(singleAnimationRecordBinding);
		ActorAnimationTimeline.Keyframes.Clear();
		ActorAnimationTimeline.LipKeyframes.Clear();
		if (selectedActorWorkspaceEntry != null)
		{
			var timeline = selectedActorWorkspaceEntry.AnimationTimeline;
			timeline.Binding = CloneBinding(singleAnimationRecordBinding);
			timeline.Keyframes.Clear();
			timeline.LipKeyframes.Clear();
			timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
		}
		actorAnimationRecordTime = 0f;
		lastActorAnimationKeyframes.Clear();
		ActorAnimationKeyframe actorAnimationKeyframe = null;
		foreach (ActorAnimationKeyframe item2 in frames)
		{
			item2.Time = 0f;
			item2.Id = NewKeyframeId();
			lastActorAnimationKeyframes[item2.Slot] = CloneActorAnimationFrame(item2);
			if (AnimationLane(item2) == "lip")
			{
				ActorLipKeyframe actorLipKeyframe = CreateLipKeyframeFromAnimation(item2);
				if (ShouldRecordActorLipKeyframe(actorLipKeyframe))
				{
					ActorAnimationTimeline.LipKeyframes.Add(actorLipKeyframe);
					if (selectedActorWorkspaceEntry != null && SameActorBinding(selectedActorWorkspaceEntry.Binding, ActorAnimationTimeline.Binding))
					{
						selectedActorWorkspaceEntry.AnimationTimeline.LipKeyframes.Add(CloneActorLipFrame(actorLipKeyframe));
						selectedActorWorkspaceEntry.AnimationTimeline.Duration = 0f;
					}
				}
			}
			else if (ShouldRecordActorAnimationFrame(item2) && item2.ActionTimelineId != 0)
			{
				ActorAnimationTimeline.Keyframes.Add(item2);
				if (actorAnimationKeyframe == null)
				{
					actorAnimationKeyframe = item2;
				}
				if (selectedActorWorkspaceEntry != null && SameActorBinding(selectedActorWorkspaceEntry.Binding, ActorAnimationTimeline.Binding))
				{
					ActorAnimationKeyframe item = CloneActorAnimationFrame(item2);
					selectedActorWorkspaceEntry.AnimationTimeline.Keyframes.Add(item);
					selectedActorWorkspaceEntry.AnimationTimeline.Duration = 0f;
				}
			}
		}
		ActorAnimationState.CurrentTime = 0f;
		ActorAnimationState.SelectedKeyframeId = actorAnimationKeyframe?.Id;
		manualActorAnimationFrame = CloneActorAnimationFrame(actorAnimationKeyframe ?? frames[0]);
		ActorLipState.CurrentTime = 0f;
		ActorLipState.SelectedKeyframeId = ActorAnimationTimeline.LipKeyframes.FirstOrDefault()?.Id;
		manualActorLipFrame = CloneActorLipFrame(ActorAnimationTimeline.LipKeyframes.FirstOrDefault() ?? manualActorLipFrame);
		if (SyncActorGazeWithActorRecording)
		{
			InitializeSingleActorGazeRecording(binding, 0f);
		}
		if (!IsActorRecording) SetDirectorRecordingDisplayTime(0);
		IsActorAnimationRecording = true;
		BeginNativeEyeRecording(selectedActorWorkspaceEntry);
		SyncActorAnimationStateDuration();
	}

	public void StopActorAnimationRecord() => StopActorAnimationRecord(sampleFinal: true);

	private void StopActorAnimationRecord(bool sampleFinal)
	{
		if (IsActorAnimationRecording)
		{
			if (sampleFinal) UpdateNativeVfxRecording();
			if (sampleFinal && pendingSingleGaze != null) UpdateSingleActorGazeRecording(pendingSingleGaze.Binding, actorAnimationRecordTime);
			FinishSingleGazeRecording();
			FinishNativeEyeRecording(actorAnimationRecordTime, sampleFinal);
			IsActorAnimationRecording = false;
			singleAnimationRecordBinding = null;
			singleAnimationRecordOwner = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void SaveActorAnimation()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(ActorAnimationPath) ?? ".");
		TimelineIo.NormalizeActorAnimation(ActorAnimationTimeline);
		TimelineIo.SaveActorAnimation(ActorAnimationPath, AuthoredAnimationClone(ActorAnimationTimeline));
	}

	public void LoadActorAnimation()
	{
		var loaded = TimelineIo.LoadActorAnimation(ActorAnimationPath);
		ValidateArchivedRenderedTakes(loaded, SelectedActorWorkspaceEntry?.DisplayName ?? Path.GetFileName(ActorAnimationPath));
		ActorAnimationTimeline = loaded;
		SyncActorAnimationStateDuration();
		if (ActorAnimationTimeline.Keyframes.Count > 0)
		{
			List<ActorAnimationKeyframe> keyframes = ActorAnimationTimeline.Keyframes;
			ManualActorAnimationKeyTime = keyframes[keyframes.Count - 1].Time;
			List<ActorAnimationKeyframe> keyframes2 = ActorAnimationTimeline.Keyframes;
			manualActorAnimationFrame = CloneActorAnimationFrame(keyframes2[keyframes2.Count - 1]);
			SelectActorAnimationKeyframe(ActorAnimationTimeline.Keyframes.Count - 1, preview: false);
		}
		if (ActorAnimationTimeline.LipKeyframes.Count > 0)
		{
			List<ActorLipKeyframe> lipKeyframes = ActorAnimationTimeline.LipKeyframes;
			manualActorLipFrame = CloneActorLipFrame(lipKeyframes[lipKeyframes.Count - 1]);
			SelectActorLipKeyframe(ActorAnimationTimeline.LipKeyframes.Count - 1, preview: false);
		}
		if (ActorAnimationTimeline.GazeKeyframes.Count > 0)
		{
			SelectActorGazeKeyframe(ActorAnimationTimeline.GazeKeyframes.Count - 1, preview: false);
		}
		if (ActorAnimationTimeline.VfxEvents.Count > 0)
		{
			SelectActorVfxKeyframe(ActorAnimationTimeline.VfxEvents.Count - 1, preview: false);
		}
	}

	public void PlayActorAnimation()
	{
		if (TimelineMath.HasActorAnimationContent(ActorAnimationTimeline) && GetActorAnimationPlaybackBinding() is { } binding &&
			!IsMirrorBindingReserved(binding))
		{
			StopActorTransportsForSwitch();
			StopActorAnimationRecord();
			BeginAnimationPlaybackHold();
			singleAnimationBinding = CloneBinding(binding);
			singleAnimationActorId = SelectedActorWorkspaceEntry is { } owner && SameSceneBinding(owner.Binding, binding) ? owner.Id : null;
			float num = TimelineMath.ActorAnimationDuration(ActorAnimationTimeline);
			actorAnimationPlaybackTime = ((ActorAnimationState.CurrentTime >= num) ? 0f : ActorAnimationState.CurrentTime);
			lastActorAnimationPlaybackTime = actorAnimationPlaybackTime;
			ActorAnimationState.CurrentTime = actorAnimationPlaybackTime;
			if (SelectedActorWorkspaceEntry is { } selected && selected.Id == singleAnimationActorId)
				ReleaseActorBoneKeyPreview(selected, actorAnimationPlaybackTime);
			TriggerActorAnimationAtOrBefore(actorAnimationPlaybackTime);
			ApplyActorGazeAtTime(ActorAnimationTimeline, GetActorAnimationPlaybackBinding(), actorAnimationPlaybackTime);
			IsActorAnimationPlaying = true;
			scrubbingBoneTracks = false;
			SetRenderedTakesCompleted(binding, false);
		}
	}

	public void StopActorAnimationPlayback() => StopActorAnimationPlayback(null);

	private void StopActorAnimationPlayback(ActorBinding? preserveAnimation)
	{
		var binding = singleAnimationBinding ?? GetActorAnimationPlaybackBinding();
		bool wasPlaying = IsActorAnimationPlaying || pausedPlayback?.Animation == true;
		if (wasPlaying && binding != null)
		{
			MarkRenderedTakesCompleted(binding);
			ReleaseStoppedActorTransport(binding);
		}
		IsActorAnimationPlaying = false;
		if (pausedPlayback is { Animation: true } paused) FinishPlaybackStop(paused with { Animation = false });
		if (binding != null && !IsGroupPlaybackBinding(binding) && !IsMirrorBindingReserved(binding) &&
			(preserveAnimation == null || !SameSceneBinding(preserveAnimation, binding)))
		{
			actorAnimationDriver.TryReset(binding);
			ReleasePlaybackGaze(binding);
			if (wasPlaying)
			{
				parameterDriver?.Reset(binding);
				ResetNativeEyeForBinding(binding);
				ResetRacePlayback(binding);
				ReturnAnimationToRootPlayback(binding);
			}
		}
		singleAnimationBinding = null;
		singleAnimationActorId = null;

		if (!wasPlaying && rootPlaybackBinding == null) nativeEyeDriver.Reset();
		EndPlaybackHold(ref animationPlaybackHoldId);
	}

	private ActorAnimationTimeline? SingleAnimationTimeline()
	{
		if (singleAnimationBinding == null) return null;
		if (singleAnimationActorId == null)
			return GetActorAnimationPlaybackBinding() is { } editor && SameSceneBinding(editor, singleAnimationBinding)
				? ActorAnimationTimeline : null;
		var owner = ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == singleAnimationActorId);
		if (owner == null || !SameSceneBinding(owner.Binding, singleAnimationBinding)) return null;
		return owner.Id == SelectedActorWorkspaceEntry?.Id ? ActorAnimationTimeline : owner.AnimationTimeline;
	}

	public bool ResetActorAnimationState() => ResetActorAnimationState(keepLiveGaze: false);

	private bool ResetActorAnimationState(bool keepLiveGaze)
	{
		ActorBinding actorAnimationPlaybackBinding = GetActorAnimationPlaybackBinding();
		if (actorAnimationPlaybackBinding == null || IsGroupPlaybackBinding(actorAnimationPlaybackBinding))
		{
			return false;
		}
		SuppressAppearanceMotionRestore(actorAnimationPlaybackBinding);
		if (keepLiveGaze) ReleasePlaybackGaze(actorAnimationPlaybackBinding);
		else actorGazeDriver.Reset(actorAnimationPlaybackBinding);

		nativeEyeDriver.Reset();
		return ObserveMirrorAnimation(actorAnimationPlaybackBinding, null, actorAnimationDriver.TryReset(actorAnimationPlaybackBinding));
	}

    private (TimelineActorEntity Actor, ActorBinding Binding, uint Slot, ushort? Id, long ReadAt)? selectedLiveAnimation;

    internal void UpdateSelectedActorLiveAnimation(bool loading)
    {
        if (loading || SelectedActorWorkspaceEntry is not { } actor || IsMirrorActorPinned(actor))
        {
            selectedLiveAnimation = null;
            return;
        }
        var binding = actor.Binding;
        uint slot = manualActorAnimationFrame.Slot;
        long now = Environment.TickCount64;
        if (selectedLiveAnimation is { } cached && cached.Actor == actor && cached.Binding == binding &&
            cached.Slot == slot && now - cached.ReadAt < 50) return;

        ushort? id = IsNativeRoomSourcePresent(binding) && appearanceDriver?.IsRedrawing(binding) != true &&
            actorAnimationDriver.TryReadAll(binding, out var frames)
            ? frames.FirstOrDefault(frame => frame.Slot == slot && !frame.Blend)?.ActionTimelineId
            : null;
        selectedLiveAnimation = (actor, binding, slot, id, now);
    }

    internal ushort? ReadSelectedActorLiveAnimation(uint slot) =>
        selectedLiveAnimation is { } cached && cached.Actor == SelectedActorWorkspaceEntry &&
        cached.Binding == cached.Actor.Binding && cached.Slot == slot ? cached.Id : null;

	public bool ReadCurrentActorAnimationToManual()
	{
		if (!TryGetActorEditorBinding(out var binding) ||
			!actorAnimationDriver.TryReadAll(binding, out var frames) || frames.Count == 0) return false;
		uint targetSlot = manualActorAnimationFrame.Slot;
		ActorAnimationKeyframe actorAnimationKeyframe = frames.FirstOrDefault((ActorAnimationKeyframe x) => x.Slot == targetSlot) ?? frames[0];
		actorAnimationKeyframe.Time = ManualActorAnimationKeyTime;
		manualActorAnimationFrame = actorAnimationKeyframe;
		return true;
	}

	public bool ApplyManualActorAnimation()
	{
		if (!TryGetActorEditorBinding(out var binding)) return false;
		ActorAnimationKeyframe actorAnimationKeyframe = CloneActorAnimationFrame(manualActorAnimationFrame);
		actorAnimationKeyframe.Time = ManualActorAnimationKeyTime;
		ReleaseDirectorEndHolds(binding);
		return ObserveMirrorAnimation(binding, actorAnimationKeyframe, actorAnimationDriver.TryApply(binding, actorAnimationKeyframe));
	}

	public bool ReadCurrentActorLipToManual()
	{
		if (!TryGetActorEditorBinding(out var binding) ||
			!actorAnimationDriver.TryReadAll(binding, out var frames) || frames.Count == 0) return false;
		ActorAnimationKeyframe actorAnimationKeyframe = frames.FirstOrDefault(x => AnimationLane(x) == "lip");
		if (actorAnimationKeyframe == null)
		{
			return false;
		}
		manualActorLipFrame = CreateLipKeyframeFromAnimation(actorAnimationKeyframe);
		manualActorLipFrame.Time = ActorLipState.CurrentTime;
		return true;
	}

	public bool ApplyManualActorLip()
	{
		if (!TryGetActorEditorBinding(out var binding)) return false;
		return TryApplyPlaybackActorLip(binding, manualActorLipFrame);
	}

	public void SetManualActorAnimationSlot(uint slot)
	{
		manualActorAnimationFrame.Slot = Math.Clamp(slot, 0u, 13u);
	}

	public void SetManualActorLipPreset(string preset)
	{
		manualActorLipFrame.Preset = ActorLipPresets.NormalizeName(preset);
		manualActorLipFrame.ActionTimelineId = ActorLipPresets.ResolveActionTimelineId(manualActorLipFrame.Preset, manualActorLipFrame.ActionTimelineId);
	}

	public void AddActorAnimationKeyframeAtCurrentTime()
	{
		if (TryGetActorEditorBinding(out var binding)) ActorAnimationTimeline.Binding = binding;
		ActorAnimationKeyframe actorAnimationKeyframe = CloneActorAnimationFrame(manualActorAnimationFrame);
		actorAnimationKeyframe.Time = EnsureUniqueActorAnimationTime(Math.Max(0f, ActorAnimationState.CurrentTime), actorAnimationKeyframe.Slot);
		actorAnimationKeyframe.Id = NewKeyframeId();
		ActorAnimationTimeline.Keyframes.Add(actorAnimationKeyframe);
		SortActorAnimationTimeline();
		SelectActorAnimationKeyframeById(actorAnimationKeyframe.Id, preview: false);
	}

	public void AddActorLipKeyframeAtCurrentTime()
	{
		if (TryGetActorEditorBinding(out var binding)) ActorAnimationTimeline.Binding = binding;
		ActorLipKeyframe actorLipKeyframe = CloneActorLipFrame(manualActorLipFrame);
		actorLipKeyframe.Time = EnsureUniqueActorLipTime(Math.Max(0f, ActorLipState.CurrentTime));
		actorLipKeyframe.Id = NewKeyframeId();
		actorLipKeyframe.Preset = ActorLipPresets.NormalizeName(actorLipKeyframe.Preset);
		actorLipKeyframe.ActionTimelineId = ActorLipPresets.ResolveActionTimelineId(actorLipKeyframe.Preset, actorLipKeyframe.ActionTimelineId);
		ActorAnimationTimeline.LipKeyframes.Add(actorLipKeyframe);
		SortActorAnimationTimeline();
		SelectActorLipKeyframeById(actorLipKeyframe.Id, ActorLipState.PreviewOnSelect);
	}

	public void OverwriteActorAnimationKeyframeAtCurrentTime()
	{
		ActorAnimationKeyframe frame = CloneActorAnimationFrame(manualActorAnimationFrame);
		frame.Time = Math.Max(0f, ActorAnimationState.CurrentTime);
		int num = ActorAnimationTimeline.Keyframes.FindIndex((ActorAnimationKeyframe x) => x.Slot == frame.Slot && x.Blend == frame.Blend && Math.Abs(x.Time - frame.Time) < 0.0005f);
		if (num >= 0)
		{
			frame.Id = ActorAnimationTimeline.Keyframes[num].Id;
			ActorAnimationTimeline.Keyframes[num] = frame;
		}
		else
		{
			frame.Id = NewKeyframeId();
			ActorAnimationTimeline.Keyframes.Add(frame);
		}
		SortActorAnimationTimeline();
		SelectActorAnimationKeyframeById(frame.Id, preview: false);
	}

	public void OverwriteActorLipKeyframeAtCurrentTime()
	{
		ActorLipKeyframe frame = CloneActorLipFrame(manualActorLipFrame);
		frame.Time = Math.Max(0f, ActorLipState.CurrentTime);
		frame.Preset = ActorLipPresets.NormalizeName(frame.Preset);
		frame.ActionTimelineId = ActorLipPresets.ResolveActionTimelineId(frame.Preset, frame.ActionTimelineId);
		int num = ActorAnimationTimeline.LipKeyframes.FindIndex((ActorLipKeyframe x) => Math.Abs(x.Time - frame.Time) < 0.0005f);
		if (num >= 0)
		{
			frame.Id = ActorAnimationTimeline.LipKeyframes[num].Id;
			ActorAnimationTimeline.LipKeyframes[num] = frame;
		}
		else
		{
			frame.Id = NewKeyframeId();
			ActorAnimationTimeline.LipKeyframes.Add(frame);
		}
		SortActorAnimationTimeline();
		SelectActorLipKeyframeById(frame.Id, ActorLipState.PreviewOnSelect);
	}

	public void DeleteSelectedActorAnimationKeyframe()
	{
		int num = FindSelectedActorAnimationIndex();
		if (num >= 0)
		{
			ForgetGroupMember("anim", ActorAnimationTimeline.Keyframes[num].Id);
			ActorAnimationTimeline.Keyframes.RemoveAt(num);
			ActorAnimationState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void DeleteSelectedActorLipKeyframe()
	{
		int num = FindSelectedActorLipIndex();
		if (num >= 0)
		{
			ForgetGroupMember("lip", ActorAnimationTimeline.LipKeyframes[num].Id);
			ActorAnimationTimeline.LipKeyframes.RemoveAt(num);
			ActorLipState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void DeleteActorAnimationKeyframes(IEnumerable<int> indexes)
	{
		foreach (int item in from x in indexes.Distinct()
			orderby x descending
			select x)
		{
			if (item >= 0 && item < ActorAnimationTimeline.Keyframes.Count)
			{
				ForgetGroupMember("anim", ActorAnimationTimeline.Keyframes[item].Id);
				ActorAnimationTimeline.Keyframes.RemoveAt(item);
			}
		}
		ActorAnimationState.SelectedKeyframeId = null;
		SyncActorAnimationStateDuration();
	}

	public void MoveSelectedActorAnimationKeyframeTime(float time)
	{
		int num = FindSelectedActorAnimationIndex();
		if (num >= 0)
		{
			string id = ActorAnimationTimeline.Keyframes[num].Id;
			ActorAnimationTimeline.Keyframes[num].Time = Math.Max(0f, time);
			SortActorAnimationTimeline();
			SelectActorAnimationKeyframeById(id, ActorAnimationState.PreviewOnSelect);
		}
	}

	public void MoveSelectedActorLipKeyframeTime(float time)
	{
		int num = FindSelectedActorLipIndex();
		if (num >= 0)
		{
			string id = ActorAnimationTimeline.LipKeyframes[num].Id;
			ActorAnimationTimeline.LipKeyframes[num].Time = Math.Max(0f, time);
			SortActorAnimationTimeline();
			SelectActorLipKeyframeById(id, ActorLipState.PreviewOnSelect);
		}
	}

	public void ClearActorAnimationTimeline()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		StopActorAnimationPlayback();
		ActorAnimationTimeline = new ActorAnimationTimeline
		{
			Binding = (actorDriver.CurrentBinding ?? new ActorBinding())
		};
		ActorAnimationState.CurrentTime = 0f;
		ActorAnimationState.Duration = 0f;
		ActorAnimationState.SelectedKeyframeId = null;
		ActorLipState.CurrentTime = 0f;
		ActorLipState.Duration = 0f;
		ActorLipState.SelectedKeyframeId = null;
		ActorGazeState.CurrentTime = 0f;
		ActorGazeState.Duration = 0f;
		ActorGazeState.SelectedKeyframeId = null;
		NativeEyeState.CurrentTime = 0f;
		NativeEyeState.Duration = 0f;
		NativeEyeState.SelectedKeyframeId = null;
		ActorVfxState.CurrentTime = 0f;
		ActorVfxState.Duration = 0f;
		ActorVfxState.SelectedKeyframeId = null;
		actorGazeDriver.ResetAll();

		nativeEyeDriver.Reset();
		actorVfxDriver.Reset();
	}

	public void ClearCurrentActorNativeEyeTrack()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		StopActorAnimationRecord();
		PushTimelineUndoSnapshot();
		ActorAnimationTimeline.NativeEyeKeyframes.Clear();
		var selected = SelectedActorWorkspaceEntry;
		selected?.AnimationTimeline.NativeEyeKeyframes.Clear();
		var binding = selected?.Binding ?? ActorAnimationTimeline.Binding;
		string key = $"{binding.GameObjectId}:{binding.EntityId}:{binding.ObjectIndex}:{binding.DataId}:{binding.ObjectKind}:{binding.Name}";
		if (nativeEyePlaybackDrivers.Remove(key, out var playbackDriver)) playbackDriver.Dispose();
		nativeEyeDriver.Reset();
		NativeEyeState.SelectedKeyframeId = null;
		eyeRecordingStatus = string.Empty;
		AfterTimelineBulkEdit();
	}

	public void ClearCurrentActorGazeTrack()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		StopActorAnimationRecord();
		PushTimelineUndoSnapshot();
		ActorAnimationTimeline.GazeKeyframes.Clear();
		var selected = SelectedActorWorkspaceEntry;
		selected?.AnimationTimeline.GazeKeyframes.Clear();
		actorGazeDriver.Reset(selected?.Binding ?? ActorAnimationTimeline.Binding);
		lastActorGazeKeyframes.Clear();
		if (selected != null) lastActorWorkspaceGazeKeyframes.Remove(selected.Id);
		ActorGazeState.SelectedKeyframeId = null;
		AfterTimelineBulkEdit();
	}

	public void ClearCurrentActorAnimationTrack()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		StopActorAnimationPlayback();
		StopAllActorAnimationPlayback();
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.AnimationTimeline = new ActorAnimationTimeline
			{
				Binding = CloneBinding(selectedActorWorkspaceEntry.Binding)
			};
			ActorAnimationTimeline = CloneActorAnimationTimeline(selectedActorWorkspaceEntry.AnimationTimeline);
		}
		else
		{
			ActorAnimationTimeline = new ActorAnimationTimeline
			{
				Binding = (actorDriver.CurrentBinding ?? new ActorBinding())
			};
		}
		ActorAnimationState.CurrentTime = 0f;
		ActorAnimationState.Duration = 0f;
		ActorAnimationState.SelectedKeyframeId = null;
		ActorLipState.CurrentTime = 0f;
		ActorLipState.Duration = 0f;
		ActorLipState.SelectedKeyframeId = null;
		ActorGazeState.CurrentTime = 0f;
		ActorGazeState.Duration = 0f;
		ActorGazeState.SelectedKeyframeId = null;
		actorGazeDriver.ResetAll();
		ManualActorAnimationKeyTime = 0f;
		SyncActorWorkspaceDuration();
	}

	public void SetActorAnimationCurrentTime(float time, bool trigger)
	{
		ClearCompletedRenderedTakeActors();
		ActorAnimationState.CurrentTime = Math.Clamp(time, 0f, Math.Max(0f, TimelineMath.ActorAnimationDuration(ActorAnimationTimeline)));
		ActorLipState.CurrentTime = ActorAnimationState.CurrentTime;
		ActorGazeState.CurrentTime = ActorAnimationState.CurrentTime;
		NativeEyeState.CurrentTime = ActorAnimationState.CurrentTime;
		ActorVfxState.CurrentTime = ActorAnimationState.CurrentTime;
		ManualActorAnimationKeyTime = ActorAnimationState.CurrentTime;
		if (trigger)
		{
			TriggerActorAnimationAtOrBefore(ActorAnimationState.CurrentTime);
			PreviewActorGazeAt(ActorAnimationState.CurrentTime);
			PreviewNativeEyeAt(ActorAnimationState.CurrentTime);
		}
	}

	public void SetActorLipCurrentTime(float time, bool trigger)
	{
		ActorLipState.CurrentTime = Math.Clamp(time, 0f, Math.Max(0f, TimelineMath.ActorAnimationDuration(ActorAnimationTimeline)));
		ActorAnimationState.CurrentTime = ActorLipState.CurrentTime;
		ActorGazeState.CurrentTime = ActorLipState.CurrentTime;
		NativeEyeState.CurrentTime = ActorLipState.CurrentTime;
		ActorVfxState.CurrentTime = ActorLipState.CurrentTime;
		ManualActorAnimationKeyTime = ActorLipState.CurrentTime;
		if (trigger)
		{
			TriggerActorAnimationAtOrBefore(ActorLipState.CurrentTime);
			PreviewActorGazeAt(ActorLipState.CurrentTime);
			PreviewNativeEyeAt(ActorLipState.CurrentTime);
		}
	}

	public void SelectActorAnimationKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < ActorAnimationTimeline.Keyframes.Count)
		{
			ActorAnimationKeyframe actorAnimationKeyframe = ActorAnimationTimeline.Keyframes[index];
			ActorAnimationState.SelectedKeyframeId = actorAnimationKeyframe.Id;
			if (actorAnimationKeyframe.Blend) ManualBlendAnimationFrame = CloneActorAnimationFrame(actorAnimationKeyframe);
			else manualActorAnimationFrame = CloneActorAnimationFrame(actorAnimationKeyframe);
			ManualActorAnimationKeyTime = actorAnimationKeyframe.Time;
			ActorAnimationState.CurrentTime = actorAnimationKeyframe.Time;
			ActorGazeState.CurrentTime = actorAnimationKeyframe.Time;
			if (preview && ActorLaneEnabled(ActorAnimationTimeline.Binding,AnimationLane(actorAnimationKeyframe)))
			{
				if (actorAnimationKeyframe.Blend) ApplyManualBlendAnimation(); else ApplyManualActorAnimation();
			}
		}
	}

	public void SelectActorLipKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < ActorAnimationTimeline.LipKeyframes.Count)
		{
			ActorLipKeyframe actorLipKeyframe = ActorAnimationTimeline.LipKeyframes[index];
			ActorLipState.SelectedKeyframeId = actorLipKeyframe.Id;
			manualActorLipFrame = CloneActorLipFrame(actorLipKeyframe);
			ActorLipState.CurrentTime = actorLipKeyframe.Time;
			ActorAnimationState.CurrentTime = actorLipKeyframe.Time;
			ActorGazeState.CurrentTime = actorLipKeyframe.Time;
			ManualActorAnimationKeyTime = actorLipKeyframe.Time;
			if (preview)
			{
				ApplyManualActorLip();
			}
		}
	}

	public void PlayActor()
	{
		if (IsMirrorBindingReserved(ActorTimeline.Binding)) return;
		cameraReleasedForTransport = false;
		if (ActorTimeline.Keyframes.Count != 0)
		{
			if (IsDirectorPlaying || pausedPlayback?.Director == true) StopDirectorPlayback(keepWorldPreview: false);
			if (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) StopActorWorkspacePlayback();
			if (IsActorPlaying || pausedPlayback?.Actor == true) StopActorPlayback();
			StopActorRecord();
			BeginRootPlaybackHold();
			rootPlaybackBinding = CloneBinding(ActorTimeline.Binding);
			rootPlaybackActorId = SelectedActorWorkspaceEntry is { } owner && SameSceneBinding(owner.Binding, rootPlaybackBinding) ? owner.Id : null;
			if (SyncCameraWithActorPlayback)
			{
				StopCameraPlayback();
				EnsureExperimentalCameraForSynchronizedActorPlayback();
			}
			float max = TimelineMath.ActorDuration(ActorTimeline);
			actorPlaybackTime = Math.Clamp(ActorState.CurrentTime, 0f, max);
			ActorState.CurrentTime = actorPlaybackTime;
			ActorPreviewTime = actorPlaybackTime;
			rootPlaybackOwnsCamera = CanApplySynchronizedActorCamera && !cameraDriver.IsFreeCameraEnabled &&
				!IsCameraRecording && HasEnabledCameraPlayback;
			PreviewActorAt(actorPlaybackTime);
			if (SyncCameraWithActorPlayback && !CanApplySynchronizedActorCamera) ApplyCameraDofAtTime(CameraTimeForActorRootTime(actorPlaybackTime));
			if (DrivesRootAnimation)
			{
				if (SelectedActorWorkspaceEntry is { } selected && RootPlaybackOwns(selected))
					ReleaseActorBoneKeyPreview(selected, actorPlaybackTime);
				TriggerActorAnimationAtOrBefore(ActorAnimationTimeline, rootPlaybackBinding, actorPlaybackTime);
				SetRenderedTakesCompleted(rootPlaybackBinding, false);
			}
			IsActorPlaying = true;
			scrubbingBoneTracks = false;
			PublishBonePreview();
		}
	}

	private bool DrivesRootAnimation => SyncActorAnimationWithActorPlayback && rootPlaybackBinding != null &&
		!HasSeparateAnimationPlayback(rootPlaybackBinding) && !IsGroupPlaybackBinding(rootPlaybackBinding);

	private bool RootPlaybackOwns(TimelineActorEntity actor) => rootPlaybackBinding != null &&
		(rootPlaybackActorId == null || actor.Id == rootPlaybackActorId) && SameSceneBinding(rootPlaybackBinding, actor.Binding);

	private bool TryGetRootPlaybackTimelines(out ActorTimeline root, out ActorAnimationTimeline animation)
	{
		root = ActorTimeline;
		animation = ActorAnimationTimeline;
		if (rootPlaybackBinding == null) return false;
		if (rootPlaybackActorId == null) return SameSceneBinding(rootPlaybackBinding, root.Binding);
		var owner = ActorWorkspaceEntries.FirstOrDefault(actor => actor.Id == rootPlaybackActorId);
		if (owner == null || !RootPlaybackOwns(owner)) return false;
		if (owner.Id != SelectedActorWorkspaceEntry?.Id)
		{
			root = owner.RootTimeline;
			animation = owner.AnimationTimeline;
		}
		return true;
	}

	public void StopActorPlayback() => StopActorPlayback(null);

	private void StopActorPlayback(ActorBinding? preserveAnimation, bool keepCamera = false, bool resetAnimationAtEnd = false)
	{
		bool wasPlaying = IsActorPlaying || pausedPlayback?.Actor == true;
		var binding = rootPlaybackBinding ?? ActorTimeline.Binding;
		bool animationStillPlaying = HasSeparateAnimationPlayback(binding) || IsGroupPlaybackBinding(binding);
		if (wasPlaying)
		{
			if (!animationStillPlaying)
			{
				ReleaseStoppedActorTransport(binding);
				if (SyncActorAnimationWithActorPlayback) MarkRenderedTakesCompleted(binding);
			}
			if (!keepCamera && SyncCameraWithActorPlayback) ReleaseDofOutput();
		}
		if (rootPlaybackOwnsCamera && !keepCamera) FinishCameraOutput(restoreFree: false);
		rootPlaybackOwnsCamera = false;
		if (pausedPlayback is { Actor: true } paused) FinishPlaybackStop(paused with { Actor = false });
		IsActorPlaying = false;
		if (resetAnimationAtEnd && !animationStillPlaying) StopManualAnimationLoop(binding);
		if ((SyncActorAnimationWithActorPlayback || resetAnimationAtEnd) && !animationStillPlaying && !IsMirrorBindingReserved(binding) &&
			(preserveAnimation == null || !SameSceneBinding(preserveAnimation, binding)))
		{
			if (wasPlaying)
			{
				actorAnimationDriver.TryReset(binding);
				ReleasePlaybackGaze(binding);
				parameterDriver?.Reset(binding);
				ResetNativeEyeForBinding(binding);
			}
			else ResetActorAnimationState(keepLiveGaze: true);
		}
		rootPlaybackBinding = null;
		rootPlaybackActorId = null;
		EndPlaybackHold(ref rootPlaybackHoldId);
		if (wasPlaying && !animationStillPlaying) ResetRacePlayback(binding);
	}

	public void ResetActorRootState()
	{
		if (!string.IsNullOrWhiteSpace(ActorTimeline.Binding.Name) || ActorTimeline.Binding.GameObjectId != 0L || ActorTimeline.Binding.ObjectIndex != 0)
		{
			actorDriver.TryReset(ActorTimeline.Binding);
		}
		foreach (TimelineActorEntity actorWorkspaceEntry in ActorWorkspaceEntries)
		{
			if (actorWorkspaceEntry.TryGetCapability<ResetCapability>(out var capability))
			{
				capability.Reset(actorDriver, actorAnimationDriver);
			}
		}
		actorDriver.ResetAll();
        CancelAppearanceRootRestores();
	}

	private bool EnsureManualRootActorBinding()
	{
		if (SelectedActorWorkspaceEntry is { } selected)
		{
			if (actorDriver.CurrentBinding == null || !SameActorBinding(actorDriver.CurrentBinding, selected.Binding)) BindActor(selected.Binding);
			return actorDriver.CurrentBinding != null && SameActorBinding(actorDriver.CurrentBinding, selected.Binding);
		}
		if (actorDriver.CurrentBinding == null) BindCurrentActor();
		return actorDriver.CurrentBinding != null;
	}

	public bool ResetCurrentActorRoot()
	{
		if (IsDirectorPlaying) StopDirectorPlayback();
		if (IsActorWorkspacePlaying) StopActorWorkspacePlayback();
		if (IsActorPlaying) StopActorPlayback();
		if (!EnsureManualRootActorBinding()) return false;
		var binding = actorDriver.CurrentBinding;
		if (binding == null) return false;
		bool restored = actorDriver.TryReset(binding);
        if(restored)CancelAppearanceRootRestores(binding);
		bool read = ReadCurrentActorToManual();
		return restored && read;
	}

	public bool ReadCurrentActorToManual()
	{
		if (!EnsureManualRootActorBinding()) return false;
		if (!actorDriver.TryRead(out ActorRootKeyframe frame))
		{
			return false;
		}
		frame.Time = ManualActorKeyTime;
		manualActorFrame = frame;
		return true;
	}

	public bool ApplyManualActor()
	{
		if (!EnsureManualRootActorBinding()) return false;
		if (actorDriver.CurrentBinding == null || IsMirrorBindingReserved(actorDriver.CurrentBinding))
		{
			return false;
		}
		ActorRootKeyframe actorRootKeyframe = CloneActorFrame(manualActorFrame);
		actorRootKeyframe.Time = ManualActorKeyTime;
		return actorDriver.TryApply(actorDriver.CurrentBinding, actorRootKeyframe);
	}

	public void AddManualActorKeyframe()
	{
		if (TryGetActorEditorBinding(out var binding)) ActorTimeline.Binding = binding;
		ActorRootKeyframe actorRootKeyframe = CloneActorFrame(manualActorFrame);
		actorRootKeyframe.IncomingBend = Vector2.Zero;
		actorRootKeyframe.IncomingTangents = null;
		actorRootKeyframe.Position -= ActorTimeline.AuthoredPositionOffset;
		actorRootKeyframe.Time = EnsureUniqueActorTime(Math.Max(0f, ManualActorKeyTime));
		actorRootKeyframe.Id = NewKeyframeId();
		ActorTimeline.Keyframes.Add(actorRootKeyframe);
		SortActorTimeline();
		SelectActorKeyframeById(actorRootKeyframe.Id, ActorState.PreviewOnSelect);
	}

	public void OverwriteManualActorKeyframe(int index)
	{
		if (TryGetActorEditorBinding(out var binding)) ActorTimeline.Binding = binding;
		ActorRootKeyframe actorRootKeyframe = CloneActorFrame(manualActorFrame);
		actorRootKeyframe.Position -= ActorTimeline.AuthoredPositionOffset;
		actorRootKeyframe.IncomingBend = Vector2.Zero;
		actorRootKeyframe.IncomingTangents = null;
		actorRootKeyframe.Time = Math.Max(0f, ManualActorKeyTime);
		if (index >= 0 && index < ActorTimeline.Keyframes.Count)
		{
			actorRootKeyframe.Id = ActorTimeline.Keyframes[index].Id;
			actorRootKeyframe.IncomingBend = ActorTimeline.Keyframes[index].IncomingBend;
			ActorTimeline.Keyframes[index] = actorRootKeyframe;
		}
		else
		{
			actorRootKeyframe.Id = NewKeyframeId();
			ActorTimeline.Keyframes.Add(actorRootKeyframe);
		}
		SortActorTimeline();
		SelectActorKeyframeById(actorRootKeyframe.Id, ActorState.PreviewOnSelect);
	}

	public void OverwriteManualActorKeyframeAtTime()
	{
		if (TryGetActorEditorBinding(out var binding)) ActorTimeline.Binding = binding;
		ActorRootKeyframe frame = CloneActorFrame(manualActorFrame);
		frame.Position -= ActorTimeline.AuthoredPositionOffset;
		frame.IncomingBend = Vector2.Zero;
		frame.IncomingTangents = null;
		frame.Time = Math.Max(0f, ManualActorKeyTime);
		int num = FindClosestTimedKey(ActorTimeline.Keyframes, frame.Time);
		if (num >= 0)
		{
			frame.Id = ActorTimeline.Keyframes[num].Id;
			frame.Time = ActorTimeline.Keyframes[num].Time;
			frame.IncomingBend = ActorTimeline.Keyframes[num].IncomingBend;
			ActorTimeline.Keyframes[num] = frame;
		}
		else
		{
			frame.Id = NewKeyframeId();
			ActorTimeline.Keyframes.Add(frame);
		}
		SortActorTimeline();
		SelectActorKeyframeById(frame.Id, ActorState.PreviewOnSelect);
	}

	public void LoadActorKeyframeToManual(int index)
	{
		if (index >= 0 && index < ActorTimeline.Keyframes.Count)
		{
			manualActorFrame = CloneActorFrame(ActorTimeline.Keyframes[index]);
			manualActorFrame.Position += ActorTimeline.AuthoredPositionOffset;
			ManualActorKeyTime = manualActorFrame.Time;
			ActorState.CurrentTime = manualActorFrame.Time;
			ActorPreviewTime = manualActorFrame.Time;
		}
	}

	public void DeleteActorKeyframe(int index)
	{
		if (index >= 0 && index < ActorTimeline.Keyframes.Count)
		{
			ForgetGroupMember("root", ActorTimeline.Keyframes[index].Id);
			ActorTimeline.Keyframes.RemoveAt(index);
			ActorTimeline.Duration = TimelineMath.ActorDuration(ActorTimeline);
			SyncActorStateDuration();
		}
	}

	public void DeleteActorKeyframes(IEnumerable<int> indexes)
	{
		foreach (int item in from x in indexes.Distinct()
			orderby x descending
			select x)
		{
			if (item >= 0 && item < ActorTimeline.Keyframes.Count)
			{
				ForgetGroupMember("root", ActorTimeline.Keyframes[item].Id);
				ActorTimeline.Keyframes.RemoveAt(item);
			}
		}
		ActorTimeline.Duration = TimelineMath.ActorDuration(ActorTimeline);
		SyncActorStateDuration();
	}

	public void ClearActorTimeline()
	{
		StopActorPlayback();
		ActorTimeline = new ActorTimeline
		{
			TrajectoryColor = ActorTimeline.TrajectoryColor,
			Binding = (actorDriver.CurrentBinding ?? new ActorBinding())
		};
		ActorState.CurrentTime = 0f;
		ActorState.Duration = 0f;
		ActorState.SelectedKeyframeId = null;
		ActorPreviewTime = 0f;
	}

	public void ClearCurrentActorRootTrack()
	{
		if (IsActorWorkspaceRecording) StopActorWorkspaceRecord();
		StopActorPlayback();
		StopActorWorkspacePlayback();
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.RootTimeline = new ActorTimeline
			{
				TrajectoryColor = selectedActorWorkspaceEntry.RootTimeline.TrajectoryColor,
				Binding = CloneBinding(selectedActorWorkspaceEntry.Binding)
			};
			ActorTimeline = CloneActorTimeline(selectedActorWorkspaceEntry.RootTimeline);
		}
		else
		{
			ActorTimeline = new ActorTimeline
			{
				TrajectoryColor = ActorTimeline.TrajectoryColor,
			Binding = (actorDriver.CurrentBinding ?? new ActorBinding())
			};
		}
		ActorState.CurrentTime = 0f;
		ActorState.Duration = 0f;
		ActorState.SelectedKeyframeId = null;
		ActorPreviewTime = 0f;
		ManualActorKeyTime = 0f;
		SyncActorWorkspaceDuration();
	}

	public bool PreviewActorAt(float time)
	{
		ActorPreviewTime = Math.Max(0f, time);
		ActorState.CurrentTime = ActorPreviewTime;
		float num = TimelineMath.ActorDuration(ActorTimeline);
		if (num <= 0f)
		{
			return false;
		}
		ActorRootKeyframe actorRootKeyframe = TimelineMath.Sample(ActorTimeline, Math.Min(ActorPreviewTime, num));
		actorRootKeyframe.Time = Math.Min(ActorPreviewTime, num);
		manualActorFrame = CloneActorFrame(actorRootKeyframe);
		ManualActorKeyTime = actorRootKeyframe.Time;
		bool flag = !ActorLaneEnabled(ActorTimeline.Binding,"root") || actorDriver.TryApply(ActorTimeline.Binding, actorRootKeyframe);
		if (flag && CanApplySynchronizedActorCamera)
		{
			ApplyCameraAtTime(CameraTimeForActorRootTime(ActorPreviewTime), ActorPreviewTime);
		}
		return flag;
	}

	public void SetActorCurrentTime(float time, bool evaluate)
	{
		ActorState.CurrentTime = Math.Clamp(time, 0f, Math.Max(0f, TimelineMath.ActorDuration(ActorTimeline)));
		ActorPreviewTime = ActorState.CurrentTime;
		ManualActorKeyTime = ActorState.CurrentTime;
		if (evaluate)
		{
			PreviewActorAt(ActorState.CurrentTime);
		}
	}

	public void AddActorKeyframeAtCurrentTime()
	{
		ManualActorKeyTime = ActorState.CurrentTime;
		AddManualActorKeyframe();
	}

	public void OverwriteActorKeyframeAtCurrentTime()
	{
		ManualActorKeyTime = ActorState.CurrentTime;
		OverwriteManualActorKeyframeAtTime();
	}

	public void OverwriteSelectedActorKeyframe()
	{
		int num = FindSelectedActorIndex();
		if (num >= 0)
		{
			OverwriteManualActorKeyframe(num);
		}
	}

	public void DeleteSelectedActorKeyframe()
	{
		int num = FindSelectedActorIndex();
		if (num >= 0)
		{
			DeleteActorKeyframe(num);
			ActorState.SelectedKeyframeId = null;
		}
	}

	public void SelectPreviousActorKeyframe()
	{
		int num = FindSelectedActorIndex();
		if (num < 0)
		{
			num = ActorTimeline.Keyframes.Count;
		}
		SelectActorKeyframe(Math.Max(0, num - 1), ActorState.PreviewOnSelect);
	}

	public void SelectNextActorKeyframe()
	{
		int num = FindSelectedActorIndex();
		SelectActorKeyframe(Math.Min(ActorTimeline.Keyframes.Count - 1, num + 1), ActorState.PreviewOnSelect);
	}

	public void MoveSelectedActorKeyframeTime(float time)
	{
		int num = FindSelectedActorIndex();
		if (num >= 0)
		{
			string id = ActorTimeline.Keyframes[num].Id;
			ActorTimeline.Keyframes[num].Time = Math.Max(0f, time);
			SortActorTimeline();
			SelectActorKeyframeById(id, ActorState.PreviewOnSelect);
		}
	}

	public void SelectActorKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < ActorTimeline.Keyframes.Count)
		{
			ActorRootKeyframe actorRootKeyframe = ActorTimeline.Keyframes[index];
			ActorState.SelectedKeyframeId = actorRootKeyframe.Id;
			if (IsActorRecording || IsActorWorkspaceRecording) return;
			LoadActorKeyframeToManual(index);
			if (preview && ActorLaneEnabled(ActorTimeline.Binding,"root"))
			{
				ApplyManualActor();
			}
		}
	}

	private void UpdateCameraRecording(float deltaSeconds)
	{
		if (deltaSeconds > FrameworkGapThresholdSeconds)
		{
			CameraRecordingFrameworkGaps++;
			CameraRecordingLongestFrameworkGap = Math.Max(CameraRecordingLongestFrameworkGap, deltaSeconds);
		}
		cameraRecordElapsedTime += deltaSeconds * CameraPlaybackScale;
		cameraRecordTime = cameraRecordStartTime + cameraRecordElapsedTime;
		// The camera file can start at zero while the scene cursor continues from the punch-in time.
		if (!IsDirectorPlaying && pausedPlayback?.Director != true &&
			!IsActorWorkspaceRecording && !IsActorRecording && !IsActorAnimationRecording)
			SetDirectorRecordingDisplayTime(cameraRecordDirectorStartTime + ToDirectorCameraTime(cameraRecordElapsedTime));
		CaptureDofRecording(cameraRecordTime);
		if (TryReadCameraRecordingFrame(out var frame)) AppendRecordedCameraSample(frame);
		else CameraRecordingMissedFrames++;
	}

	private void AppendRecordedCameraSample(CameraKeyframe frame)
	{
		frame.Time = cameraRecordTime;
		frame.Kind = CameraKeyframeKind.Recorded;
		frame.Interpolation = KeyframeInterpolationMode.Curve;
		if (!AppendRecordedCameraKey(frame)) return;
		CameraState.CurrentTime = CameraPreviewTime = frame.Time;
		CameraState.Duration = frame.Time;
		if (cameraRecordIncludesLens) RecordCameraLensKeyframe(frame, force: true);
	}

	private bool AppendRecordedCameraKey(CameraKeyframe frame)
	{
		if (lastCameraKeyframe != null && frame.Time <= lastCameraKeyframe.Time) return false;
		frame.Id = NewKeyframeId();
		CameraTimeline.Keyframes.Add(frame);
		lastCameraKeyframe = frame;
		CameraTimeline.Duration = frame.Time;
		return true;
	}

	private void UpdateActorRecording(float deltaSeconds)
	{
		var measure = BeginRootRecordingUpdateMeasure();
		if (measure.Diagnostics == null)
		{
			UpdateActorRecordingCore(deltaSeconds);
			return;
		}
		try { UpdateActorRecordingCore(deltaSeconds); }
		finally { EndRootRecordingUpdateMeasure(measure); }
	}

	private bool WorkspaceRecordingEnded(string actorId) =>
		workspaceRootRecordingStates.TryGetValue(actorId, out var state) && state.Ended;

	private void FinishRecordingsForRemovedActors(IReadOnlyCollection<TimelineActorEntity> removed)
	{
		// Finalize while the removed actors are still in the workspace. The last
		// participant also ends the camera session started by this recording.
		foreach (var actor in removed) FinishRecordingForActor(actor);
		if (!IsActorWorkspaceRecording || actorWorkspaceRecordingEntityIds == null) return;

		foreach (var actor in removed)
		{
			if (!actorWorkspaceRecordingEntityIds.Remove(actor.Id)) continue;
			if (workspaceRootRecordingStates.Remove(actor.Id, out var rootState))
				CommitLastRootSample(actor.RootTimeline, rootState);
			lastActorWorkspaceRecordKeyframes.Remove(actor.Id);
			lastActorWorkspaceAnimationKeyframes.Remove(actor.Id);
			lastActorWorkspaceGazeKeyframes.Remove(actor.Id);
			pendingWorkspaceGaze.Remove(actor.Id);
			if (parameterWorkspace) parameterTakes.RemoveAll(take => take.Actor == actor);
			for (int i = workspaceEyeTakes.Count - 1; i >= 0; i--)
			{
				var take = workspaceEyeTakes[i];
				if (take.Actor != actor) continue;
				if (take.OwnsDriver) take.Driver.Dispose();
				workspaceEyeTakes.RemoveAt(i);
			}
		}
	}

	private void FinishRecordingForActor(TimelineActorEntity actor)
	{
		if (nativeBoneRecording && nativeBoneRecordActorId == actor.Id)
			CancelNativeBoneRecord("录制角色已移除或重新绑定", publishPreview: false);
		if (IsActorRecording && singleRootRecordOwner == actor) StopActorRecord(sampleFinal: false);
		if (IsActorAnimationRecording && singleAnimationRecordOwner == actor) StopActorAnimationRecord(sampleFinal: false);
		if (!IsActorWorkspaceRecording || !workspaceRootRecordingStates.TryGetValue(actor.Id, out var state) || state.Ended) return;
		state.Ended = true;
		state.ContinuityWarning = true;
		if (state.DiagnosticsEnabled) state.BindingChanges++;
		if (workspaceRootRecordingStates.Values.All(s => s.Ended))
			StopActorWorkspaceRecord(sampleFinal: false);
	}

	private TimelineActorEntity? RecordingOwner(ActorBinding binding) =>
		SelectedActorWorkspaceEntry is { } role && SameSceneBinding(role.Binding, binding) ? role : null;

	private bool RecordingOwnerInEditor(TimelineActorEntity? owner, ActorBinding binding, ActorBinding editorBinding) =>
		(owner == null || owner == SelectedActorWorkspaceEntry) && SameRootRecordingBinding(binding, editorBinding);

	private bool TryReadSingleRoot(RootRecordingState state, bool inEditor, out ActorRootKeyframe frame)
	{
		var previous = actorDriver.CurrentBinding;
		if (previous != null && SameRootRecordingBinding(state.Binding, previous))
			return TryReadRootRecordingSample(state, state.Binding, actorRecordTime, bindActor: false, out frame);
		if (inEditor || previous == null)
			return TryReadRootRecordingSample(state, state.Binding, actorRecordTime, bindActor: true, out frame);
		// The root driver's read target is shared with the editor. Restore the actor the user is inspecting.
		try { return TryReadRootRecordingSample(state, state.Binding, actorRecordTime, bindActor: true, out frame); }
		finally { actorDriver.TryBindActor(previous); }
	}

	private void UpdateActorRecordingCore(float deltaSeconds)
	{
		actorRecordTime += deltaSeconds * ActorRootPlaybackScale;
		float displayTime = ToDirectorActorRootTime(actorRecordTime);
		SetDirectorRecordingDisplayTime(displayTime);
		if (actorRootRecordingState is not { } state) return;
		if (rootOwnsGazeRecording) UpdateSingleActorGazeRecording(state.Binding, ActorAnimationTimelineTimeFromDirector(displayTime));
		bool inEditor = RecordingOwnerInEditor(singleRootRecordOwner, state.Binding, ActorTimeline.Binding);
		var timeline = inEditor ? ActorTimeline : singleRootRecordOwner?.RootTimeline;
		if (timeline == null || !TryReadSingleRoot(state, inEditor, out var frame)) return;
		if (inEditor)
		{
			ManualActorKeyTime = frame.Time;
			manualActorFrame = CloneActorFrame(frame);
		}
		if (AppendRootMotionSamples(state, timeline, lastActorKeyframe, frame,
			    inEditor ? singleRootRecordOwner?.RootTimeline : null) is { } kept)
		{
			lastActorKeyframe = kept;
			if (inEditor) SyncActorStateDuration();
		}
		ActorRecordingStatus = $"正在录制角色：{state.Binding.Name}，{actorRecordTime:0.000}s，关键帧 {timeline.Keyframes.Count}。";
	}

	private void UpdateActorWorkspaceRecording(float deltaSeconds)
	{
		var measure = BeginRootRecordingUpdateMeasure();
		if (measure.Diagnostics == null)
		{
			UpdateActorWorkspaceRecordingCore(deltaSeconds);
			return;
		}
		try { UpdateActorWorkspaceRecordingCore(deltaSeconds); }
		finally { EndRootRecordingUpdateMeasure(measure); }
	}

	private void UpdateActorWorkspaceRecordingCore(float deltaSeconds)
	{
		actorWorkspaceRecordTime += deltaSeconds;
		float rootTime = ActorRootTimelineTimeFromDirector(actorWorkspaceRecordTime);
		float animationTime = ActorAnimationTimelineTimeFromDirector(actorWorkspaceRecordTime);
		CaptureWorkspaceEyeRecording(animationTime);
		CaptureParameterRecording(animationTime);
		SetDirectorRecordingDisplayTime(actorWorkspaceRecordTime);
		List<TimelineActorEntity> list = GetActorWorkspaceRecordingEntries().ToList();
		int num = 0;
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		var editorRootBinding = actorDriver.CurrentBinding;
		try
		{
			foreach (TimelineActorEntity item in list)
			{
				if (!workspaceRootRecordingStates.TryGetValue(item.Id, out var rootState) || rootState.Ended) continue;
				if (TryReadRootRecordingSample(rootState, item.Binding, rootTime,
					bindActor: true, out ActorRootKeyframe frame))
				{
					num++;
					frame.Interpolation = KeyframeInterpolationMode.Smooth;
					if (selectedActorWorkspaceEntry?.Id == item.Id)
					{
						ActorState.CurrentTime = frame.Time;
						ActorPreviewTime = frame.Time;
						ManualActorKeyTime = frame.Time;
						manualActorFrame = CloneActorFrame(frame);
					}
					lastActorWorkspaceRecordKeyframes.TryGetValue(item.Id, out var previousKey);
					if (previousKey == null)
					{
						ReplaceWorkspaceRootSuffix(item.RootTimeline, frame);
						item.RootTimeline.Binding = CloneBinding(item.Binding);
					}
					if (AppendRootMotionSamples(rootState, item.RootTimeline, previousKey, frame) is { } kept)
						lastActorWorkspaceRecordKeyframes[item.Id] = kept;
				}
				if (SyncActorAnimationWithActorRecording)
				{
					UpdateActorWorkspaceAnimationRecording(item, animationTime);
				}
				if (pendingWorkspaceGaze.ContainsKey(item.Id))
				{
					UpdateActorWorkspaceGazeRecording(item, animationTime);
				}
			}
		}
		finally { RestoreWorkspaceRecordingRootBinding(editorRootBinding); }
		ActorRecordingStatus = $"同步录制中：本帧根位移 {num}/{list.Count} 个单位，{actorWorkspaceRecordTime:0.000}s。";
		SyncActorWorkspaceRecordingDuration();
	}

	private void RestoreWorkspaceRecordingRootBinding(ActorBinding? editorBinding)
	{
		// The workspace samples several actors with the same driver the viewport uses.
		if (editorBinding != null && (actorDriver.CurrentBinding is not { } current ||
			!SameRootRecordingBinding(editorBinding, current)))
			actorDriver.TryBindActor(editorBinding);
	}

	private void UpdateActorWorkspaceAnimationRecording(TimelineActorEntity entry, float time)
	{
		if (!actorAnimationDriver.TryReadAll(entry.Binding, out var frames) || frames.Count == 0) return;
		var timeline = entry.AnimationTimeline;
		bool first = !lastActorWorkspaceAnimationKeyframes.TryGetValue(entry.Id, out var previous);
		if (previous == null)
		{
			previous = lastActorWorkspaceAnimationKeyframes[entry.Id] = new();
			timeline.Binding = CloneBinding(entry.Binding);
			timeline.Keyframes.RemoveAll(frame => frame.Time >= time);
			timeline.LipKeyframes.RemoveAll(frame => frame.Time >= time);
			timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
		}
		foreach (var sample in frames)
		{
			if (!first && !HasRecordedAnimationChange(previous.GetValueOrDefault(sample.Slot), sample)) continue;
			var frame = CloneActorAnimationFrame(sample);
			frame.Time = time;
			frame.Id = NewKeyframeId();
			previous[frame.Slot] = frame;
			bool clear = !first || frame.ActionTimelineId == 0 && timeline.Keyframes
				.Where(k => k.Slot == frame.Slot && AnimationLane(k) == AnimationLane(frame) && k.Time < time)
				.MaxBy(k => k.Time) is { ActionTimelineId: > 0 };
			AddRecordedAnimationFrame(timeline, frame, clear);
		}
	}

	private void AddRecordedAnimationFrame(ActorAnimationTimeline timeline, ActorAnimationKeyframe frame, bool allowClearMarker)
	{
		if (AnimationLane(frame) == "lip")
		{
			ActorLipKeyframe actorLipKeyframe = CreateLipKeyframeFromAnimation(frame);
			if (ShouldRecordActorLipKeyframe(actorLipKeyframe))
			{
				timeline.LipKeyframes.Add(actorLipKeyframe);
				timeline.Duration = Math.Max(timeline.Duration, actorLipKeyframe.Time);
			}
		}
		else if (ShouldRecordActorAnimationFrame(frame) && (allowClearMarker || frame.ActionTimelineId != 0))
		{
			timeline.Keyframes.Add(frame);
			timeline.Duration = Math.Max(timeline.Duration, frame.Time);
		}
	}

	private void UpdateActorAnimationRecording(float deltaSeconds)
	{
		if (singleAnimationRecordBinding is not { } binding) return;
		actorAnimationRecordTime += deltaSeconds * ActorAnimationPlaybackScale;
		if (!IsActorRecording && !IsActorWorkspaceRecording) SetDirectorRecordingDisplayTime(ToDirectorActorAnimationTime(actorAnimationRecordTime));
		CaptureNativeEyeRecording(actorAnimationRecordTime);
		if (pendingSingleGaze != null) UpdateSingleActorGazeRecording(binding, actorAnimationRecordTime);
		bool inEditor = RecordingOwnerInEditor(singleAnimationRecordOwner, binding, ActorAnimationTimeline.Binding);
		var timeline = inEditor ? ActorAnimationTimeline : singleAnimationRecordOwner?.AnimationTimeline;
		if (timeline == null || !actorAnimationDriver.TryReadAll(binding, out var frames)) return;
		if (inEditor) ManualActorAnimationKeyTime = actorAnimationRecordTime;
		foreach (var sample in frames)
		{
			if (!HasRecordedAnimationChange(lastActorAnimationKeyframes.GetValueOrDefault(sample.Slot), sample)) continue;
			var frame = CloneActorAnimationFrame(sample);
			frame.Time = actorAnimationRecordTime;
			frame.Id = NewKeyframeId();
			lastActorAnimationKeyframes[frame.Slot] = frame;
			AddRecordedAnimationFrame(timeline, frame, allowClearMarker: true);
			if (inEditor)
			{
				if (singleAnimationRecordOwner is { } owner)
					AddRecordedAnimationFrame(owner.AnimationTimeline, CloneActorAnimationFrame(frame), allowClearMarker: true);
				if (AnimationLane(frame) == "lip") manualActorLipFrame = CreateLipKeyframeFromAnimation(frame);
				else if (ShouldRecordActorAnimationFrame(frame)) manualActorAnimationFrame = CloneActorAnimationFrame(frame);
				ActorAnimationState.Duration = timeline.Duration;
				ActorLipState.Duration = timeline.Duration;
			}
		}
	}

	private void UpdateCameraPlayback(float deltaSeconds)
	{
		float previousTime = cameraPlaybackTime;
		cameraPlaybackTime += deltaSeconds * CameraPlaybackScale;
		float num = TimelineMath.CameraDuration(CameraTimeline);
		if (num <= 0f)
		{
			StopCameraPlayback();
			return;
		}
		float num2 = Math.Min(cameraPlaybackTime, num);
		if (CameraTimeline.Keyframes.Count == 0)
		{
			bool applied = ApplyCameraAtTime(num2);
			CameraState.CurrentTime = num2;
			CameraDofState.CurrentTime = num2;
			CameraPreviewTime = num2;
			if (!applied && HasCameraMotionOrLens) StopCameraPlayback();
			else if (cameraPlaybackTime >= num) FinishCameraPlayback();
			return;
		}
		if (TryGetCrossedCameraCutKeyframe(previousTime, num2, out CameraKeyframe frame) && !ApplyCameraTrackSample(frame,false))
		{
			StopCameraPlayback();
			return;
		}
		CameraKeyframe cameraKeyframe = TimelineMath.Sample(CameraTimeline, num2);
		cameraKeyframe.Time = num2;
		ApplyCameraDofAtTime(num2);
		ApplyActorRootFollow(cameraKeyframe, null);
		CameraState.CurrentTime = Math.Min(cameraPlaybackTime, num);
		CameraPreviewTime = CameraState.CurrentTime;
        if (!ApplyCameraTrackSample(cameraKeyframe,false))
		{
			StopCameraPlayback();
		}
		else if (cameraPlaybackTime >= num)
		{
			FinishCameraPlayback();
		}
	}

	private void UpdateActorPlayback(float deltaSeconds)
	{
		if (!TryGetRootPlaybackTimelines(out var root, out var animation))
		{
			StopActorPlayback();
			return;
		}
		float previousTime = actorPlaybackTime;
		actorPlaybackTime += deltaSeconds * ActorRootPlaybackScale;
		float num = TimelineMath.ActorDuration(root);
		if (num <= 0f)
		{
			StopActorPlayback();
			return;
		}
		float time = Math.Min(actorPlaybackTime, num);
		ActorRootKeyframe frame = TimelineMath.Sample(root, time);
		if (rootPlaybackActorId == SelectedActorWorkspaceEntry?.Id)
			ActorPreviewTime = ActorState.CurrentTime = time;
		if (ActorLaneEnabled(rootPlaybackBinding,"root") && !ApplyActorRootAndMount(rootPlaybackBinding, frame))
		{
			StopActorPlayback();
			return;
		}
		if (CanApplySynchronizedActorCamera)
		{
			ApplyCameraAtTime(CameraTimeForActorRootTime(time), time);
		}
		else if (SyncCameraWithActorPlayback)
		{
			ApplyCameraDofAtTime(CameraTimeForActorRootTime(time));
		}
		if (DrivesRootAnimation)
		{
			TriggerActorAnimationEvents(animation, rootPlaybackBinding, previousTime, time);
			ApplyActorAnimationSpeedsAtOrBefore(animation, rootPlaybackBinding, time);
			ApplyActorGazeAtTime(animation, rootPlaybackBinding, time);
		}
		if (actorPlaybackTime >= num)
			StopActorPlayback(preserveAnimation: null, resetAnimationAtEnd: true);
	}

	private void UpdateActorAnimationPlayback(float deltaSeconds)
	{
		if (singleAnimationBinding is not { } binding || SingleAnimationTimeline() is not { } timeline)
		{
			StopActorAnimationPlayback();
			return;
		}
		lastActorAnimationPlaybackTime = actorAnimationPlaybackTime;
		actorAnimationPlaybackTime += deltaSeconds * ActorAnimationPlaybackScale;
		float num = TimelineMath.ActorAnimationDuration(timeline);
		if (num <= 0f)
		{
			// A single key at zero is a valid held state. It was applied at
			// playback start and stays active until the user stops playback.
			if (TimelineMath.HasActorAnimationContent(timeline)) return;
			StopActorAnimationPlayback();
			return;
		}
		float time = Math.Min(actorAnimationPlaybackTime, num);
		if (singleAnimationActorId == null || singleAnimationActorId == SelectedActorWorkspaceEntry?.Id)
			ActorAnimationState.CurrentTime = time;
		TriggerActorAnimationEvents(timeline, binding, lastActorAnimationPlaybackTime, time);
		ApplyActorAnimationSpeedsAtOrBefore(timeline, binding, time);
		ApplyActorGazeAtTime(timeline, binding, time);
		if (actorAnimationPlaybackTime >= num)
		{
			StopActorAnimationPlayback();
		}
	}

	private void UpdateMultiActorAnimationPlayback(float deltaSeconds)
	{
		lastMultiActorAnimationPlaybackTime = multiActorAnimationPlaybackTime;
		multiActorAnimationPlaybackTime += deltaSeconds * ActorAnimationPlaybackScale;
		float duration = MultiActorAnimationState.Duration;
		if (duration <= 0f)
		{
			if (ActorAnimationTracks.Any(track => TimelineMath.HasActorAnimationContent(track.Timeline))) return;
			StopAllActorAnimationPlayback();
			return;
		}
		MultiActorAnimationState.CurrentTime = Math.Min(multiActorAnimationPlaybackTime, duration);
		TriggerAllActorAnimationTracks(lastMultiActorAnimationPlaybackTime, MultiActorAnimationState.CurrentTime);
		ApplyAllActorAnimationTrackSpeedsAtOrBefore(MultiActorAnimationState.CurrentTime);
		ApplyAllActorAnimationTrackGazesAtTime(MultiActorAnimationState.CurrentTime);
		if (multiActorAnimationPlaybackTime >= duration)
		{
			if (LoopAllActorAnimationTracks)
			{
				multiActorAnimationPlaybackTime = 0f;
				lastMultiActorAnimationPlaybackTime = 0f;
				MultiActorAnimationState.CurrentTime = 0f;
				TriggerAllActorAnimationTracksAtOrBefore(0f);
				ApplyAllActorAnimationTrackGazesAtTime(0f);
			}
			else
			{
				StopAllActorAnimationPlayback();
			}
		}
	}

	private void UpdateActorWorkspacePlayback(float deltaSeconds)
	{
		lastActorWorkspacePlaybackTime = actorWorkspacePlaybackTime;
		actorWorkspacePlaybackTime += deltaSeconds * ActorRootPlaybackScale;
		lastActorWorkspaceAnimationPlaybackTime = actorWorkspaceAnimationPlaybackTime;
		actorWorkspaceAnimationPlaybackTime += deltaSeconds * ActorAnimationPlaybackScale;
		float duration = ActorWorkspaceState.Duration;
		if (duration <= 0f)
		{
			// The opening root sample was applied on start. With no elapsed
			// timeline and no action to sustain, release the transport.
			if (GetActorWorkspacePlaybackEntries().Any(entry => TimelineMath.HasActorAnimationContent(entry.AnimationTimeline))) return;
			CompleteActorWorkspacePlayback();
			return;
		}
		bool repeatWorkspace = LoopDirectorPlayback || LoopActorWorkspacePlayback;
		bool independentLoop = !repeatWorkspace && GetActorWorkspacePlaybackEntries().Any(actor => ActorLoopPeriod(actor) > .0005f);
		ActorWorkspaceState.CurrentTime = independentLoop ? actorWorkspacePlaybackTime : Math.Min(actorWorkspacePlaybackTime, duration);
		DirectorCurrentTime = ToDirectorActorRootTime(ActorWorkspaceState.CurrentTime);
		ApplyActorWorkspaceAtTime(ActorWorkspaceState.CurrentTime);
		if (CanApplyActorWorkspaceCamera)
		{
			ApplyCameraAtTime(CameraTimeForActorRootTime(ActorWorkspaceState.CurrentTime), ActorWorkspaceState.CurrentTime);
		}
		else if (SyncCameraWithActorPlayback)
		{
			ApplyCameraDofAtTime(CameraTimeForActorRootTime(ActorWorkspaceState.CurrentTime));
		}
		float animationTime = independentLoop ? actorWorkspaceAnimationPlaybackTime :
			Math.Min(actorWorkspaceAnimationPlaybackTime, ActorAnimationTimelineTimeFromDirector(ToDirectorActorRootTime(duration)));
		TriggerActorWorkspaceAnimations(lastActorWorkspaceAnimationPlaybackTime, animationTime);
		ApplyActorWorkspaceAnimationSpeedsAtOrBefore(animationTime);
		ApplyActorWorkspaceGazeAtTime(animationTime);
		if (independentLoop || !(actorWorkspacePlaybackTime >= duration))
		{
			return;
		}
		if (repeatWorkspace)
		{
			actorWorkspacePlaybackTime = 0f;
			lastActorWorkspacePlaybackTime = 0f;
			actorWorkspaceAnimationPlaybackTime = 0f;
			lastActorWorkspaceAnimationPlaybackTime = 0f;
			ActorWorkspaceState.CurrentTime = 0f;
			DirectorCurrentTime = 0f;
			ResetActorWorkspaceAnimationStates(GetActorWorkspacePlaybackEntries());
			ApplyActorWorkspaceAtTime(0f);
			if (CanApplyActorWorkspaceCamera)
			{
				ApplyCameraAtTime(0f);
			}
			else if (SyncCameraWithActorPlayback)
			{
				ApplyCameraDofAtTime(0f);
			}
			TriggerActorWorkspaceAnimationsAtOrBefore(0f);
			ApplyActorWorkspaceGazeAtTime(0f);
		}
		else CompleteActorWorkspacePlayback();
	}

	private void CompleteActorWorkspacePlayback()
	{
		var independentBindings = GetActorWorkspacePlaybackEntries().Select(actor => actor.Binding)
			.Where(binding => IsGroupPlaybackBinding(binding) || HasSeparateAnimationPlayback(binding)).ToArray();
		StopActorWorkspacePlayback(independentBindings);
	}

	private void UpdateDirectorPlayback(float deltaSeconds)
	{
		// Camera output is bypassed while capturing. The growing take does not extend the scene being watched.
		directorAuthoredEnd = GetDirectorDuration(includeCamera: !IsCameraRecording, out float rootEnd);
		float nextTime = directorPlaybackTime + RoomDirectorAdjustedDelta(deltaSeconds);
		bool crossesUnstartedTail = !LoopDirectorPlayback && directorPlaybackTime < directorAuthoredEnd &&
			nextTime > directorAuthoredEnd && HasUnstartedDirectorTail();
		if (crossesUnstartedTail)
		{
			// Flush authored keys before an unstarted tail can extend this interval.
			AdvanceDirectorInterval(directorAuthoredEnd, rootEnd);
		}
		float directorDuration = Math.Max(directorAuthoredEnd, GetDirectorClipPlaybackEnd(includeUnstarted: LoopDirectorPlayback));
		bool waitingForNativeEnd = !LoopDirectorPlayback && HasPendingDirectorTail(unknownTimingOnly: true);
		if (directorDuration <= 0 && !HasPendingDirectorTail())
		{
			CompleteDirectorPlayback(0);
			return;
		}

		float stopTime = waitingForNativeEnd ? directorDuration + UnmeasuredAnimationTailGraceSeconds : directorDuration;
		roomWorldDirectorDuration = stopTime;
		if (stopTime > 0) nextTime = Math.Min(nextTime, stopTime);
		if (!crossesUnstartedTail || nextTime != directorPlaybackTime)
			AdvanceDirectorInterval(nextTime, rootEnd);
		if (waitingForNativeEnd && directorPlaybackTime >= stopTime)
		{
			CompleteDirectorPlayback(stopTime);
			AnimationScrubWarning = "原生动作未提供可验证的结束时间，已停止时间轴并保留当前画面。";
			return;
		}
		if (directorDuration > 0 && directorPlaybackTime >= directorDuration && (!HasPendingDirectorTail() || LoopDirectorPlayback))
		{
			if (LoopDirectorPlayback)
			{
				directorPlaybackTime = 0f;
				lastDirectorPlaybackTime = 0f;
				directorCameraPlaybackTime = 0f;
				lastDirectorCameraPlaybackTime = 0f;
				directorActorRootPlaybackTime = 0f;
				lastDirectorActorRootPlaybackTime = 0f;
				directorActorAnimationPlaybackTime = 0f;
				lastDirectorActorAnimationPlaybackTime = 0f;
				DirectorCurrentTime = 0f;
				StopReferenceAudio();
				ResetDirectorAnimationAtEnd();
				ApplyDirectorAtTime(0f, 0f, initialTrigger: true);
			}
			else
			{
				CompleteDirectorPlayback(directorDuration);
			}
		}
	}

	private void AdvanceDirectorInterval(float time, float rootEnd)
	{
		lastDirectorPlaybackTime = directorPlaybackTime;
		directorPlaybackTime = time;
		lastDirectorCameraPlaybackTime = directorCameraPlaybackTime;
		lastDirectorActorRootPlaybackTime = directorActorRootPlaybackTime;
		lastDirectorActorAnimationPlaybackTime = directorActorAnimationPlaybackTime;
		if (time != lastDirectorPlaybackTime)
		{
			directorCameraPlaybackTime = CameraTransportTimeFromDirector(time);
			directorActorRootPlaybackTime = ActorRootTimelineTimeFromDirector(time);
			if (time >= ToDirectorActorRootTime(rootEnd))
				directorActorRootPlaybackTime = Math.Max(directorActorRootPlaybackTime, rootEnd);
			directorActorAnimationPlaybackTime = ActorAnimationTimelineTimeFromDirector(time);
		}
		DirectorCurrentTime = time;
		ApplyDirectorAtTime(lastDirectorCameraPlaybackTime, directorCameraPlaybackTime,
			lastDirectorActorRootPlaybackTime, directorActorRootPlaybackTime,
			Math.Min(lastDirectorActorAnimationPlaybackTime, directorActorAnimationPlaybackTime), directorActorAnimationPlaybackTime, initialTrigger: false);
	}

	private void RecordCameraLensKeyframe(CameraKeyframe cameraFrame, bool force = false, bool fovCut = false, bool distanceCut = false)
	{
		CameraLensKeyframe cameraLensKeyframe = new CameraLensKeyframe
		{
			Id = NewKeyframeId(),
			Time = cameraFrame.Time,
			Interpolation = cameraFrame.Interpolation,
			Fov = cameraFrame.Fov,
			Distance = cameraFrame.Distance
		};
		bool flag = false;
		if ((lastCameraFovRecordKeyframe == null || cameraLensKeyframe.Time > lastCameraFovRecordKeyframe.Time) &&
			(force || ShouldKeepCameraFovKeyframe(cameraLensKeyframe)))
		{
			var key = CloneCameraLensFrame(cameraLensKeyframe);
			key.Interpolation = fovCut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth;
			CameraTimeline.FovKeyframes.Add(key);
			lastCameraFovRecordKeyframe = CloneCameraLensFrame(cameraLensKeyframe);
			flag = true;
		}
		if ((lastCameraDistanceRecordKeyframe == null || cameraLensKeyframe.Time > lastCameraDistanceRecordKeyframe.Time) &&
			(force || ShouldKeepCameraDistanceKeyframe(cameraLensKeyframe)))
		{
			var key = CloneCameraLensFrame(cameraLensKeyframe);
			key.Interpolation = distanceCut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth;
			CameraTimeline.DistanceKeyframes.Add(key);
			lastCameraDistanceRecordKeyframe = CloneCameraLensFrame(cameraLensKeyframe);
			flag = true;
		}
		if (flag)
		{
			CameraTimeline.Duration = Math.Max(CameraTimeline.Duration, cameraLensKeyframe.Time);
			CameraLensState.Duration = CameraFovState.Duration = CameraDistanceState.Duration = CameraTimeline.Duration;
		}
	}

	private bool ShouldKeepCameraFovKeyframe(CameraLensKeyframe frame)
	{
		if (lastCameraFovRecordKeyframe == null)
		{
			return true;
		}
		float num = frame.Time - lastCameraFovRecordKeyframe.Time;
		if (num < SmartSettings.MinTimeBetweenKeyframes)
		{
			return false;
		}
		if (!(num >= SmartSettings.MaxTimeBetweenKeyframes))
		{
			return MathF.Abs(frame.Fov - lastCameraFovRecordKeyframe.Fov) >= SmartSettings.FovThreshold;
		}
		return true;
	}

	private bool ShouldKeepCameraDistanceKeyframe(CameraLensKeyframe frame)
	{
		if (lastCameraDistanceRecordKeyframe == null)
		{
			return true;
		}
		float num = frame.Time - lastCameraDistanceRecordKeyframe.Time;
		if (num < SmartSettings.MinTimeBetweenKeyframes)
		{
			return false;
		}
		if (!(num >= SmartSettings.MaxTimeBetweenKeyframes))
		{
			return MathF.Abs(frame.Distance - lastCameraDistanceRecordKeyframe.Distance) >= SmartSettings.PositionThreshold;
		}
		return true;
	}

	private bool ApplyCameraAtTime(float time, float? actorRootTime = null, bool previewDof = false)
	{
		if (IsCameraRecording) return true;
		if (CameraTransportReleased)
			return !previewDof || ApplyCameraDofAtTime(time, preview: true);
		if (!HasCameraMotionOrLens && CameraTimeline.DofKeyframes.Count == 0) return false;
		float num = TimelineMath.CameraDuration(CameraTimeline);
		bool result = ApplyCameraDofAtTime(Math.Min(time, num), preview: previewDof);
		if (cameraDriver.IsFreeCameraEnabled) return true;
        if (CameraTimeline.Keyframes.Count == 0)
        {
            if(IsCameraTrackEnabled("lens")&&(TimelineMath.HasFovTrack(CameraTimeline)||TimelineMath.HasDistanceTrack(CameraTimeline))&&cameraDriver.TryRead(out var live))
            {
                if(TimelineMath.HasFovTrack(CameraTimeline))live.Fov=TimelineMath.SampleFov(CameraTimeline,time);
                if(TimelineMath.HasDistanceTrack(CameraTimeline))live.Distance=TimelineMath.SampleDistance(CameraTimeline,time);
                return ApplyCameraTrackSample(live,!ShouldHoldCameraOverride());
            }
            return result||!IsCameraTrackEnabled("camera");
        }
		CameraKeyframe cameraKeyframe = TimelineMath.Sample(CameraTimeline, Math.Min(time, num));
		cameraKeyframe.Time = Math.Min(time, num);
		ApplyActorRootFollow(cameraKeyframe, actorRootTime ?? ActorRootTimeForCameraTimelineTime(time), includeViewportRootKey: !IsCameraPlaying);
		manualCameraFrame = CloneCameraFrame(cameraKeyframe);
		ManualCameraKeyTime = cameraKeyframe.Time;
        return ApplyCameraTrackSample(cameraKeyframe,!ShouldHoldCameraOverride());
	}

	private void ApplyActorRootFollow(CameraKeyframe sample, float? actorRootTime, CameraFollowSampleCache? follow = null,
		bool includeViewportRootKey = false)
	{
		// Camera-only previews, key selection and playback use the same root-track
		// clock as director playback. Read the live actor only when it has no root keys.
		float rootTime = actorRootTime ?? ActorRootTimeForCameraTimelineTime(sample.Time);
		if (sample.FollowActorRoot && sample.FollowActorBinding != null &&
			TryGetFollowActorRoot(sample.FollowActorBinding, rootTime, out var position, follow, includeViewportRootKey))
		{
			Vector3 vector = position - sample.FollowRootPosition;
			sample.Position += vector;
			sample.LookAt += vector;
			sample.FollowRootPosition = position;
			UpdateCameraAnglesFromLookAt(sample);
		}
	}

	private bool TryGetFollowActorRoot(ActorBinding binding, float? actorRootTime, out Vector3 position, CameraFollowSampleCache? follow = null,
		bool includeViewportRootKey = false)
	{
		position = default;
		if (binding.ObjectIndex == ushort.MaxValue) return false;
		if (actorRootTime.HasValue)
		{
            var tracked = follow?.ReadTrackedActor(this, binding);
            var actor = tracked.HasValue ? tracked.Value.Actor : FindCameraFollowActor(binding);
            if (actor != null)
            {
                if (includeViewportRootKey && actorRootTime.Value == ActorWorkspaceState.CurrentTime && IsViewingRootFrame(actor))
                {
                    position = TimelineMath.SampleRootPosition(ActorTimeline, actorRootTime.Value);
                    return true;
                }
                bool groupOwned = groupActorPlaybacks.TryGetValue(actor.Id, out var group);
                bool outsideSelection = (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) &&
                    actorWorkspacePlaybackEntityIds != null && !actorWorkspacePlaybackEntityIds.Contains(actor.Id);
                if (IsMirrorActorPinned(actor) || actor.RootTimeline.Keyframes.Count == 0 || actor.DisabledTracks.Contains("root") || RecordsActorRoot(actor) ||
                    actor.TryGetCapability<PlaybackCapability>(out var playback) && (!playback.IncludeRootTimeline || !playback.IsEnabled) ||
                    !groupOwned && (outsideSelection || rootPlaybackBinding != null && !RootPlaybackOwns(actor)))
                    return ReadLive(out position);
                float time = actorRootTime.Value;
                if (actor.BoneKeyPreviewTime is { } pinned)
                    time = actor.RootKeyPreviewTime ?? ActorRootTimelineTimeFromDirector(ToDirectorActorAnimationTime(pinned));
                else if (groupOwned) time = group.Time * ActorRootPlaybackScale;
                if (!groupOwned) time = WrapActorRootTime(time, tracked?.Period ?? ActorLoopPeriod(actor));
                position = TimelineMath.SampleRootPosition(actor.RootTimeline, time);
                return true;
            }
			if (SameActorBinding(ActorTimeline.Binding, binding) && ActorTimeline.Keyframes.Count > 0)
			{
				position = TimelineMath.SampleRootPosition(ActorTimeline, actorRootTime.Value);
				return true;
			}
		}
		return ReadLive(out position);

		bool ReadLive(out Vector3 live) => follow == null
			? TryReadActorRootPosition(binding, out live) : follow.ReadLiveRoot(this, binding, out live);
	}

	private TimelineActorEntity FindCameraFollowActor(ActorBinding binding) =>
		ActorWorkspaceEntries.FirstOrDefault(entry => SameActorBinding(entry.Binding, binding));

	private bool ShouldHoldCameraOverride()
	{
		if (!IsCameraPlaying && !IsDirectorPlaying && !IsActorPlaying)
		{
			return IsActorWorkspacePlaying;
		}
		return true;
	}

	private bool TryGetCrossedCameraCutKeyframe(float previousTime, float currentTime, out CameraKeyframe frame)
	{
		frame = new CameraKeyframe();
        if (!IsCameraTrackEnabled("camera") || currentTime < previousTime)
        {
            return false;
        }
		var keys = CameraTimeline.Keyframes;
		int low = 0, high = keys.Count;
		while (low < high)
		{
			int middle = low + (high - low) / 2;
			if (keys[middle].Time <= currentTime) low = middle + 1;
			else high = middle;
		}
		CameraKeyframe? cameraKeyframe = null;
		for (int i = low - 1; i >= 0 && keys[i].Time > previousTime; i--)
		{
			var key = keys[i];
			if (key.Kind != CameraKeyframeKind.Cut && key.Interpolation != KeyframeInterpolationMode.Cut) continue;
			cameraKeyframe = key;
			break;
		}
		if (cameraKeyframe == null)
		{
			return false;
		}
		frame = CloneCameraFrame(cameraKeyframe);
		ApplyActorRootFollow(frame, null);
		if (TimelineMath.HasFovTrack(CameraTimeline))
		{
			frame.Fov = TimelineMath.SampleFov(CameraTimeline, cameraKeyframe.Time);
		}
		if (TimelineMath.HasDistanceTrack(CameraTimeline))
		{
			frame.Distance = TimelineMath.SampleDistance(CameraTimeline, cameraKeyframe.Time);
		}
		return true;
	}

	private void ApplyDirectorAtTime(float previousTime, float currentTime, bool initialTrigger)
	{
		ApplyDirectorAtTime(previousTime, currentTime, previousTime, currentTime, previousTime, currentTime, initialTrigger);
	}

	private void ApplyDirectorAtTime(float previousCameraTime, float cameraTime, float previousActorRootTime, float actorRootTime, float previousActorAnimationTime, float actorAnimationTime, bool initialTrigger)
	{
		ApplyWorldAtTime(DirectorCurrentTime, takeTimelineEnvironment: initialTrigger);
        EvaluateSceneObjects(DirectorCurrentTime,initialTrigger);
		float val = TimelineMath.CameraDuration(CameraTimeline);
		CameraState.CurrentTime = Math.Clamp(cameraTime, 0f, Math.Max(0f, val));
		CameraPreviewTime = CameraState.CurrentTime;
		ManualCameraKeyTime = CameraState.CurrentTime;
		if (IsUsingExperimentalCameraBackend)
		{
			ApplyCameraAtTime(cameraTime, actorRootTime);
		}
		else
		{
			// The native GPose DoF track does not require camera movement hooks.
			ApplyCameraDofAtTime(Math.Min(cameraTime, Math.Max(0f, val)));
		}
		SyncActorWorkspaceDuration(normalizeTracks: false);
		if (ActorWorkspaceEntries.Count > 0)
		{
			ActorWorkspaceState.CurrentTime = Math.Clamp(actorRootTime, 0f, Math.Max(0f, ActorWorkspaceState.Duration));
			ApplyActorWorkspaceAtTime(actorRootTime);
			if (initialTrigger)
			{
				TriggerActorWorkspaceAnimationsAtOrBefore(actorAnimationTime);
			}
			else
			{
				TriggerActorWorkspaceAnimations(previousActorAnimationTime, actorAnimationTime);
			}
			ApplyActorWorkspaceAnimationSpeedsAtOrBefore(actorAnimationTime);
			ApplyActorWorkspaceGazeAtTime(actorAnimationTime);
			return;
		}
		float num = TimelineMath.ActorDuration(ActorTimeline);
		ActorState.CurrentTime = Math.Clamp(actorRootTime, 0f, Math.Max(0f, num));
		ActorPreviewTime = ActorState.CurrentTime;
		ManualActorKeyTime = ActorState.CurrentTime;
		if (num > 0f)
		{
			PreviewActorAt(actorRootTime);
		}
		float val2 = TimelineMath.ActorAnimationDuration(ActorAnimationTimeline);
		ActorAnimationState.CurrentTime = Math.Clamp(actorAnimationTime, 0f, Math.Max(0f, val2));
		ManualActorAnimationKeyTime = ActorAnimationState.CurrentTime;
		if (initialTrigger)
		{
			TriggerActorAnimationAtOrBefore(actorAnimationTime);
		}
		else
		{
			TriggerActorAnimationEvents(previousActorAnimationTime, actorAnimationTime);
		}
		ApplyActorAnimationSpeedsAtOrBefore(ActorAnimationTimeline, GetActorAnimationPlaybackBinding(), actorAnimationTime);
		ActorBinding actorAnimationPlaybackBinding = GetActorAnimationPlaybackBinding();
		if (actorAnimationPlaybackBinding != null)
		{
			ApplyActorGazeAtTime(ActorAnimationTimeline, actorAnimationPlaybackBinding, actorAnimationTime);
		}
	}

	private static CameraKeyframe CloneCameraFrame(CameraKeyframe frame)
	{
		return new CameraKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Kind = frame.Kind,
			ArcOffsetHorizontal = frame.ArcOffsetHorizontal,
			ArcOffsetVertical = frame.ArcOffsetVertical,
			Interpolation = frame.Interpolation,
			Position = frame.Position,
			LookAt = frame.LookAt,
			HorizontalRotation = frame.HorizontalRotation,
			VerticalRotation = frame.VerticalRotation,
			Roll = frame.Roll,
			Fov = frame.Fov,
			Distance = frame.Distance,
			FollowActorRoot = frame.FollowActorRoot,
			FollowActorBinding = ((frame.FollowActorBinding == null) ? null : CloneBinding(frame.FollowActorBinding)),
			FollowRootPosition = frame.FollowRootPosition,
			TrimmedIncomingCurve = frame.TrimmedIncomingCurve,
			IncomingTangents = frame.IncomingTangents,
			IncomingOrbit = frame.IncomingOrbit
		};
	}

	private static ActorRootKeyframe CloneActorFrame(ActorRootKeyframe frame)
	{
		return new ActorRootKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Interpolation = frame.Interpolation,
			Position = frame.Position,
			Rotation = frame.Rotation,
			ModelRotation = frame.ModelRotation,
			IncomingBend = frame.IncomingBend,
			IncomingTangents = frame.IncomingTangents,
			Mount = frame.Mount
		};
	}

	private bool ApplyActorRootAndMount(ActorBinding binding, ActorRootKeyframe frame)
	{
		if (!actorDriver.TryApply(binding, frame)) return false;
		if (frame.Mount is { IsValid: true } mount && actorSpawnDriver?.Owns(binding) == true)
			actorSpawnDriver.TryApplyMountFrame(binding, mount);
		return true;
	}

	private static ActorAnimationKeyframe CloneActorAnimationFrame(ActorAnimationKeyframe frame)
	{
		return new ActorAnimationKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Slot = frame.Slot,
			ActionTimelineId = frame.ActionTimelineId,
			Speed = frame.Speed,
			Blend = frame.Blend,
			Interrupt = frame.Interrupt
		};
	}

	private static ActorLipKeyframe CreateLipKeyframeFromAnimation(ActorAnimationKeyframe frame)
	{
		return new ActorLipKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Preset = ActorLipPresets.NameFromActionTimelineId(frame.ActionTimelineId),
			ActionTimelineId = frame.ActionTimelineId,
			Speed = frame.Speed
		};
	}

	private static ActorLipKeyframe CloneActorLipFrame(ActorLipKeyframe frame)
	{
		return new ActorLipKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Preset = frame.Preset,
			ActionTimelineId = frame.ActionTimelineId,
			Speed = frame.Speed
		};
	}

	private static CameraLensKeyframe CloneCameraLensFrame(CameraLensKeyframe frame)
	{
		return new CameraLensKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Interpolation = frame.Interpolation,
			Fov = frame.Fov,
			Distance = frame.Distance
		};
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
			ObjectIndex = binding.ObjectIndex,
			NativeAddress = binding.NativeAddress,
			LocalEntityGeneration = binding.LocalEntityGeneration
		};
	}

	public bool HasActorWorkspaceBinding(ActorBinding binding)
	{
		return FindSceneActorEntry(binding)!=null;
	}

	private static bool SameActorBinding(ActorBinding left, ActorBinding right)
	{
		if (left.Source != right.Source)
		{
			return false;
		}
		// GPose/local copies can share IDs, names and model data. Distinct known
		// object-table slots must remain distinct timeline/follow targets.
		if ((left.ObjectIndex != 0 || !string.IsNullOrEmpty(left.ObjectKind)) && (right.ObjectIndex != 0 || !string.IsNullOrEmpty(right.ObjectKind)) && left.ObjectIndex != right.ObjectIndex) return false;
		if (left.GameObjectId is not (0 or 0xE0000000) && right.GameObjectId is not (0 or 0xE0000000))
		{
			return left.GameObjectId == right.GameObjectId;
		}
		if (left.EntityId is not (0 or 0xE0000000) && right.EntityId is not (0 or 0xE0000000))
		{
			return left.EntityId == right.EntityId;
		}
		if (left.ObjectIndex == right.ObjectIndex && left.ObjectIndex != 0)
		{
			return true;
		}
		if (left.DataId != 0 && left.DataId == right.DataId)
		{
			return string.Equals(left.Name, right.Name, StringComparison.Ordinal);
		}
		return false;
	}

	private static ActorTimeline CloneActorTimeline(ActorTimeline timeline)
	{
		return new ActorTimeline
		{
			Version = timeline.Version,
			Duration = timeline.Duration,
			Binding = CloneBinding(timeline.Binding),
			AuthoredPositionOffset = timeline.AuthoredPositionOffset,
			TrajectoryColor = timeline.TrajectoryColor,
			Keyframes = timeline.Keyframes.Select(CloneActorFrame).ToList(),
			AnimationEvents = timeline.AnimationEvents.Select((AnimationEventMarker marker) => new AnimationEventMarker
			{
				Time = marker.Time,
				Type = marker.Type,
				Payload = marker.Payload
			}).ToList()
		};
	}

	private static ActorAnimationTimeline CloneActorAnimationTimeline(ActorAnimationTimeline timeline)
	{
		return new ActorAnimationTimeline
		{
			Version = timeline.Version,
			Duration = timeline.Duration,
			Binding = CloneBinding(timeline.Binding),
			Keyframes = timeline.Keyframes.Select(CloneActorAnimationFrame).ToList(),
			LipKeyframes = timeline.LipKeyframes.Select(CloneActorLipFrame).ToList(),
			GazeKeyframes = timeline.GazeKeyframes.Select(CloneActorGazeFrame).ToList(),

			NativeEyeKeyframes = timeline.NativeEyeKeyframes.Select(CloneNativeEye).ToList(),
			ParameterKeyframes = timeline.ParameterKeyframes.Select(k => k.Clone()).ToList(),
			RaceKeyframes = timeline.RaceKeyframes.Select(k => k.Clone()).ToList(),
			BoneTracks = timeline.BoneTracks.Select(track => track.Clone()).ToList(),
			RenderedBoneTakes = timeline.RenderedBoneTakes.Select(static take => take with { }).ToList(),
			VfxEvents = timeline.VfxEvents.Select(CloneActorVfxFrame).ToList(),
			EyeLeadSeconds = timeline.EyeLeadSeconds
		};
	}

	private static CameraTimeline CloneCameraTimeline(CameraTimeline timeline)
	{
		return new CameraTimeline
		{
			Version = timeline.Version,
            DisabledTracks = new(timeline.DisabledTracks ?? new()),
			Duration = timeline.Duration,
			RouteColor = timeline.RouteColor,
			Keyframes = timeline.Keyframes.Select(CloneCameraFrame).ToList(),
			LensKeyframes = timeline.LensKeyframes.Select(CloneCameraLensFrame).ToList(),
			FovKeyframes = timeline.FovKeyframes.Select(CloneCameraLensFrame).ToList(),
			DistanceKeyframes = timeline.DistanceKeyframes.Select(CloneCameraLensFrame).ToList(),
			DofKeyframes = timeline.DofKeyframes.Select(CloneCameraDofFrame).ToList()
		};
	}

	private SceneProjectFile BuildSceneProject(bool captureLiveAppearance = true, bool includeRoomPlacements = true)
	{
		List<TimelineActorEntity> list = ActorWorkspaceEntries.Where(actor => !IsTransientRoomActor(actor)).ToList();
		CameraTimeline cameraTimeline = AuthoredCameraClone(CameraTimeline);
		var world = WorldTimeline.Clone();
		if (includeRoomPlacements && ReadConfirmedRoomSky is { } readSky) world.CustomSkyEnabled = readSky();
		SceneProjectFile sceneProjectFile = new SceneProjectFile
		{
			ProjectName = Path.GetFileNameWithoutExtension(SceneProjectPath),
			Duration = 0f,
			Camera = cameraTimeline,
			World = world,
			AudioReference = ArchiveReferenceAudio(),
            SceneObjects = SceneObjectsArchive(includeRoomPlacements, list),
			Director = new SceneDirectorSettings
			{
				CurrentTime = DirectorCurrentTime,
				PlaybackSpeed = PlaybackSpeed,
				CameraPlaybackSpeed = CameraPlaybackSpeed,
				ActorRootPlaybackSpeed = ActorRootPlaybackSpeed,
				ActorAnimationPlaybackSpeed = ActorAnimationPlaybackSpeed,
				SyncPlaybackSpeedWithCamera = SyncPlaybackSpeedWithCamera,
				SyncPlaybackSpeedWithActorRoot = SyncPlaybackSpeedWithActorRoot,
				SyncPlaybackSpeedWithActorAnimation = SyncPlaybackSpeedWithActorAnimation,
				LoopDirectorPlayback = LoopDirectorPlayback,
				ResetAnimationOnDirectorEnd = ResetAnimationOnDirectorEnd,
				LoopActorWorkspacePlayback = LoopActorWorkspacePlayback,
				SyncCameraWithActorPlayback = SyncCameraWithActorPlayback,
				SyncActorAnimationWithActorPlayback = SyncActorAnimationWithActorPlayback,
				CameraBreathingOverlayEnabled = CameraBreathingOverlayEnabled,
				CameraBreathingSpeed = CameraBreathingSpeed,
				CameraBreathingStrength = CameraBreathingStrength
			}
		};
		for (int i = 0; i < list.Count; i++)
		{
			TimelineActorEntity timelineActorEntity = list[i];
			bool captureEditor = !captureLiveAppearance && ReferenceEquals(timelineActorEntity, SelectedActorWorkspaceEntry);
			var animation = AuthoredAnimationClone(captureEditor ? ActorAnimationTimeline : timelineActorEntity.AnimationTimeline);
			foreach (var gaze in animation.GazeKeyframes)
			{
				if (gaze.NativeMode != 1 || gaze.NativeTargetId == 0) continue;
				// Recompute the role whenever a concrete target exists; retaining an
				// old role would silently retarget an edited gaze on the next import.
				gaze.TargetActorSlot = 0;
				var matches = list.Select((actor, index) => new { actor, index })
					.Where(item => GazeTargetMatches(item.actor.Binding,gaze.NativeTargetId)).ToList();
				if (matches.Count == 1) gaze.TargetActorSlot = matches[0].index + 1;
			}
			sceneProjectFile.Actors.Add(new SceneActorSlot
			{
				ActorSlot = i + 1,
				RoleLabel = timelineActorEntity.DisplayName,DisabledTracks=timelineActorEntity.DisabledTracks.ToArray(),Visible=timelineActorEntity.Visible,GroupName=timelineActorEntity.GroupName,GroupCollapsed=timelineActorEntity.GroupCollapsed,GroupVisible=timelineActorEntity.GroupVisible,
				LoopPlayback = timelineActorEntity.LoopPlayback, LoopDuration = timelineActorEntity.LoopDuration,
				SavedBindingMetadata = CloneBinding(timelineActorEntity.Binding),
				IndependentOffHand = timelineActorEntity.IndependentOffHand,
                Appearance=captureLiveAppearance ? CaptureAppearanceForArchive(timelineActorEntity) : timelineActorEntity.SavedAppearance?.Clone(),
                VirtualActor=actorSpawnDriver?.Owns(timelineActorEntity.Binding)==true,
				RootTimeline = AuthoredRootClone(captureEditor ? ActorTimeline : timelineActorEntity.RootTimeline),
				AnimationTimeline = animation
			});
		}
		sceneProjectFile.KeyGroups = ArchiveTimelineKeyGroups(list);
		foreach (CameraKeyframe keyframe in cameraTimeline.Keyframes.Where((CameraKeyframe frame) => frame.FollowActorRoot && frame.FollowActorBinding != null))
		{
			int num = list.FindIndex((TimelineActorEntity actor) => SameActorBinding(actor.Binding, keyframe.FollowActorBinding));
			if (num >= 0)
			{
				sceneProjectFile.CameraActorLinks.Add(new SceneCameraActorLink
				{
					CameraKeyframeId = keyframe.Id,
					ActorSlot = num + 1
				});
			}
		}
		return sceneProjectFile;
	}

	private SceneProjectImportResult ApplySceneProject(SceneProjectFile project, string projectPath, SceneProjectSections sections,
		IReadOnlyList<TimelineKeyGroup> groups)
	{
		bool importActors = sections.HasFlag(SceneProjectSections.Actors);
		bool importCamera = sections.HasFlag(SceneProjectSections.Camera);
		var importedActors = importActors ? project.Actors : [];
        var originalSlots=ActorWorkspaceEntries.Select((actor,index)=>(actor,index)).ToDictionary(pair=>pair.index+1,pair=>pair.actor);
        // A row can remain after its real player has left the scene. Treat that
        // binding as a missing slot rather than applying data to a dead identity.
        var slots=originalSlots.Where(pair=>appearanceDriver==null||appearanceDriver.TryRead(pair.Value.Binding,out _)||actorSpawnDriver?.Owns(pair.Value.Binding)==true).ToDictionary(pair=>pair.Key,pair=>pair.Value);
        int created = 0;
        var reboundActorIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var saved in importedActors.Where(actor => !slots.ContainsKey(actor.ActorSlot)).OrderBy(actor => actor.ActorSlot))
        {
            originalSlots.TryGetValue(saved.ActorSlot, out var stale);
            var actor = SpawnVirtualActor(copySelected: false, replace: stale);
            if (actor == null) continue;
            if (stale != null) reboundActorIds.Add(actor.Id);
            actor.DisplayName = saved.RoleLabel;
            slots[saved.ActorSlot] = actor;
            created++;
        }
        // Already present rows keep their ordinals. Sparse imports use the
        // archive-to-live map without moving unrelated actors.
        var replacedActors = importedActors.Where(actor => slots.ContainsKey(actor.ActorSlot))
            .Select(actor => slots[actor.ActorSlot].Id);
        var replacedSceneIds = sceneObjects.Where(entry => sections.HasFlag(SceneObjectProjectSection(entry)))
            .Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);

        var list = ActorWorkspaceEntries;
        var liveSlots = list.Select((actor, index) => (actor, slot: index + 1))
            .ToDictionary(pair => pair.actor, pair => pair.slot);
        var failedAppearance=new List<int>();
		if (importCamera) CameraTimeline = CloneCameraTimeline(project.Camera);
		bool importWorld = sections.HasFlag(SceneProjectSections.World);
		bool applyImportedSkyMode = importWorld && (WorldTimeline.CustomSkyEnabled.HasValue || project.World.CustomSkyEnabled.HasValue);
		if (importWorld) WorldTimeline = project.World.Clone();
		if (sections.HasFlag(SceneProjectSections.Audio)) LoadReferenceAudio(project.AudioReference, projectPath);
		Dictionary<string, int> dictionary = project.CameraActorLinks.GroupBy((SceneCameraActorLink link) => link.CameraKeyframeId, StringComparer.Ordinal).ToDictionary((IGrouping<string, SceneCameraActorLink> group) => group.Key, (IGrouping<string, SceneCameraActorLink> group) => group.First().ActorSlot, StringComparer.Ordinal);
		int num = 0;
		foreach (CameraKeyframe item in importCamera ? CameraTimeline.Keyframes.Where(frame => frame.FollowActorRoot) : [])
		{
			if (dictionary.TryGetValue(item.Id, out var value) && slots.TryGetValue(value,out var followActor))
			{
				item.FollowActorBinding = CloneBinding(followActor.Binding);
				num++;
			}
			else if (item.FollowActorBinding != null)
			{
				item.FollowActorRoot = false;
				item.FollowActorBinding = null;
			}
		}
		List<int> list2 = new List<int>();
		int num2 = 0;
		foreach (SceneActorSlot item2 in importedActors.OrderBy(slot => slot.ActorSlot))
		{
			if(!slots.TryGetValue(item2.ActorSlot,out var timelineActorEntity))
			{
				list2.Add(item2.ActorSlot);
				continue;
			}
			if(!string.IsNullOrWhiteSpace(item2.RoleLabel))RenameActorWorkspaceEntry(timelineActorEntity.Id,item2.RoleLabel);
			timelineActorEntity.LoopPlayback = item2.LoopPlayback || project.Director.LoopActorWorkspacePlayback;
			timelineActorEntity.LoopDuration = item2.LoopDuration;
			timelineActorEntity.DisabledTracks=(item2.DisabledTracks??System.Array.Empty<string>()).ToHashSet(System.StringComparer.Ordinal);timelineActorEntity.GroupName=item2.GroupName??"";timelineActorEntity.GroupCollapsed=item2.GroupCollapsed;timelineActorEntity.GroupVisible=item2.GroupVisible;
			timelineActorEntity.IndependentOffHand = item2.IndependentOffHand;
			SetActorVisibility(timelineActorEntity.Id,item2.Visible);
			timelineActorEntity.RootTimeline = CloneActorTimeline(item2.RootTimeline);
			timelineActorEntity.AnimationTimeline = CloneActorAnimationTimeline(item2.AnimationTimeline);
			foreach (var gaze in timelineActorEntity.AnimationTimeline.GazeKeyframes)
			{
				if (gaze.NativeMode != 1 || gaze.TargetActorSlot <= 0) continue;
				var target = slots.GetValueOrDefault(gaze.TargetActorSlot);
				if (target != null) gaze.TargetActorSlot = liveSlots[target];
				else if (gaze.TargetActorSlot <= list.Count) gaze.TargetActorSlot = 0;
				gaze.NativeTargetId = target == null ? 0 : GazeTargetId(target.Binding);
			}
			timelineActorEntity.RootTimeline.Binding = CloneBinding(timelineActorEntity.Binding);
			timelineActorEntity.AnimationTimeline.Binding = CloneBinding(timelineActorEntity.Binding);
			if(!ApplyArchivedAppearance(timelineActorEntity,item2.Appearance))failedAppearance.Add(item2.ActorSlot);
			num2++;
		}
		if (sections.HasFlag(SceneProjectSections.Director))
		{
			var director = project.Director;
			SyncPlaybackSpeedWithCamera = director.SyncPlaybackSpeedWithCamera;
			SyncPlaybackSpeedWithActorRoot = director.SyncPlaybackSpeedWithActorRoot;
			SyncPlaybackSpeedWithActorAnimation = director.SyncPlaybackSpeedWithActorAnimation;
			PlaybackSpeed = director.PlaybackSpeed;
			CameraPlaybackSpeed = director.CameraPlaybackSpeed;
			ActorRootPlaybackSpeed = director.ActorRootPlaybackSpeed;
			ActorAnimationPlaybackSpeed = director.ActorAnimationPlaybackSpeed;
			LoopDirectorPlayback = director.LoopDirectorPlayback;
			ResetAnimationOnDirectorEnd = director.ResetAnimationOnDirectorEnd;
			LoopActorWorkspacePlayback = false; // legacy group setting is migrated to per-target loop flags
			SyncCameraWithActorPlayback = director.SyncCameraWithActorPlayback;
			SyncActorAnimationWithActorPlayback = director.SyncActorAnimationWithActorPlayback;
			CameraBreathingOverlayEnabled = director.CameraBreathingOverlayEnabled;
			CameraBreathingSpeed = director.CameraBreathingSpeed;
			CameraBreathingStrength = director.CameraBreathingStrength;
		}
		if (reboundActorIds.Count > 0) RebindWorkspaceGazeRoles();
		if (importActors) LoadSelectedWorkspaceEntryToEditors();
		SyncCameraStateDuration();
		SyncActorWorkspaceDuration();
		if (sections.HasFlag(SceneProjectSections.Director))
			SetDirectorCurrentTime(Math.Max(0f, project.Director.CurrentTime), evaluate: false);
		if (!sections.HasFlag(SceneProjectSections.Effects)) RetargetSceneEffects(reboundActorIds);
		ImportSceneProjectObjects(project, sections, slots);
		if (applyImportedSkyMode)
		{
			StopDirectWorld();
			ApplyWorldAtTime(DirectorCurrentTime);
			ManualWorld = timelineWorldFrame is { } frame
				? WorldTimeline.CloneKey(frame) : new() { ApplyWeather = false };
			ManualWorld.Time = DirectorCurrentTime;
			SelectedWorldKeyId = null;
			HasWorldKeyDraft = false;
			ReadCurrentWorld();
			RefreshSceneSkyLayers();
		}
		if (sections == SceneProjectSections.All)
		{
			var declaredSlots = importedActors.Where(actor => slots.ContainsKey(actor.ActorSlot))
				.ToDictionary(actor => actor.ActorSlot, actor => slots[actor.ActorSlot]);
			RestoreSceneKeyGroups(groups, declaredSlots);
		}
		else
			RebaseTimelineHistory(sections, replacedActors, replacedSceneIds, originalSlots.Count != 0);
		return new SceneProjectImportResult
		{
			ProjectActorCount = project.Actors.Count,
			CurrentActorCount = list.Count,
			ImportedActorCount = num2,
			RemappedCameraActorLinks = num,
			MissingActorSlots = list2,CreatedVirtualActors=created,FailedAppearanceSlots=failedAppearance
		};
	}

	private static string TimelineKeyId(string track, string id)
	{
		return track + ":" + id;
	}

	private void PushTimelineUndoSnapshot(bool clearRedo = true, bool includeWorkspace = false, string? actorScope = null,
		WorkspaceEditKind workspaceKind = WorkspaceEditKind.Tracks) =>
		PushEditorUndoSnapshot(CreateTimelineEditSnapshot(includeWorkspace, actorScope, workspaceKind), clearRedo);

	private void RewriteTimelineHistory(Func<EditorUndoSnapshot, EditorUndoSnapshot?> rewrite)
	{
		var undo = timelineUndoStack.Select(rewrite).OfType<EditorUndoSnapshot>().ToArray();
		var redo = timelineRedoStack.Reverse().Select(rewrite).OfType<EditorUndoSnapshot>().ToArray();
		timelineUndoStack.Clear();
		timelineUndoStack.AddRange(undo);
		timelineRedoStack.Clear();
		foreach (var snapshot in redo) timelineRedoStack.Push(snapshot);
	}

	private void PushEditorUndoSnapshot(EditorUndoSnapshot snapshot, bool clearRedo)
	{
		timelineUndoStack.Add(snapshot);
		while (timelineUndoStack.Count > TimelineHistoryCapacity)
		{
			timelineUndoStack.RemoveAt(0);
		}
		if (clearRedo)
		{
			timelineRedoStack.Clear();
		}
	}

	private TimelineEditSnapshot CreateTimelineEditSnapshot(bool includeWorkspace = false, string? actorScope = null,
		WorkspaceEditKind workspaceKind = WorkspaceEditKind.Tracks)
	{
		string? editor = SelectedActorWorkspaceEntry?.Id;
		string? owner = actorScope ?? editor;
		var draftOwner = includeWorkspace ? actorScope : owner;
		string? FindOwner(ActorBinding binding) => editor ?? ActorWorkspaceEntries.FirstOrDefault(actor => SameActorBinding(actor.Binding, binding))?.Id;
		return new TimelineEditSnapshot(AuthoredCameraClone(CameraTimeline), AuthoredRootClone(ActorTimeline), AuthoredAnimationClone(ActorAnimationTimeline), includeWorkspace || owner != null ? CreateWorkspaceEditSnapshot(includeWorkspace ? actorScope : owner, workspaceKind) : null, WorldTimeline.Clone(), sceneObjects.Select(x => x.Clone()).ToList(), timelineKeyGroups.Select(group => group.Clone()).ToList(),
			ActorWorkspaceEntries.Where(actor => draftOwner == null || actor.Id == draftOwner).Select(CaptureBoneDraftHistory).ToArray(), ReferenceAudio, FindOwner(ActorTimeline.Binding), FindOwner(ActorAnimationTimeline.Binding));
	}

	private void RestoreTimelineEditSnapshot(TimelineEditSnapshot snapshot)
	{
		bool skyModeChanged = WorldTimeline.CustomSkyEnabled != snapshot.World.CustomSkyEnabled;
		WorldTimeline = snapshot.World.Clone();
		if (snapshot.Workspace != null)
		{
			StopTimelineForEdit();
			RestoreWorkspaceEditSnapshot(snapshot.Workspace);
		}
		CameraTimeline = CloneCameraTimeline(snapshot.CameraTimeline);
		ActorTimeline = CloneActorTimeline(snapshot.ActorTimeline);
		ActorAnimationTimeline = CloneActorAnimationTimeline(snapshot.ActorAnimationTimeline);
		if (snapshot.Workspace != null && SelectedActorWorkspaceEntry is { } selected)
		{
			ActorTimeline = CloneActorTimeline(selected.RootTimeline);
			ActorAnimationTimeline = CloneActorAnimationTimeline(selected.AnimationTimeline);
		}
		var sceneOwner = SelectedSceneObjectId;
		var sceneKey = SelectedSceneTransformKeyId;
		RestoreSceneObjects(snapshot.SceneObjects);
		if (skyModeChanged)
		{
			RefreshSceneSkyLayers();
			ApplyWorldOutput();
		}
		if (sceneKey != null && SelectedSceneObject is { } entry && entry.Id == sceneOwner &&
		    entry.Keys.Any(key => key.Id == sceneKey && AtScenePlayhead(key.Time)))
			selectedSceneTransformKeyId = sceneKey;
		timelineKeyGroups.Clear();
		timelineKeyGroups.AddRange(snapshot.KeyGroups.Select(group => group.Clone()));
		RestoreReferenceAudio(snapshot.AudioReference);
		AfterTimelineBulkEdit();
		RestoreDraftsFromTimelineHistory(snapshot.BoneDrafts);
	}

	private void AfterTimelineBulkEdit(bool membershipChanged = true)
	{
		if (membershipChanged) NormalizeImportedTimelineKeyGroups();
		SortCameraTimeline();
		SortActorTimeline();
		SortActorAnimationTimeline();
		CameraState.SelectedKeyframeId = null;
		CameraLensState.SelectedKeyframeId = null;
		CameraFovState.SelectedKeyframeId = null;
		CameraDistanceState.SelectedKeyframeId = null;
		CameraDofState.SelectedKeyframeId=null;
		ActorState.SelectedKeyframeId = null;
		ActorAnimationState.SelectedKeyframeId = null;
		ActorLipState.SelectedKeyframeId = null;
		ActorGazeState.SelectedKeyframeId = null;
		NativeEyeState.SelectedKeyframeId = null;
        ActorRaceState.SelectedKeyframeId=null;
		SyncCameraStateDuration();
		SyncActorStateDuration();
		SyncActorAnimationStateDuration();
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			selectedActorWorkspaceEntry.RootTimeline = CloneActorTimeline(ActorTimeline);
			selectedActorWorkspaceEntry.AnimationTimeline = CloneActorAnimationTimeline(ActorAnimationTimeline);
			selectedActorWorkspaceEntry.RootTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			selectedActorWorkspaceEntry.AnimationTimeline.Binding = CloneBinding(selectedActorWorkspaceEntry.Binding);
			SyncActorWorkspaceDuration();
		}
	}

	private static bool SameActor(ActorBinding a, ActorBinding b)
	{
		if (a.GameObjectId is not 0 and not 0xE0000000 && b.GameObjectId is not 0 and not 0xE0000000)
		{
			return a.GameObjectId == b.GameObjectId;
		}
		if (a.EntityId is not 0 and not 0xE0000000 && b.EntityId is not 0 and not 0xE0000000)
		{
			return a.EntityId == b.EntityId;
		}
		if (a.ObjectIndex == b.ObjectIndex && a.DataId == b.DataId)
		{
			return string.Equals(a.Name, b.Name, StringComparison.Ordinal);
		}
		return false;
	}

	private static string NewKeyframeId()
	{
		return Guid.NewGuid().ToString("N");
	}

	private static Vector3 RotateAroundY(Vector3 value, float radians)
	{
		float num = MathF.Sin(radians);
		float num2 = MathF.Cos(radians);
		return new Vector3(value.X * num2 + value.Z * num, value.Y, (0f - value.X) * num + value.Z * num2);
	}

	private static Vector3 RotateVerticalOrbit(Vector3 value, float radians)
	{
		float num = value.Length();
		if (num <= 0.0001f)
		{
			return value;
		}
		float x = MathF.Sqrt(value.X * value.X + value.Z * value.Z);
		float x2 = MathF.Atan2(value.X, value.Z);
		float x3 = MathF.Atan2(value.Y, x) + radians;
		float num2 = MathF.Cos(x3) * num;
		return new Vector3(MathF.Sin(x2) * num2, MathF.Sin(x3) * num, MathF.Cos(x2) * num2);
	}

	private static float CalculateDollyZoomFov(float startFov, float startDistance, float endDistance)
	{
		if (startDistance <= 0.0001f || endDistance <= 0.0001f)
		{
			return startFov;
		}
		float num = Math.Clamp(MathF.Abs(startFov), 0.05f, 2.8f);
		return Math.Clamp(2f * MathF.Atan(startDistance / endDistance * MathF.Tan(num * 0.5f)), 0.05f, 2.8f);
	}

	private void AddActorFollowingCameraMotionPreset(CameraMotionPreset preset, CameraKeyframe start, ActorBinding followBinding, Vector3 startRoot, float startTime, float endTime, float distance, float orbitDegrees)
	{
		float num = Math.Max(0.0001f, endTime - startTime);
		Vector3 vector = start.Position - startRoot;
		Vector3 vector2 = startRoot - start.Position;
		float num2 = vector2.Length();
		Vector3 vector3 = ((num2 > 0.0001f) ? (vector2 / num2) : Vector3.UnitZ);
		Vector3 value = Vector3.Cross(vector3, Vector3.UnitY);
		value = ((value.LengthSquared() > 1E-06f) ? Vector3.Normalize(value) : Vector3.UnitX);
		float num3 = orbitDegrees * (float)Math.PI / 180f;
		List<float> cameraPresetFollowSampleTimes = GetCameraPresetFollowSampleTimes(followBinding, startTime, endTime);
		List<CameraKeyframe> list = new List<CameraKeyframe>(cameraPresetFollowSampleTimes.Count);
		var follow = new CameraFollowSampleCache();
		foreach (float item in cameraPresetFollowSampleTimes)
		{
			float num4 = Math.Clamp((item - startTime) / num, 0f, 1f);
			if (!TryGetFollowActorRoot(followBinding, ActorRootTimeForCameraTimelineTime(item), out var position, follow))
			{
				position = startRoot;
			}
			CameraKeyframe cameraKeyframe = CloneCameraFrame(start);
			cameraKeyframe.Time = item;
			cameraKeyframe.Id = NewKeyframeId();
			cameraKeyframe.Kind = CameraKeyframeKind.Smooth;
			cameraKeyframe.Interpolation = KeyframeInterpolationMode.Smooth;
			cameraKeyframe.FollowActorRoot = true;
			cameraKeyframe.FollowActorBinding = CloneBinding(followBinding);
			cameraKeyframe.FollowRootPosition = position;
			cameraKeyframe.LookAt = position;
			Vector3 vector4 = vector;
			switch (preset)
			{
			case CameraMotionPreset.OrbitLeft:
				vector4 = RotateAroundY(vector, (0f - num3) * num4);
				break;
			case CameraMotionPreset.OrbitRight:
				vector4 = RotateAroundY(vector, num3 * num4);
				break;
			case CameraMotionPreset.OrbitUp:
				vector4 = RotateVerticalOrbit(vector, num3 * num4);
				break;
			case CameraMotionPreset.OrbitDown:
				vector4 = RotateVerticalOrbit(vector, (0f - num3) * num4);
				break;
			case CameraMotionPreset.DollyIn:
				vector4 += vector3 * Math.Min(distance * num4, Math.Max(0f, num2 - 0.05f));
				break;
			case CameraMotionPreset.DollyOut:
				vector4 -= vector3 * distance * num4;
				break;
			case CameraMotionPreset.CraneUp:
				vector4 += Vector3.UnitY * distance * num4;
				break;
			case CameraMotionPreset.CraneDown:
				vector4 -= Vector3.UnitY * distance * num4;
				break;
			case CameraMotionPreset.TruckLeft:
				vector4 -= value * distance * num4;
				break;
			case CameraMotionPreset.TruckRight:
				vector4 += value * distance * num4;
				break;
			case CameraMotionPreset.PanLeft:
				cameraKeyframe.LookAt = position + vector + RotateAroundY(vector2, num3 * num4);
				break;
			case CameraMotionPreset.PanRight:
				cameraKeyframe.LookAt = position + vector + RotateAroundY(vector2, (0f - num3) * num4);
				break;
			case CameraMotionPreset.DollyZoomIn:
			{
				float num6 = Math.Min(distance * num4, Math.Max(0f, num2 - 0.05f));
				vector4 += vector3 * num6;
				cameraKeyframe.Fov = CalculateDollyZoomFov(start.Fov, num2, Math.Max(0.05f, num2 - num6));
				break;
			}
			case CameraMotionPreset.DollyZoomOut:
			{
				float num5 = distance * num4;
				vector4 -= vector3 * num5;
				cameraKeyframe.Fov = CalculateDollyZoomFov(start.Fov, num2, num2 + num5);
				break;
			}
			}
			cameraKeyframe.Position = position + vector4;
			UpdateCameraAnglesFromLookAt(cameraKeyframe);
			list.Add(cameraKeyframe);
		}
		if (list.Count == 0)
		{
			return;
		}
		list[0].Id = start.Id;
		list[0].Kind = start.Kind;
		list[0].Interpolation = start.Interpolation;
		PushTimelineUndoSnapshot();
		foreach (CameraKeyframe frame in list)
		{
			int num7 = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - frame.Time) < 0.0005f);
			if (num7 >= 0)
			{
				frame.Id = CameraTimeline.Keyframes[num7].Id;
				CameraTimeline.Keyframes[num7] = frame;
			}
			else
			{
				CameraTimeline.Keyframes.Add(frame);
			}
		}
		CameraKeyframe cameraKeyframe2 = list[list.Count - 1];
		if ((uint)(preset - 13) <= 1u)
		{
			UpsertCameraPresetFov(startTime, start.Fov, endTime, cameraKeyframe2.Fov);
		}
		if (CameraBreathingOverlayEnabled) ApplyPresetBreathing(startTime, endTime);
		manualCameraFrame = CloneCameraFrame(cameraKeyframe2);
		ManualCameraKeyTime = cameraKeyframe2.Time;
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe2.Id, CameraState.PreviewOnSelect);
		AdvanceAfterCameraPreset(cameraKeyframe2.Time);
	}

	private void AddHandheldCameraMotionPreset(CameraKeyframe start, ActorBinding? followBinding, Vector3 startRoot, float startTime, float endTime, float distance)
	{
		Math.Max(0.0001f, endTime - startTime);
		bool flag = followBinding != null;
		Vector3 vector = (flag ? (start.Position - startRoot) : Vector3.Zero);
		float swaySpeed = Math.Clamp(CameraBreathingSpeed, 0.1f, 4f);
		float amplitude = Math.Clamp(distance * 0.0125f, 0.004f, 0.18f) * Math.Clamp(CameraBreathingStrength, 0.05f, 3f);
		List<float> list = (flag ? GetCameraPresetFollowSampleTimes(followBinding, startTime, endTime) : GetUniformCameraPresetSampleTimes(startTime, endTime));
		List<CameraKeyframe> list2 = new List<CameraKeyframe>(list.Count);
		var follow = flag ? new CameraFollowSampleCache() : null;
		foreach (float item in list)
		{
			float num6 = item - startTime;
			float val = Math.Clamp(num6 / 0.25f, 0f, 1f);
			float val2 = Math.Clamp((endTime - item) / 0.25f, 0f, 1f);
			float num7 = Math.Min(val, val2);
			Vector3 position = startRoot;
			if (flag && !TryGetFollowActorRoot(followBinding, ActorRootTimeForCameraTimelineTime(item), out position, follow))
			{
				position = startRoot;
			}
			Vector3 vector4 = (flag ? (position + vector) : start.Position);
			Vector3 vector5 = (flag ? position : start.LookAt);
			CameraKeyframe cameraKeyframe = CloneCameraFrame(start);
			cameraKeyframe.Id = NewKeyframeId();
			cameraKeyframe.Time = item;
			cameraKeyframe.Kind = CameraKeyframeKind.Smooth;
			cameraKeyframe.Interpolation = KeyframeInterpolationMode.Smooth;
			cameraKeyframe.Position = vector4;
			cameraKeyframe.LookAt = vector5;
			ApplyCameraSway(cameraKeyframe, num6 * swaySpeed, num7 * amplitude);
			cameraKeyframe.FollowActorRoot = flag;
			cameraKeyframe.FollowActorBinding = (flag ? CloneBinding(followBinding) : null);
			cameraKeyframe.FollowRootPosition = (flag ? position : default(Vector3));
			UpdateCameraAnglesFromLookAt(cameraKeyframe);
			list2.Add(cameraKeyframe);
		}
		if (list2.Count == 0)
		{
			return;
		}
		list2[0].Id = start.Id;
		list2[0].Kind = start.Kind;
		list2[0].Interpolation = start.Interpolation;
		PushTimelineUndoSnapshot();
		foreach (CameraKeyframe frame in list2)
		{
			int num14 = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => Math.Abs(x.Time - frame.Time) < 0.0005f);
			if (num14 >= 0)
			{
				frame.Id = CameraTimeline.Keyframes[num14].Id;
				CameraTimeline.Keyframes[num14] = frame;
			}
			else
			{
				CameraTimeline.Keyframes.Add(frame);
			}
		}
		CameraKeyframe cameraKeyframe2 = list2[list2.Count - 1];
		manualCameraFrame = CloneCameraFrame(cameraKeyframe2);
		ManualCameraKeyTime = cameraKeyframe2.Time;
		SortCameraTimeline();
		SelectCameraKeyframeById(cameraKeyframe2.Id, CameraState.PreviewOnSelect);
		AdvanceAfterCameraPreset(cameraKeyframe2.Time);
	}

	private List<float> GetUniformCameraPresetSampleTimes(float startTime, float endTime)
	{
		float num = Math.Max(0f, endTime - startTime);
		float num2 = Math.Max(0.1f * CameraPlaybackScale, num / 600f);
		List<float> list = new List<float> { startTime, endTime };
		for (float num3 = startTime + num2; num3 < endTime - 0.0005f; num3 += num2)
		{
			AddCameraPresetSampleTime(list, num3);
		}
		list.Sort();
		return list;
	}

	private void AdvanceAfterCameraPreset(float endTime)
	{
		SetDirectorCurrentTime(ToDirectorCameraTime(endTime) + 0.1f, evaluate: false);
	}

	private float CameraTimeForActorRootTime(float rootTime) => CameraTimelineTimeFromDirector(ToDirectorActorRootTime(rootTime));

	private float ActorRootTimeForCameraTimelineTime(float cameraTime)
	{
		return ActorRootTimelineTimeFromDirector(ToDirectorCameraTime(cameraTime));
	}

	private List<float> GetCameraPresetFollowSampleTimes(ActorBinding followBinding, float startTime, float endTime)
	{
		var times = GetUniformCameraPresetSampleTimes(startTime, endTime);
		ActorTimeline actorTimeline = ActorWorkspaceEntries.FirstOrDefault((TimelineActorEntity entry) => SameActorBinding(entry.Binding, followBinding))?.RootTimeline;
		if (actorTimeline == null && SameActorBinding(ActorTimeline.Binding, followBinding))
		{
			actorTimeline = ActorTimeline;
		}
		if (actorTimeline == null) return times;
		var merged = new SortedSet<float>(times);
		foreach (ActorRootKeyframe keyframe in actorTimeline.Keyframes)
		{
			float time = CameraTimeForActorRootTime(keyframe.Time);
			if (time <= startTime + 0.0005f || time >= endTime - 0.0005f) continue;
			bool nearby = false;
			foreach (float existing in merged.GetViewBetween(time - .0005f, time + .0005f))
			{
				if (MathF.Abs(existing - time) >= .0005f) continue;
				nearby = true;
				break;
			}
			if (!nearby) merged.Add(time);
		}
		return merged.ToList();
	}

	private static void AddCameraPresetSampleTime(List<float> times, float time)
	{
		if (!times.Any((float existing) => Math.Abs(existing - time) < 0.0005f))
		{
			times.Add(time);
		}
	}

	private ActorBinding? GetCameraPresetFollowBinding()
	{
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			return CloneBinding(selectedActorWorkspaceEntry.Binding);
		}
		if (HasActorBindingIdentity(ActorTimeline.Binding))
		{
			return CloneBinding(ActorTimeline.Binding);
		}
		if (actorDriver.CurrentBinding != null)
		{
			return CloneBinding(actorDriver.CurrentBinding);
		}
		return null;
	}

	private static bool HasActorBindingIdentity(ActorBinding binding)
	{
		if (binding.GameObjectId == 0L && binding.EntityId == 0 && binding.DataId == 0)
		{
			return !string.IsNullOrWhiteSpace(binding.Name);
		}
		return true;
	}

	private bool TryReadActorRootPosition(ActorBinding binding, out Vector3 position)
	{
		position = default;
		ActorBinding actorBinding = ((actorDriver.CurrentBinding == null) ? null : CloneBinding(actorDriver.CurrentBinding));
		ActorRootKeyframe frame = new ActorRootKeyframe();
		int num;
		if (actorDriver.TryBindActor(binding))
		{
			num = (actorDriver.TryRead(out frame) ? 1 : 0);
			if (num != 0)
			{
				position = frame.Position;
			}
		}
		else
		{
			num = 0;
		}
		if (actorBinding != null && !SameActorBinding(actorBinding, binding))
		{
			actorDriver.TryBindActor(actorBinding);
		}
		return (byte)num != 0;
	}

	private void UpsertCameraPresetFov(float startTime, float startFov, float endTime, float endFov)
	{
		if (CameraTimeline.FovKeyframes.Count == 0 && CameraTimeline.LensKeyframes.Count > 0)
		{
			CameraTimeline.FovKeyframes.AddRange(CameraTimeline.LensKeyframes.Select(CloneCameraLensFrame));
		}
		UpsertCameraFovKeyframe(CameraTimeline.FovKeyframes, startTime, startFov);
		UpsertCameraFovKeyframe(CameraTimeline.FovKeyframes, endTime, endFov);
	}

	private static void UpsertCameraFovKeyframe(List<CameraLensKeyframe> track, float time, float fov)
	{
		int num = track.FindIndex((CameraLensKeyframe x) => Math.Abs(x.Time - time) < 0.0005f);
		CameraLensKeyframe cameraLensKeyframe = new CameraLensKeyframe
		{
			Id = ((num >= 0) ? track[num].Id : NewKeyframeId()),
			Time = time,
			Interpolation = KeyframeInterpolationMode.Smooth,
			Fov = fov,
			Distance = ((num >= 0) ? track[num].Distance : 0f)
		};
		if (num >= 0)
		{
			track[num] = cameraLensKeyframe;
		}
		else
		{
			track.Add(cameraLensKeyframe);
		}
	}

	private static void UpdateCameraAnglesFromLookAt(CameraKeyframe frame)
	{
		Vector3 value = frame.LookAt - frame.Position;
		if (!(value.LengthSquared() <= 1E-06f))
		{
			value = Vector3.Normalize(value);
			frame.HorizontalRotation = MathF.Atan2(0f - value.X, 0f - value.Z);
			frame.VerticalRotation = MathF.Asin(Math.Clamp(value.Y, -1f, 1f));
		}
	}

	private KeyframeInterpolationMode CameraInterpolationFromKind(CameraKeyframeKind kind)
	{
		if (kind != CameraKeyframeKind.Cut)
		{
			return KeyframeInterpolationMode.Smooth;
		}
		return KeyframeInterpolationMode.Cut;
	}

	private void ResetManualCameraArrivalModeOutsideSelectedKeyframe()
	{
		string selectedId = CameraState.SelectedKeyframeId;
		CameraKeyframe cameraKeyframe = (string.IsNullOrEmpty(selectedId) ? null : CameraTimeline.Keyframes.FirstOrDefault((CameraKeyframe x) => x.Id == selectedId));
		if (cameraKeyframe == null || !(Math.Abs(cameraKeyframe.Time - CameraState.CurrentTime) < 0.0005f))
		{
			CameraState.SelectedKeyframeId = null;
			manualCameraFrame.Kind = CameraKeyframeKind.Smooth;
			manualCameraFrame.Interpolation = KeyframeInterpolationMode.Smooth;
		}
	}

	private void SelectCameraKeyframeById(string id, bool preview)
	{
		int num = CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectCameraKeyframe(num, preview);
		}
	}

	private void SelectCameraLensKeyframeById(string id, bool preview)
	{
		SelectCameraFovKeyframeById(id, preview);
		SelectCameraDistanceKeyframeById(id, preview);
	}

	private void SelectCameraFovKeyframeById(string id, bool preview)
	{
		int num = CameraTimeline.FovKeyframes.FindIndex((CameraLensKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectCameraFovKeyframe(num, preview);
		}
	}

	private void SelectCameraDistanceKeyframeById(string id, bool preview)
	{
		int num = CameraTimeline.DistanceKeyframes.FindIndex((CameraLensKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectCameraDistanceKeyframe(num, preview);
		}
	}

	private void SelectActorKeyframeById(string id, bool preview)
	{
		int num = ActorTimeline.Keyframes.FindIndex((ActorRootKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectActorKeyframe(num, preview);
		}
	}

	private void SelectActorAnimationKeyframeById(string id, bool preview)
	{
		int num = ActorAnimationTimeline.Keyframes.FindIndex((ActorAnimationKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectActorAnimationKeyframe(num, preview);
		}
	}

	private void SelectActorLipKeyframeById(string id, bool preview)
	{
		int num = ActorAnimationTimeline.LipKeyframes.FindIndex((ActorLipKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectActorLipKeyframe(num, preview);
		}
	}

	private int FindSelectedCameraIndex()
	{
		string id = CameraState.SelectedKeyframeId;
		if (!string.IsNullOrEmpty(id))
		{
			return CameraTimeline.Keyframes.FindIndex((CameraKeyframe x) => x.Id == id);
		}
		return -1;
	}

	private int FindSelectedActorIndex()
	{
		string id = ActorState.SelectedKeyframeId;
		if (!string.IsNullOrEmpty(id))
		{
			return ActorTimeline.Keyframes.FindIndex((ActorRootKeyframe x) => x.Id == id);
		}
		return -1;
	}

	private int FindSelectedActorAnimationIndex()
	{
		string id = ActorAnimationState.SelectedKeyframeId;
		if (!string.IsNullOrEmpty(id))
		{
			return ActorAnimationTimeline.Keyframes.FindIndex((ActorAnimationKeyframe x) => x.Id == id);
		}
		return -1;
	}

	private int FindSelectedActorLipIndex()
	{
		string id = ActorLipState.SelectedKeyframeId;
		if (!string.IsNullOrEmpty(id))
		{
			return ActorAnimationTimeline.LipKeyframes.FindIndex((ActorLipKeyframe x) => x.Id == id);
		}
		return -1;
	}

	private void SyncCameraStateDuration()
	{
		if (rootPlaybackHoldId != null)
			RefreshCameraHoldValues();
		CameraTimeline.Duration = TimelineMath.CameraDuration(CameraTimeline);
		CameraState.Duration = CameraTimeline.Duration;
		CameraLensState.Duration = CameraTimeline.Duration;
		CameraFovState.Duration = CameraTimeline.Duration;
		CameraDistanceState.Duration = CameraTimeline.Duration;
		CameraDofState.Duration = CameraTimeline.Duration;
		CameraState.CurrentTime = Math.Max(0f, CameraState.CurrentTime);
		CameraLensState.CurrentTime = Math.Max(0f, CameraLensState.CurrentTime);
		CameraFovState.CurrentTime = Math.Max(0f, CameraFovState.CurrentTime);
		CameraDistanceState.CurrentTime = Math.Max(0f, CameraDistanceState.CurrentTime);
		CameraDofState.CurrentTime = Math.Max(0f, CameraDofState.CurrentTime);
	}

	private void SyncActorStateDuration(bool clampCursor = true)
	{
		ActorTimeline.Duration = TimelineMath.ActorDuration(ActorTimeline);
		ActorState.Duration = ActorTimeline.Duration;
		if (!clampCursor) return;
		ActorState.CurrentTime = Math.Clamp(ActorState.CurrentTime, 0f, Math.Max(0f, ActorState.Duration));
	}

	private void SyncActorAnimationStateDuration(bool clampCursor = true)
	{
		ActorAnimationTimeline.Duration = TimelineMath.ActorAnimationDuration(ActorAnimationTimeline);
		ActorAnimationState.Duration = ActorAnimationTimeline.Duration;
		ActorLipState.Duration = ActorAnimationTimeline.Duration;
		ActorGazeState.Duration = ActorAnimationTimeline.Duration;
		NativeEyeState.Duration = ActorAnimationTimeline.Duration;
		ActorVfxState.Duration = ActorAnimationTimeline.Duration;
		if (!clampCursor) return;
		ActorAnimationState.CurrentTime = Math.Clamp(ActorAnimationState.CurrentTime, 0f, Math.Max(0f, ActorAnimationState.Duration));
		ActorLipState.CurrentTime = Math.Clamp(ActorLipState.CurrentTime, 0f, Math.Max(0f, ActorLipState.Duration));
		ActorGazeState.CurrentTime = Math.Clamp(ActorGazeState.CurrentTime, 0f, Math.Max(0f, ActorGazeState.Duration));
		NativeEyeState.CurrentTime = Math.Clamp(NativeEyeState.CurrentTime, 0f, Math.Max(0f, NativeEyeState.Duration));
		ActorVfxState.CurrentTime = Math.Clamp(ActorVfxState.CurrentTime, 0f, Math.Max(0f, ActorVfxState.Duration));
	}

	private void SyncMultiActorAnimationDuration()
	{
		foreach (ActorAnimationTrack actorAnimationTrack in ActorAnimationTracks)
		{
			TimelineIo.NormalizeActorAnimation(actorAnimationTrack.Timeline);
			actorAnimationTrack.Timeline.Duration = TimelineMath.ActorAnimationDuration(actorAnimationTrack.Timeline);
		}
		MultiActorAnimationState.Duration = ((ActorAnimationTracks.Count == 0) ? 0f : ActorAnimationTracks.Max((ActorAnimationTrack track) => track.Timeline.Duration));
		MultiActorAnimationState.CurrentTime = Math.Clamp(MultiActorAnimationState.CurrentTime, 0f, Math.Max(0f, MultiActorAnimationState.Duration));
	}

	private void SyncActorWorkspaceDuration(bool normalizeTracks = true, bool clampCursor = true)
	{
		foreach (TimelineActorEntity actorWorkspaceEntry in ActorWorkspaceEntries)
		{
			if (normalizeTracks)
			{
				TimelineIo.NormalizeActor(actorWorkspaceEntry.RootTimeline);
				TimelineIo.NormalizeActorAnimation(actorWorkspaceEntry.AnimationTimeline);
			}
			actorWorkspaceEntry.RootTimeline.Duration = TimelineMath.ActorDuration(actorWorkspaceEntry.RootTimeline);
			actorWorkspaceEntry.AnimationTimeline.Duration = TimelineMath.ActorAnimationDuration(actorWorkspaceEntry.AnimationTimeline);
		}
		ActorWorkspaceState.Duration = WorkspaceEndInRootTime(GetActorWorkspacePlaybackEntries());
		if (IsActorWorkspaceRecording)
		{
			ActorWorkspaceState.CurrentTime = ActorRootTimelineTimeFromDirector(actorWorkspaceRecordTime);
			ActorWorkspaceState.Duration = Math.Max(ActorWorkspaceState.Duration, ActorWorkspaceState.CurrentTime);
		}
		else if (clampCursor)
		{
			ActorWorkspaceState.CurrentTime = Math.Clamp(ActorWorkspaceState.CurrentTime, 0f, Math.Max(0f, ActorWorkspaceState.Duration));
		}
	}

	private float WorkspaceEndInRootTime(IEnumerable<TimelineActorEntity> entries)
	{
		float end = 0;
		float rootEnd = 0;
		bool hasActors = false;
		foreach (var actor in entries)
		{
			hasActors = true;
			rootEnd = Math.Max(rootEnd, actor.RootTimeline.Duration);
			end = Math.Max(end, ToDirectorActorAnimationTime(actor.AnimationTimeline.Duration));
		}
		if (!hasActors || SyncCameraWithActorPlayback)
			end = Math.Max(end, ToDirectorCameraTime(TimelineMath.CameraDuration(CameraTimeline)));
		return Math.Max(rootEnd, ActorRootTimelineTimeFromDirector(end));
	}

	private void SyncActorWorkspaceRecordingDuration()
	{
		ActorWorkspaceState.Duration = WorkspaceEndInRootTime(GetActorWorkspacePlaybackEntries());
		ActorWorkspaceState.CurrentTime = ActorRootTimelineTimeFromDirector(actorWorkspaceRecordTime);
		ActorWorkspaceState.Duration = Math.Max(ActorWorkspaceState.Duration, ActorWorkspaceState.CurrentTime);
	}

	private float EnsureUniqueCameraTime(float time)
	{
		while (CameraTimeline.Keyframes.Any((CameraKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private float EnsureUniqueCameraLensTime(float time)
	{
		while (CameraTimeline.LensKeyframes.Any((CameraLensKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private float EnsureUniqueCameraFovTime(float time)
	{
		while (CameraTimeline.FovKeyframes.Any((CameraLensKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private float EnsureUniqueCameraDistanceTime(float time)
	{
		while (CameraTimeline.DistanceKeyframes.Any((CameraLensKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private CameraLensKeyframe CreateManualCameraLensKeyframe(float time)
	{
		return new CameraLensKeyframe
		{
			Id = NewKeyframeId(),
			Time = time,
			Interpolation = manualCameraFrame.Interpolation,
			Fov = manualCameraFrame.Fov,
			Distance = manualCameraFrame.Distance
		};
	}

	private float EnsureUniqueActorTime(float time)
	{
		while (ActorTimeline.Keyframes.Any((ActorRootKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private float EnsureUniqueActorAnimationTime(float time, uint slot)
	{
		while (ActorAnimationTimeline.Keyframes.Any((ActorAnimationKeyframe x) => x.Slot == slot && Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private float EnsureUniqueActorLipTime(float time)
	{
		while (ActorAnimationTimeline.LipKeyframes.Any((ActorLipKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private void TriggerActorAnimationAtOrBefore(float time) =>
		TriggerActorAnimationAtOrBefore(ActorAnimationTimeline, GetActorAnimationPlaybackBinding(), time);

	private void TriggerActorAnimationAtOrBefore(ActorAnimationTimeline timeline, ActorBinding? actorAnimationPlaybackBinding, float time)
	{
		if (actorAnimationPlaybackBinding == null)
		{
			return;
		}
		foreach (var frame in LatestActorAnimationFramesAtOrBefore(timeline, time))
			TryApplyPlaybackActorAnimation(actorAnimationPlaybackBinding, frame);
		TriggerVfxAtOrBefore(timeline, actorAnimationPlaybackBinding, time);
	}

	private void TriggerActorAnimationEvents(float previousTime, float currentTime) =>
		TriggerActorAnimationEvents(ActorAnimationTimeline, GetActorAnimationPlaybackBinding(), previousTime, currentTime);

	private void TriggerActorAnimationEvents(ActorAnimationTimeline timeline, ActorBinding? actorAnimationPlaybackBinding, float previousTime, float currentTime)
	{
		if (actorAnimationPlaybackBinding == null)
		{
			return;
		}
		if (currentTime < previousTime)
		{
			TriggerActorAnimationAtOrBefore(timeline, actorAnimationPlaybackBinding, currentTime);
			return;
		}
		TriggerActorAnimationFrames(timeline, actorAnimationPlaybackBinding, previousTime, currentTime);
		TriggerVfxEvents(timeline, actorAnimationPlaybackBinding, previousTime, currentTime);
	}

	private void TriggerActorAnimationFrames(ActorAnimationTimeline timeline, ActorBinding binding, float previousTime, float currentTime)
	{
		foreach (var frame in ActorAnimationFramesBetween(timeline, previousTime, currentTime))
			TryApplyPlaybackActorAnimation(binding, frame);
	}

	private void TriggerAllActorAnimationTracksAtOrBefore(float time)
	{
		foreach (ActorAnimationTrack actorAnimationTrack in ActorAnimationTracks)
		{
			TriggerActorAnimationAtOrBefore(actorAnimationTrack.Timeline, actorAnimationTrack.Binding, time);
		}
	}

	private void TriggerAllActorAnimationTracks(float previousTime, float currentTime)
	{
		if (currentTime < previousTime)
		{
			TriggerAllActorAnimationTracksAtOrBefore(currentTime);
			return;
		}
		foreach (ActorAnimationTrack actorAnimationTrack in ActorAnimationTracks)
		{
			TriggerActorAnimationEvents(actorAnimationTrack.Timeline, actorAnimationTrack.Binding, previousTime, currentTime);
		}
	}

	private void ApplyAllActorAnimationTrackSpeedsAtOrBefore(float time)
	{
		foreach (ActorAnimationTrack actorAnimationTrack in ActorAnimationTracks)
		{
			ApplyActorAnimationSpeedsAtOrBefore(actorAnimationTrack.Timeline, actorAnimationTrack.Binding, time);
		}
	}

	private void ResetActorWorkspaceAnimationStates(IEnumerable<TimelineActorEntity> entries,
		IReadOnlyCollection<ActorBinding>? preservedAnimationBindings = null)
	{
		foreach (TimelineActorEntity entry in entries)
		{
			if (preservedAnimationBindings == null ||
				!preservedAnimationBindings.Any(binding => SameActorBinding(binding, entry.Binding)))
				actorAnimationDriver.TryReset(entry.Binding);
			ReleasePlaybackGaze(entry.Binding);

		}
	}

	private void ApplyActorWorkspaceAtTime(float time, TimelineActorEntity exactPreviewActor = null)
	{
		foreach (TimelineActorEntity actorWorkspacePlaybackEntry in GetActorWorkspacePlaybackEntries())
		{
			if (actorWorkspacePlaybackEntry != exactPreviewActor &&
				actorWorkspacePlaybackEntry.TryGetCapability<PlaybackCapability>(out var capability) && capability.IncludeRootTimeline)
			{
				capability.PlayAt(ActorRootTime(actorWorkspacePlaybackEntry, time), actorDriver, actorAnimationDriver,
					triggerAnimationAtOrBefore: false, mounts: actorSpawnDriver);
			}
		}
	}

	private void TriggerActorWorkspaceAnimationsAtOrBefore(float time)
	{
		foreach (var actor in GetActorWorkspacePlaybackEntries()) TriggerActorEntryAtOrBefore(actor, ActorAnimationTime(actor,time));
	}

	private void TriggerActorWorkspaceAnimations(float previousTime, float currentTime)
	{
		if (currentTime < previousTime)
		{
			TriggerActorWorkspaceAnimationsAtOrBefore(currentTime);
			return;
		}
		foreach (TimelineActorEntity actorWorkspacePlaybackEntry in GetActorWorkspacePlaybackEntries())
		{
			float previous = ActorAnimationTime(actorWorkspacePlaybackEntry, previousTime), current = ActorAnimationTime(actorWorkspacePlaybackEntry, currentTime);
			float period = ActorLoopPeriod(actorWorkspacePlaybackEntry);
			int wraps = period > .0005f ? (int)(MathF.Floor(ToDirectorActorAnimationTime(currentTime) / period)
                - MathF.Floor(ToDirectorActorAnimationTime(previousTime) / period)) : 0;
            if (wraps > 0)
            {
                float end = period * ActorAnimationPlaybackScale;
                var actor = actorWorkspacePlaybackEntry;
                // Dispatch the end of the outgoing cycle, then restart at time zero.
                TriggerActorAnimationFrames(actor.AnimationTimeline, actor.Binding, previous, end);
                TriggerActorAnimationFrames(actor.AnimationTimeline, actor.Binding, -1, current);
                TriggerLoopedVfxEvents(actor, previous, current, end, wraps);
                continue;
            }

			TriggerActorAnimationEvents(actorWorkspacePlaybackEntry.AnimationTimeline, actorWorkspacePlaybackEntry.Binding, previous, current);
		}
	}

	private void ApplyActorWorkspaceAnimationSpeedsAtOrBefore(float time)
	{
		foreach (TimelineActorEntity actorWorkspacePlaybackEntry in GetActorWorkspacePlaybackEntries())
		{
			ApplyActorAnimationSpeedsAtOrBefore(actorWorkspacePlaybackEntry.AnimationTimeline, actorWorkspacePlaybackEntry.Binding, ActorAnimationTime(actorWorkspacePlaybackEntry,time));
		}
	}

	private void ApplyActorAnimationSpeedsAtOrBefore(ActorAnimationTimeline timeline, ActorBinding? binding, float time)
	{
		if (binding == null || IsMirrorBindingReserved(binding))
		{
			return;
		}
		actorAnimationDriver.TryApplyOverallSpeed(binding, 1f);
		foreach (var frame in LatestActorAnimationFramesAtOrBefore(timeline, time))
			TryApplyPlaybackActorAnimationSpeed(binding, frame);
	}

	private bool TryApplyPlaybackActorAnimation(ActorBinding binding, ActorAnimationKeyframe frame)
	{
        if(!AnimationLaneEnabled(binding,frame)||appearanceDriver?.IsRedrawing(binding)==true)return true;
		ActorAnimationKeyframe actorAnimationKeyframe = CloneActorAnimationFrame(frame);
		actorAnimationKeyframe.Speed = ScaledActorAnimationSpeed(frame.Speed);
		if (AnimationLane(frame) == "lip")
		{
			actorAnimationKeyframe.Interrupt = true;
			bool appliedLip = actorAnimationDriver.TryApply(binding, actorAnimationKeyframe);
			if (appliedLip && (IsDirectorPlaying || pausedPlayback?.Director == true)) TrackOneShot(binding, frame);
			return ObserveMirrorAnimation(binding, actorAnimationKeyframe, appliedLip);
		}
		StopManualAnimationChannel(binding, frame);
		bool applied = actorAnimationDriver.TryApplyOnce(binding, actorAnimationKeyframe);
		if (applied || frame.ActionTimelineId != 0)
			TrackOneShot(binding, frame, rejected: !applied);
		if (!applied && frame.ActionTimelineId != 0)
			log.Warning("ActionTimeline {TimelineId} was rejected at {Time:0.000}s on slot {Slot}. {Status}",
				frame.ActionTimelineId, frame.Time, frame.Slot, actorAnimationDriver.Status);
		return ObserveMirrorAnimation(binding, actorAnimationKeyframe, applied);
	}

	private bool TryApplyPlaybackActorLip(ActorBinding binding, ActorLipKeyframe lip)
	{
		var frame = PlayableLipFrame(lip);
		return frame == null || TryApplyPlaybackActorAnimation(binding, frame);
	}

	private bool TryApplyPlaybackActorAnimationSpeed(ActorBinding binding, ActorAnimationKeyframe frame)
	{
        if(!AnimationLaneEnabled(binding,frame)||appearanceDriver?.IsRedrawing(binding)==true)return true;
		if (frame.ActionTimelineId == 0)
		{
			return true;
		}
		return actorAnimationDriver.TryApplyTimelineSpeed(binding,frame.ActionTimelineId,frame.Slot,ScaledActorAnimationSpeed(frame.Speed));
	}

	private float ScaledActorAnimationSpeed(float speed)
	{
		return Math.Clamp((float.IsFinite(speed) && speed >= 0 ? speed : 1f) * ActorAnimationPlaybackScale, 0f, 8f);
	}

	private static bool ShouldRecordActorAnimationFrame(ActorAnimationKeyframe frame)
	{
		return AnimationLane(frame) != "lip";
	}

	private static bool HasRecordedAnimationChange(ActorAnimationKeyframe? previous, ActorAnimationKeyframe current)
	{
		return current.ActionTimelineId != (previous?.ActionTimelineId ?? 0) ||
			(current.ActionTimelineId != 0 && previous != null &&
				(current.Blend != previous.Blend || Math.Abs(current.Speed - previous.Speed) >= 0.0001f));
	}

	private static bool ShouldRecordActorLipKeyframe(ActorLipKeyframe frame)
	{
		if (frame.ActionTimelineId == 0)
		{
			return string.Equals(ActorLipPresets.NormalizeName(frame.Preset), "None", StringComparison.Ordinal);
		}
		return true;
	}

	private static IEnumerable<string> LinkedActorAnimationMoveIds(ActorAnimationTimeline timeline, HashSet<string> ids)
	{
		List<float> selectedTimes = (from x in timeline.Keyframes
			where ids.Contains(TimelineKeyId("anim", x.Id))
			select x.Time).Concat(from x in timeline.LipKeyframes
			where ids.Contains(TimelineKeyId("lip", x.Id))
			select x.Time).Concat(from x in timeline.GazeKeyframes
			where ids.Contains(TimelineKeyId("gaze", x.Id))
			select x.Time).ToList();
		if (selectedTimes.Count == 0) yield break;
		bool Linked(float candidate) => selectedTimes.Any(time => Math.Abs(candidate - time) < .0005f);
		foreach (var key in timeline.Keyframes.Where(key => Linked(key.Time)))
			yield return TimelineKeyId("anim", key.Id);
		foreach (var key in timeline.LipKeyframes.Where(key => Linked(key.Time)))
			yield return TimelineKeyId("lip", key.Id);
		foreach (var key in timeline.GazeKeyframes.Where(key => Linked(key.Time)))
			yield return TimelineKeyId("gaze", key.Id);
	}

	private static ActorAnimationKeyframe? PlayableLipFrame(ActorLipKeyframe lip)
	{
		ushort id = ActorLipPresets.ResolveActionTimelineId(lip.Preset, lip.ActionTimelineId);
		if (id == 0 && ActorLipPresets.NormalizeName(lip.Preset) != ActorLipPresets.None) return null;
		return new ActorAnimationKeyframe { Id = "lip:" + lip.Id, Time = lip.Time, Slot = 7, ActionTimelineId = id, Speed = lip.Speed };
	}

	private static IEnumerable<ActorAnimationKeyframe> LatestActorAnimationFramesAtOrBefore(ActorAnimationTimeline timeline, float time)
	{
		var actions = timeline.Keyframes.Where(frame => frame.Time <= time);
		var lip = timeline.LipKeyframes.Where(key => key.Time <= time).OrderByDescending(key => key.Time)
			.Select(PlayableLipFrame).FirstOrDefault(frame => frame != null);
		// Legacy non-blend slot 7 and explicit lip keys address the same native mouth channel.
		// MaxBy keeps the first event at equal times, giving the dedicated lip key priority.
		if (lip != null) actions = actions.Prepend(lip);
		return actions.GroupBy(frame => (frame.Slot, frame.Blend)).Select(group => group.MaxBy(frame => frame.Time)!)
			.OrderBy(frame => frame.Slot).ThenBy(frame => frame.Slot == 7 ? frame.Time : 0f)
			.ThenBy(frame => frame.Slot == 7 ? !frame.Blend : frame.Blend);
	}

	private static IEnumerable<ActorAnimationKeyframe> ActorAnimationFramesBetween(ActorAnimationTimeline timeline, float previous, float current)
	{
		var actions = timeline.Keyframes.Where(frame => frame.Time > previous && frame.Time <= current);
		if (timeline.LipKeyframes.Count != 0)
		{
			Dictionary<float, ActorAnimationKeyframe>? lips = null;
			foreach (var key in timeline.LipKeyframes)
				if (key.Time > previous && key.Time <= current && PlayableLipFrame(key) is { } frame)
					(lips ??= new()).TryAdd(key.Time, frame);
			if (lips != null)
				actions = actions.Where(frame => AnimationLane(frame) != "lip" || !lips.ContainsKey(frame.Time)).Concat(lips.Values);
		}
		return actions.OrderBy(frame => frame.Time).ThenBy(frame => frame.Slot)
			.ThenBy(frame => frame.Slot == 7 ? !frame.Blend : frame.Blend);
	}

	private IEnumerable<TimelineActorEntity> GetActorWorkspacePlaybackEntries() => GetActorWorkspacePlaybackEntries(actorWorkspacePlaybackEntityIds);

	private IEnumerable<TimelineActorEntity> GetActorWorkspacePlaybackEntries(HashSet<string> ids)
	{
		return ActorWorkspaceEntries.Where(entry => (ids == null || ids.Count == 0 || ids.Contains(entry.Id)) &&
			!groupActorPlaybacks.ContainsKey(entry.Id) && !IsMirrorActorPinned(entry) &&
			(!roomDirectorOwnsPlayback || !IsTransientRoomActor(entry)));
	}

	private IEnumerable<TimelineActorEntity> GetActorWorkspaceRecordingEntries()
	{
		HashSet<string> hashSet = actorWorkspaceRecordingEntityIds;
		if (hashSet == null || hashSet.Count <= 0)
		{
			return ActorWorkspaceEntries;
		}
		return ActorWorkspaceEntries.Where((TimelineActorEntity entry) => actorWorkspaceRecordingEntityIds.Contains(entry.Id));
	}

	private ActorBinding? GetActorAnimationPlaybackBinding()
	{
		if (!string.IsNullOrWhiteSpace(ActorAnimationTimeline.Binding.Name) || ActorAnimationTimeline.Binding.GameObjectId != 0L || ActorAnimationTimeline.Binding.ObjectIndex != 0)
		{
			return ActorAnimationTimeline.Binding;
		}
		if (!string.IsNullOrWhiteSpace(ActorTimeline.Binding.Name) || ActorTimeline.Binding.GameObjectId != 0L || ActorTimeline.Binding.ObjectIndex != 0)
		{
			return ActorTimeline.Binding;
		}
		if (actorDriver.CurrentBinding == null)
		{
			BindCurrentActor();
		}
		return actorDriver.CurrentBinding;
	}

	private void SortCameraTimeline()
	{
		TimelineIo.NormalizeCamera(CameraTimeline);
		CameraTimeline.Keyframes.Sort((CameraKeyframe a, CameraKeyframe b) => a.Time.CompareTo(b.Time));
		CameraTimeline.LensKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		CameraTimeline.FovKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		CameraTimeline.DistanceKeyframes.Sort((CameraLensKeyframe a, CameraLensKeyframe b) => a.Time.CompareTo(b.Time));
		CameraTimeline.DofKeyframes.Sort((CameraDofKeyframe a, CameraDofKeyframe b) => a.Time.CompareTo(b.Time));
		SyncCameraStateDuration();
	}

	private void SortActorTimeline()
	{
		TimelineIo.NormalizeActor(ActorTimeline);
		ActorTimeline.Keyframes.Sort((ActorRootKeyframe a, ActorRootKeyframe b) => a.Time.CompareTo(b.Time));
		SyncActorStateDuration();
	}

	private void SortActorAnimationTimeline()
	{
		TimelineIo.NormalizeActorAnimation(ActorAnimationTimeline);
		ActorAnimationTimeline.Keyframes.Sort((ActorAnimationKeyframe a, ActorAnimationKeyframe b) =>
		{
			int num = a.Time.CompareTo(b.Time);
			int slotOrder = a.Slot.CompareTo(b.Slot);
			return num != 0 ? num : slotOrder != 0 ? slotOrder : a.Blend.CompareTo(b.Blend);
		});
		SyncActorAnimationStateDuration();
	}

	private bool dofPreviewActive;

	public bool ReadCurrentCameraDofToManual(bool refresh = false)
	{
		if (dofPreviewActive && !refresh) return cameraDofDriver.IsAvailable;
		if (!cameraDofDriver.TryRead(out CameraDofKeyframe frame))
		{
			return false;
		}
		frame.Time = CameraDofState.CurrentTime;
		frame.Interpolation = manualCameraDofFrame.Interpolation;
		manualCameraDofFrame = frame;
		return true;
	}

    public bool ResetCameraDofToCurrentDefaults()
    {
        ReleaseDofOutput();
        CameraDofState.SelectedKeyframeId=null;
        return ReadCurrentCameraDofToManual();
    }

	public bool ApplyManualCameraDof()
	{
		manualCameraDofFrame.Time = CameraDofState.CurrentTime;
		dofPreviewActive = true;
		return cameraDofDriver.TryApply(manualCameraDofFrame);
	}

	public void SetCameraDofCurrentTime(float time, bool preview)
	{
		SetCameraCurrentTime(time, evaluate: false);
		if (preview) ApplyCameraDofAtTime(CameraDofState.CurrentTime, preview: true);
	}

	public void AddCameraDofKeyframeAtCurrentTime()
	{
		CameraDofKeyframe frame = CloneCameraDofFrame(manualCameraDofFrame);
		frame.Id = NewKeyframeId();
		frame.Time = EnsureUniqueCameraDofTime(CameraDofState.CurrentTime);
		CameraTimeline.DofKeyframes.Add(frame);
		TimelineIo.NormalizeCamera(CameraTimeline);
		SelectCameraDofKeyframe(CameraTimeline.DofKeyframes.FindIndex((CameraDofKeyframe x) => x.Id == frame.Id), CameraDofState.PreviewOnSelect);
		SyncCameraStateDuration();
	}

	public void OverwriteCameraDofKeyframeAtCurrentTime()
	{
		float time = Math.Max(0f, CameraDofState.CurrentTime);
		CameraDofKeyframe cameraDofKeyframe = CloneCameraDofFrame(manualCameraDofFrame);
		cameraDofKeyframe.Time = time;
		OverwriteCameraKeyAtTime(CameraTimeline.DofKeyframes, cameraDofKeyframe);
		TimelineIo.NormalizeCamera(CameraTimeline);
		SyncCameraStateDuration();
	}

	public void DeleteSelectedCameraDofKeyframe()
	{
		if (CameraDofState.SelectedKeyframeId != null)
		{
			CameraTimeline.DofKeyframes.RemoveAll((CameraDofKeyframe x) => x.Id == CameraDofState.SelectedKeyframeId);
			ForgetGroupMember("dof", CameraDofState.SelectedKeyframeId);
			CameraDofState.SelectedKeyframeId = null;
			SyncCameraStateDuration();
		}
	}

	public void ClearCameraDofTrack()
	{
		CameraTimeline.DofKeyframes.Clear();
		CameraDofState.CurrentTime = 0f;
		CameraDofState.SelectedKeyframeId = null;
		ReleaseDofOutput();
		SyncCameraStateDuration();
	}

	public void SelectCameraDofKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < CameraTimeline.DofKeyframes.Count)
		{
			CameraDofKeyframe cameraDofKeyframe = CameraTimeline.DofKeyframes[index];
			CameraDofState.SelectedKeyframeId = cameraDofKeyframe.Id;
			ShowCameraKeyTime(cameraDofKeyframe.Time);
			manualCameraDofFrame = CloneCameraDofFrame(cameraDofKeyframe);
			if (preview && IsCameraTrackEnabled("dof") && !IsCameraRecording)
			{
				dofPreviewActive = cameraDofDriver.TryApply(cameraDofKeyframe);
			}
		}
	}

	private bool ApplyCameraDofAtTime(float time, bool preview = false)
	{
		if ((!preview && CameraTransportReleased) || !IsCameraTrackEnabled("dof")) return false;
		// A simultaneous director playback must not replace the live values
		// being captured by the camera recording.
		if (IsCameraRecording) return false;
		if (!TimelineMath.SampleCameraDof(CameraTimeline, time, out CameraDofKeyframe sample))
		{
			return false;
		}
		CameraDofState.CurrentTime = time;
		manualCameraDofFrame = CloneCameraDofFrame(sample);
		bool applied = cameraDofDriver.TryApply(sample);
		dofPreviewActive = preview && applied;
		return applied;
	}

	private float EnsureUniqueCameraDofTime(float time)
	{
		time = Math.Max(0f, time);
		while (CameraTimeline.DofKeyframes.Any((CameraDofKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private static CameraDofKeyframe CloneCameraDofFrame(CameraDofKeyframe frame)
	{
		return new CameraDofKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Enabled = frame.Enabled,
			FocusDistance = frame.FocusDistance,
			UpdatedRendering = frame.UpdatedRendering,
			ManualFocus = frame.ManualFocus,
			FocusDistanceOverride = frame.FocusDistanceOverride,
			ReplayRecordedFocus = frame.ReplayRecordedFocus,
			NearFocusDistance = frame.NearFocusDistance,
			FarFocusDistance = frame.FarFocusDistance,
			FarBlurDistance = frame.FarBlurDistance,
			NearBlurRate = frame.NearBlurRate,
			FarBlurRate = frame.FarBlurRate,
			EffectMaskRate = frame.EffectMaskRate,
			FNumber = frame.FNumber,
			Interpolation = frame.Interpolation
		};
	}

	public void SetNativeEyeCurrentTime(float time, bool preview)
	{
		NativeEyeState.CurrentTime = Math.Max(0f, time);
		ActorAnimationState.CurrentTime = NativeEyeState.CurrentTime;
		ActorGazeState.CurrentTime = NativeEyeState.CurrentTime;
		ActorLipState.CurrentTime = NativeEyeState.CurrentTime;
		if (preview)
		{
			PreviewNativeEyeAt(NativeEyeState.CurrentTime);
		}
	}
	private void ApplyNativeEyeAtTime(ActorAnimationTimeline timeline, ActorBinding binding, float time)
	{
        if(!ActorLaneEnabled(binding,"native_eye"))return;
		if (!TimelineMath.SampleNativeEye(timeline, time, out var eye)) return;
		if (IsActorWorkspacePlaying || IsDirectorPlaying || IsMultiActorAnimationPlaying || IsActorAnimationRecording || IsActorWorkspaceRecording || evaluatingWorkspacePreview || IsGroupPlaybackBinding(binding) ||
			(rootPlaybackBinding != null && SameSceneBinding(rootPlaybackBinding, binding)))
		{
			string key = NativeEyeDriver.PlaybackKey(binding);
			if (!nativeEyePlaybackDrivers.TryGetValue(key, out var perActor))
			{
				perActor = nativeEyeDriver.CreatePlaybackSibling();
				if (perActor != null) nativeEyePlaybackDrivers[key] = perActor;
			}
			if (perActor != null)
			{
				perActor.SetBinding(binding);
				if (!perActor.TryApplyTimeline(eye)) nativeEyePlaybackStatus = $"{binding.Name} 的眼开度播放失败：{perActor.Status}";
				return;
			}
			// A config-only fallback cannot address actors independently.
			if (IsMultiActorAnimationPlaying && !IsActorWorkspacePlaying && !IsDirectorPlaying) return;
			var actors = GetActorWorkspacePlaybackEntries().ToList();
			var selected = SelectedActorWorkspaceEntry;
			var owner = selected != null && actors.Any(a => a.Id == selected.Id) && selected.AnimationTimeline.NativeEyeKeyframes.Count > 0
				? selected : actors.FirstOrDefault(a => a.AnimationTimeline.NativeEyeKeyframes.Count > 0);
			if (owner == null || !SameActorBinding(owner.Binding, binding)) return;
		}
		nativeEyeDriver.SetBinding(binding); nativeEyeDriver.TryApplyTimeline(eye);
	}

	private void ResetNativeEyeForBinding(ActorBinding binding)
	{
		if (nativeEyePlaybackDrivers.Remove(NativeEyeDriver.PlaybackKey(binding), out var driver)) driver.Dispose();
		nativeEyeDriver.ResetForBinding(binding, SelectedActorWorkspaceEntry is not { } selected || SameSceneBinding(selected.Binding, binding));
	}

	private void PreviewNativeEyeAt(float time)
	{
		if (TryGetActorEditorBinding(out ActorBinding binding))
		{
			ApplyNativeEyeAtTime(ActorAnimationTimeline, binding, time);
		}
	}

	public void SetActorGazeCurrentTime(float time, bool preview)
	{
		ActorGazeState.CurrentTime = Math.Max(0f, time);
		ActorAnimationState.CurrentTime = ActorGazeState.CurrentTime;
		ActorLipState.CurrentTime = ActorGazeState.CurrentTime;
		NativeEyeState.CurrentTime = ActorGazeState.CurrentTime;
		if (preview)
		{
			PreviewActorGazeAt(ActorGazeState.CurrentTime);
		}
	}

	public bool TryGetDefaultGazeTarget(out Vector3 target)
	{
		target = default;
		return TryGetActorEditorBinding(out var binding) && actorGazeDriver.TryGetDefaultTarget(binding, out target);
	}

	public bool TryReadLiveGaze(out ActorGazePose pose)
	{
		pose = new ActorGazePose();
		if (!TryGetActorEditorBinding(out var binding)) return false;
		return TryReadActorGaze(binding, SelectedActorWorkspaceEntry, out pose);
	}

	private bool TryReadActorGaze(ActorBinding binding, TimelineActorEntity? actor, out ActorGazePose pose) =>
		actor != null && activeMirrorOutputs.TryGetValue(actor, out var mirror)
			? mirror.TryReadDisplayedGaze(out pose) : actorGazeDriver.TryRead(binding, out pose);

	public bool TryApplyLiveGaze(ActorGazePose pose)
	{
		if (!TryGetActorEditorBinding(out var binding)) return false;
		if (SelectedActorWorkspaceEntry is { } selected && activeMirrorOutputs.TryGetValue(selected, out var mirror))
			return IsActorTrackEnabled(selected.Id, "gaze") && mirror.TryApplyLocalGaze(pose);
		if (!ActorLaneEnabled(binding, "gaze")) return false;
		CancelGazeRestore(binding);
		return actorGazeDriver.TryApplyLive(binding, pose);
	}
	public bool AddLiveGazeKeyframes()
	{
		return TryReadLiveGaze(out var pose) && AddLiveGazeKeyframes(pose);
	}

	private void AddSynchronizedEyelidKeyframe(float time)
	{
		if (!SyncEyelidsWithGaze) return;
		if (!ReadNativeEye() || !TryGetActorEditorBinding(out var binding)) return;
		var frame = ReadRecordedEyeControls(manualNativeEye, binding, hadOverride: false);
		if (frame == null) return;
		int previous = ActorAnimationTimeline.NativeEyeKeyframes.FindIndex(k => Math.Abs(k.Time - time) < .0005f);
		frame.Id = previous >= 0 ? ActorAnimationTimeline.NativeEyeKeyframes[previous].Id : NewKeyframeId();
		frame.Time = time;
		ActorAnimationTimeline.NativeEyeKeyframes.RemoveAll(k => Math.Abs(k.Time - time) < .0005f);
		ActorAnimationTimeline.NativeEyeKeyframes.Add(frame);
		ActorAnimationTimeline.NativeEyeKeyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
		NativeEyeState.CurrentTime = time;
		eyeRecordingStatus = string.Empty;
	}

	public bool AddLiveGazeKeyframes(ActorGazePose pose)
	{
		if (pose == null || !TryGetActorEditorBinding(out var binding)) return false;
		PushTimelineUndoSnapshot();
		ActorAnimationTimeline.Binding = CloneBinding(binding);
		float time = ActorGazeState.CurrentTime;
		void Add(ActorGazeChannel channel, bool enabled, Vector3 target, uint? mode, ulong objectId, bool followCamera)
		{
			ActorAnimationTimeline.GazeKeyframes.RemoveAll(k => k.Channel == channel && Math.Abs(k.Time - time) < .0005f);
			ActorAnimationTimeline.GazeKeyframes.Add(new ActorGazeKeyframe { Id=NewKeyframeId(), Time=time, Channel=channel,
				Enabled=enabled, Target=target, NativeMode=followCamera ? 3u : mode, NativeTargetId=objectId, TargetActorSlot=GazeTargetSlot(objectId), FollowCamera=false, Interpolation=KeyframeInterpolationMode.Smooth });
		}
		Add(ActorGazeChannel.Torso, pose.TorsoEnabled, pose.TorsoTarget, pose.TorsoNativeMode, pose.TorsoNativeTargetId, pose.TorsoFollowCamera);
		Add(ActorGazeChannel.Head, pose.HeadEnabled, pose.HeadTarget, pose.HeadNativeMode, pose.HeadNativeTargetId, pose.HeadFollowCamera);
		Add(ActorGazeChannel.Eyes, pose.EyesEnabled, pose.EyesTarget, pose.EyesNativeMode, pose.EyesNativeTargetId, pose.EyesFollowCamera);
		AddSynchronizedEyelidKeyframe(time);
		SortActorAnimationTimeline(); CaptureCurrentAnimationToSelectedWorkspaceEntry(); return true;
	}

	public bool ReadCurrentActorGazeToManual()
	{
		if (!TryGetActorEditorBinding(out ActorBinding binding) || !actorGazeDriver.TryRead(binding, out ActorGazePose pose))
		{
			return false;
		}
		manualActorGazeFrame.Time = ActorGazeState.CurrentTime;
		manualActorGazeFrame.Channel = PrimaryGazeChannel(ActorGazeEditMode);
		if (manualActorGazeFrame.Channel == ActorGazeChannel.Torso)
		{
			manualActorGazeFrame.Enabled = pose.TorsoEnabled;
			manualActorGazeFrame.Target = pose.TorsoTarget;
			manualActorGazeFrame.NativeMode = pose.TorsoFollowCamera ? 3u : pose.TorsoNativeMode; manualActorGazeFrame.NativeTargetId = pose.TorsoNativeTargetId; manualActorGazeFrame.FollowCamera = false;
		}
		else if (manualActorGazeFrame.Channel == ActorGazeChannel.Head)
		{
			manualActorGazeFrame.Enabled = pose.HeadEnabled;
			manualActorGazeFrame.Target = pose.HeadTarget;
			manualActorGazeFrame.NativeMode = pose.HeadFollowCamera ? 3u : pose.HeadNativeMode; manualActorGazeFrame.NativeTargetId = pose.HeadNativeTargetId; manualActorGazeFrame.FollowCamera = false;
		}
		else
		{
			manualActorGazeFrame.Enabled = pose.EyesEnabled;
			manualActorGazeFrame.Target = pose.EyesTarget;
			manualActorGazeFrame.NativeMode = pose.EyesFollowCamera ? 3u : pose.EyesNativeMode; manualActorGazeFrame.NativeTargetId = pose.EyesNativeTargetId; manualActorGazeFrame.FollowCamera = false;
		}
		return true;
	}

	public bool ApplyManualActorGaze()
	{
		if (!TryGetActorEditorBinding(out ActorBinding binding))
		{
			return false;
		}
		if (!TimelineMath.SampleActorGaze(ActorAnimationTimeline, ActorGazeState.CurrentTime, out ActorGazePose pose))
		{
			// A live observation contains every channel. When previewing a single
			// manual channel, do not take control of the other observed channels.
			if (!actorGazeDriver.TryRead(binding, out pose)) pose = new ActorGazePose();
			pose.Channels = 0;
		}
		foreach (ActorGazeChannel item in GazeChannelsForMode(ActorGazeEditMode))
		{
			ActorGazeKeyframe actorGazeKeyframe = CloneActorGazeFrame(manualActorGazeFrame);
			actorGazeKeyframe.Channel = item;
			ApplyManualChannel(pose, actorGazeKeyframe);
		}
		pose.Time = ActorGazeState.CurrentTime;
		return actorGazeDriver.TryApply(binding, pose);
	}

	public void AddActorGazeKeyframeAtCurrentTime()
	{
		if (TryGetActorEditorBinding(out ActorBinding binding))
		{
			ActorAnimationTimeline.Binding = CloneBinding(binding);
		}
		PushTimelineUndoSnapshot();
		var channels = GazeChannelsForMode(ActorGazeEditMode).ToArray();
		float time = Math.Max(0f, ActorGazeState.CurrentTime);
		while (ActorAnimationTimeline.GazeKeyframes.Any(k => channels.Contains(k.Channel) && Math.Abs(k.Time - time) < .0005f)
			|| (SyncEyelidsWithGaze && ActorAnimationTimeline.NativeEyeKeyframes.Any(k => Math.Abs(k.Time - time) < .0005f))) time += .001f;
		ActorGazeKeyframe actorGazeKeyframe = null;
		foreach (ActorGazeChannel item in channels)
		{
			actorGazeKeyframe = CloneActorGazeFrame(manualActorGazeFrame);
			actorGazeKeyframe.Id = NewKeyframeId();
			actorGazeKeyframe.Channel = item;
			actorGazeKeyframe.Time = time;
			ActorAnimationTimeline.GazeKeyframes.Add(actorGazeKeyframe);
		}
		AddSynchronizedEyelidKeyframe(time);
		SortActorAnimationTimeline();
		if (actorGazeKeyframe != null)
		{
			SelectActorGazeKeyframeById(actorGazeKeyframe.Id, ActorGazeState.PreviewOnSelect);
		}
	}

	public void OverwriteActorGazeKeyframeAtCurrentTime()
	{
		ActorGazeKeyframe frame = null;
		foreach (ActorGazeChannel channel in GazeChannelsForMode(ActorGazeEditMode))
		{
			frame = CloneActorGazeFrame(manualActorGazeFrame);
			frame.Channel = channel;
			frame.Time = Math.Max(0f, ActorGazeState.CurrentTime);
			int num = ActorAnimationTimeline.GazeKeyframes.FindIndex((ActorGazeKeyframe x) => x.Channel == channel && Math.Abs(x.Time - frame.Time) < 0.0005f);
			if (num >= 0)
			{
				frame.Id = ActorAnimationTimeline.GazeKeyframes[num].Id;
				ActorAnimationTimeline.GazeKeyframes[num] = frame;
			}
			else
			{
				frame.Id = NewKeyframeId();
				ActorAnimationTimeline.GazeKeyframes.Add(frame);
			}
		}
		AddSynchronizedEyelidKeyframe(ActorGazeState.CurrentTime);
		SortActorAnimationTimeline();
		if (frame != null)
		{
			SelectActorGazeKeyframeById(frame.Id, ActorGazeState.PreviewOnSelect);
		}
	}

	public void DeleteSelectedActorGazeKeyframe()
	{
		string id = ActorGazeState.SelectedKeyframeId;
		if (id != null)
		{
			ActorAnimationTimeline.GazeKeyframes.RemoveAll((ActorGazeKeyframe x) => x.Id == id);
			ForgetGroupMember("gaze", id);
			ActorGazeState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void SelectActorGazeKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < ActorAnimationTimeline.GazeKeyframes.Count)
		{
			ActorGazeKeyframe actorGazeKeyframe = ActorAnimationTimeline.GazeKeyframes[index];
			ActorGazeState.SelectedKeyframeId = actorGazeKeyframe.Id;
			ActorGazeState.CurrentTime = actorGazeKeyframe.Time;
			ActorAnimationState.CurrentTime = actorGazeKeyframe.Time;
			ActorLipState.CurrentTime = actorGazeKeyframe.Time;
			NativeEyeState.CurrentTime = actorGazeKeyframe.Time;
			manualActorGazeFrame = CloneActorGazeFrame(actorGazeKeyframe);
			ActorGazeEditMode = actorGazeKeyframe.Channel switch
			{
				ActorGazeChannel.Torso => ActorGazeEditMode.Torso, 
				ActorGazeChannel.Eyes => ActorGazeEditMode.Eyes, 
				_ => ActorGazeEditMode.Head, 
			};
			if (preview)
			{
				PreviewActorGazeAt(actorGazeKeyframe.Time);
			}
		}
	}

	public void ResetActorGazeState()
	{
		actorGazeDriver.ResetAll();

		nativeEyeDriver.Reset();
	}

	internal IReadOnlyList<ActorGazeKeyframe> MiniGazeKeyframes(TimelineActorEntity? actor)
	{
		if (actor != null && pendingWorkspaceGaze.TryGetValue(actor.Id, out var workspace))
			return workspace.GazeKeyframes;
		if (pendingSingleGaze is { } single && (actor?.Id == singleGazeWorkspace?.Id))
			return single.GazeKeyframes;
		return ActorAnimationTimeline.GazeKeyframes;
	}

	private void InitializeSingleActorGazeRecording(ActorBinding binding, float time)
	{
		lastActorGazeKeyframes.Clear();
		gazeRecordingStatus = string.Empty;
		pendingSingleGaze = new ActorAnimationTimeline { Binding = CloneBinding(binding) };
		var selected = SelectedActorWorkspaceEntry;
		singleGazeWorkspace = selected != null && SameActorBinding(selected.Binding, binding) ? selected : null;
		UpdateSingleActorGazeRecording(binding, time);
	}

	private void UpdateSingleActorGazeRecording(ActorBinding binding, float time)
	{
		if (pendingSingleGaze == null) return;
		if (!TryReadActorGaze(binding, singleGazeWorkspace, out var pose))
		{
			gazeRecordingStatus = Ui.UiText.T("暂时无法读取注视参数。", "Gaze parameters are temporarily unavailable.", "視線パラメータを一時的に取得できません。");
			return;
		}
		gazeRecordingStatus = string.Empty;
		RecordGazePose(pendingSingleGaze, pose, time, lastActorGazeKeyframes);
	}

	private void FinishSingleGazeRecording()
	{
		if (pendingSingleGaze is { GazeKeyframes.Count: > 0 } pending)
		{
			AppendGazeHolds(pending, lastActorGazeKeyframes);
			if (RecordingOwnerInEditor(singleGazeWorkspace, pending.Binding, ActorAnimationTimeline.Binding))
				CommitRecordedGaze(ActorAnimationTimeline, pending);
			if (singleGazeWorkspace != null && !ReferenceEquals(singleGazeWorkspace.AnimationTimeline, ActorAnimationTimeline))
				CommitRecordedGaze(singleGazeWorkspace.AnimationTimeline, pending);
		}
		pendingSingleGaze = null;
		singleGazeWorkspace = null;
	}

	private void InitializeActorWorkspaceGazeRecording(TimelineActorEntity entry, float time)
	{
		lastActorWorkspaceGazeKeyframes[entry.Id] = new();
		pendingWorkspaceGaze[entry.Id] = new ActorAnimationTimeline { Binding = CloneBinding(entry.Binding) };
		UpdateActorWorkspaceGazeRecording(entry, time);
	}

	private void UpdateActorWorkspaceGazeRecording(TimelineActorEntity entry, float time)
	{
		if (WorkspaceRecordingEnded(entry.Id) || !pendingWorkspaceGaze.TryGetValue(entry.Id, out var pending)) return;
		if (TryReadActorGaze(entry.Binding, entry, out var pose))
			RecordGazePose(pending, pose, time, lastActorWorkspaceGazeKeyframes[entry.Id]);
	}

	private void FinishWorkspaceGazeRecording(List<TimelineActorEntity> actors)
	{
		int missing = 0;
		foreach (var actor in actors)
		{
			if (!pendingWorkspaceGaze.TryGetValue(actor.Id, out var pending)) continue;
			if (pending.GazeKeyframes.Count == 0) { missing++; continue; }
			AppendGazeHolds(pending, lastActorWorkspaceGazeKeyframes[actor.Id]);
			CommitRecordedGaze(actor.AnimationTimeline, pending);
		}
		gazeRecordingStatus = missing > 0 ? Ui.UiText.T(
			$"{missing} 个演员未读到注视参数，已保留原轨道。",
			$"No gaze samples for {missing} actors. Their existing tracks were kept.",
			$"{missing} 体の視線を取得できなかったため、元のトラックを保持しました。") : string.Empty;
		pendingWorkspaceGaze.Clear();
		RefreshCurrentEditorsFromSelectedWorkspace();
	}

	private static void CommitRecordedGaze(ActorAnimationTimeline timeline, ActorAnimationTimeline pending)
	{
		foreach (var channel in pending.GazeKeyframes.GroupBy(key => key.Channel))
		{
			float start = channel.Min(key => key.Time), end = channel.Max(key => key.Time);
			timeline.GazeKeyframes.RemoveAll(key => key.Channel == channel.Key && key.Time >= start && key.Time <= end);
			timeline.GazeKeyframes.AddRange(channel.Select(CloneActorGazeFrame));
		}
		timeline.GazeKeyframes.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Channel.CompareTo(b.Channel));
		timeline.Duration = TimelineMath.ActorAnimationDuration(timeline);
	}

	private void RecordGazePose(ActorAnimationTimeline timeline, ActorGazePose pose, float time,
		Dictionary<ActorGazeChannel, ActorGazeKeyframe> last)
	{
		Record(1, ActorGazeChannel.Torso, pose.TorsoEnabled, pose.TorsoTarget,
			pose.TorsoNativeMode, pose.TorsoNativeTargetId, pose.TorsoFollowCamera);
		Record(2, ActorGazeChannel.Head, pose.HeadEnabled, pose.HeadTarget,
			pose.HeadNativeMode, pose.HeadNativeTargetId, pose.HeadFollowCamera);
		Record(4, ActorGazeChannel.Eyes, pose.EyesEnabled, pose.EyesTarget,
			pose.EyesNativeMode, pose.EyesNativeTargetId, pose.EyesFollowCamera);

		void Record(uint mask, ActorGazeChannel channel, bool enabled, Vector3 target, uint? mode, ulong id, bool followCamera)
		{
			if ((pose.Channels & mask) == 0) return;
			if (enabled && mode == 1 && !followCamera)
			{
				// Capture the actual look point when available. A native object ID is local
				// to the live scene, and looking at that object again would be a different take.
				bool havePoint = (pose.ResolvedObjectChannels & mask) != 0;
				if (!havePoint && actorGazeDriver.TryGetTargetWorldPosition(id, out var resolved))
				{
					target = resolved;
					havePoint = true;
				}
				if (havePoint)
				{
					mode = 3;
					id = 0;
				}
			}
			RecordGazeChannel(timeline, channel, enabled, target, time, last, mode, id, followCamera);
		}
	}

	private static void AppendGazeHolds(ActorAnimationTimeline timeline, Dictionary<ActorGazeChannel, ActorGazeKeyframe> last)
	{
		foreach (var (channel, held) in last)
		{
			var saved = timeline.GazeKeyframes.FindLast(k => k.Channel == channel);
			if (saved != null && held.Time > saved.Time) timeline.GazeKeyframes.Add(held);
		}
	}

	private bool RecordGazeChannel(ActorAnimationTimeline timeline, ActorGazeChannel channel, bool enabled, Vector3 target, float time, Dictionary<ActorGazeChannel, ActorGazeKeyframe> last, uint? nativeMode, ulong nativeTargetId, bool followCamera)
	{
		// Capture the observed coordinates, not a live reference to the camera.
		if (followCamera) nativeMode = 3;
		followCamera = false;
		ActorGazeKeyframe actorGazeKeyframe = new ActorGazeKeyframe
		{
			Id = NewKeyframeId(),
			Time = time,
			Channel = channel,
			Enabled = enabled,
			Target = target, NativeMode = nativeMode, NativeTargetId = nativeTargetId,TargetActorSlot=GazeTargetSlot(nativeTargetId), FollowCamera = followCamera,
			Interpolation = KeyframeInterpolationMode.Smooth
		};
		if (last.TryGetValue(channel, out var held))
		{
			if (held.Enabled == enabled && held.Target == target && held.NativeMode == nativeMode
				&& held.NativeTargetId == nativeTargetId && held.FollowCamera == followCamera)
			{
				last[channel] = actorGazeKeyframe;
				timeline.Duration = Math.Max(timeline.Duration, time);
				return false;
			}
			var previousSaved = timeline.GazeKeyframes.FindLast(k => k.Channel == channel);
			if (previousSaved != null && held.Time > previousSaved.Time && held.Time < time)
				timeline.GazeKeyframes.Add(held);
		}
		var sameTime = timeline.GazeKeyframes.FindLast(k => k.Channel == channel && k.Time == time);
		if (sameTime != null) timeline.GazeKeyframes.Remove(sameTime);

		timeline.GazeKeyframes.Add(actorGazeKeyframe);
		timeline.Duration = Math.Max(timeline.Duration, time);
		last[channel] = CloneActorGazeFrame(actorGazeKeyframe);
		return true;
	}

	private void ReleasePlaybackGaze(ActorBinding? binding = null)
	{
		if (actorGazeDriver is IActorGazePlaybackDriver playback) playback.ReleasePlayback(binding);
		else if (binding != null) actorGazeDriver.Reset(binding);
		else actorGazeDriver.ResetAll();
	}

	private void ApplyActorGazeAtTime(ActorAnimationTimeline timeline, ActorBinding binding, float time)
	{
		ApplyActorRaceAtTime(timeline,binding,time);
        ApplyActorParametersAtTime(timeline, binding, time);
		bool recordingActor = (rootOwnsGazeRecording && IsActorRecording && actorRootRecordingState is { } root && SameRootRecordingBinding(root.Binding, binding))
			|| (IsActorAnimationRecording && singleAnimationRecordBinding is { } anim && SameRootRecordingBinding(anim, binding))
			|| (IsActorWorkspaceRecording && GetActorWorkspaceRecordingEntries().Any(entry => !WorkspaceRecordingEnded(entry.Id) && SameActorBinding(entry.Binding, binding)));
		bool recordingGaze = recordingActor && (rootOwnsGazeRecording || pendingSingleGaze != null || pendingWorkspaceGaze.Values.Any(p => SameActorBinding(p.Binding, binding)));
		if (!recordingGaze&&ActorLaneEnabled(binding,"gaze"))
		{
			if (TimelineMath.SampleActorGaze(timeline, time, out ActorGazePose pose))
			{
				if (UseSavedPoint(1, pose.TorsoEnabled, pose.TorsoFollowCamera, pose.TorsoTarget, pose.TorsoNativeTargetId, pose.TorsoNativeMode))
				{ pose.TorsoNativeMode = 3; pose.TorsoNativeTargetId = 0; }
				if (UseSavedPoint(2, pose.HeadEnabled, pose.HeadFollowCamera, pose.HeadTarget, pose.HeadNativeTargetId, pose.HeadNativeMode))
				{ pose.HeadNativeMode = 3; pose.HeadNativeTargetId = 0; }
				if (UseSavedPoint(4, pose.EyesEnabled, pose.EyesFollowCamera, pose.EyesTarget, pose.EyesNativeTargetId, pose.EyesNativeMode))
				{ pose.EyesNativeMode = 3; pose.EyesNativeTargetId = 0; }
				actorGazeDriver.TryApply(binding, pose);

				// Older takes can retain both an object ID and an observed world point.
				// Keep an authored object target while it is available.
				bool UseSavedPoint(uint mask, bool enabled, bool followCamera, Vector3 target, ulong id, uint? mode) =>
					(pose.Channels & mask) != 0 && enabled && !followCamera && mode == 1 &&
					target != Vector3.Zero && ActorRootKeyframe.IsFinitePosition(target) &&
					!actorGazeDriver.TryGetTargetWorldPosition(id, out _);
			}
			else ReleasePlaybackGaze(binding);
		}
		// The native-eye track is always sampled during GPose actor recording.
		if (!recordingActor) ApplyNativeEyeAtTime(timeline, binding, time);
	}

	private void ApplyActorWorkspaceGazeAtTime(float time)
	{
		foreach (TimelineActorEntity actorWorkspacePlaybackEntry in GetActorWorkspacePlaybackEntries())
		{
			ApplyActorGazeAtTime(actorWorkspacePlaybackEntry.AnimationTimeline, actorWorkspacePlaybackEntry.Binding, ActorAnimationTime(actorWorkspacePlaybackEntry,time));
		}
	}

	private void ApplyAllActorAnimationTrackGazesAtTime(float time)
	{
		foreach (ActorAnimationTrack actorAnimationTrack in ActorAnimationTracks)
		{
			ApplyActorGazeAtTime(actorAnimationTrack.Timeline, actorAnimationTrack.Binding, time);
		}
	}

	private void PreviewActorGazeAt(float time)
	{
		if (TryGetActorEditorBinding(out ActorBinding binding))
		{
			ApplyActorGazeAtTime(ActorAnimationTimeline, binding, time);
		}
	}

	private bool TryGetActorEditorBinding(out ActorBinding binding)
	{
		// Root playback, capture and camera follow can temporarily bind the root driver to a peer.
		TimelineActorEntity selectedActorWorkspaceEntry = SelectedActorWorkspaceEntry;
		if (selectedActorWorkspaceEntry != null)
		{
			binding = selectedActorWorkspaceEntry.Binding;
			return true;
		}
		ActorBinding currentBinding = actorDriver.CurrentBinding;
		if (currentBinding == null)
		{
			BindCurrentActor();
			currentBinding = actorDriver.CurrentBinding;
		}
		binding = currentBinding ?? new ActorBinding();
		return currentBinding != null;
	}

	private static void ApplyManualChannel(ActorGazePose pose, ActorGazeKeyframe frame)
	{
		pose.Channels |= frame.Channel switch { ActorGazeChannel.Torso => 1u, ActorGazeChannel.Head => 2u, ActorGazeChannel.Eyes => 4u, _ => 0u };
		if (frame.Channel == ActorGazeChannel.Torso)
		{
			pose.TorsoEnabled = frame.Enabled;
			pose.TorsoTarget = frame.Target;
			pose.TorsoNativeMode = frame.NativeMode; pose.TorsoNativeTargetId = frame.NativeTargetId; pose.TorsoFollowCamera = frame.FollowCamera;
		}
		else if (frame.Channel == ActorGazeChannel.Head)
		{
			pose.HeadEnabled = frame.Enabled;
			pose.HeadTarget = frame.Target;
			pose.HeadNativeMode = frame.NativeMode; pose.HeadNativeTargetId = frame.NativeTargetId; pose.HeadFollowCamera = frame.FollowCamera;
		}
		else
		{
			pose.EyesEnabled = frame.Enabled;
			pose.EyesTarget = frame.Target;
			pose.EyesNativeMode = frame.NativeMode; pose.EyesNativeTargetId = frame.NativeTargetId; pose.EyesFollowCamera = frame.FollowCamera;
		}
	}

	private static ActorGazeChannel PrimaryGazeChannel(ActorGazeEditMode mode)
	{
		return mode switch
		{
			ActorGazeEditMode.Torso => ActorGazeChannel.Torso, 
			ActorGazeEditMode.Eyes => ActorGazeChannel.Eyes, 
			_ => ActorGazeChannel.Head, 
		};
	}

	private static IReadOnlyList<ActorGazeChannel> GazeChannelsForMode(ActorGazeEditMode mode)
	{
		if (mode == ActorGazeEditMode.HeadAndTorso)
		{
			return new ActorGazeChannel[2]
			{
				ActorGazeChannel.Torso,
				ActorGazeChannel.Head
			};
		}
		return new ActorGazeChannel[1] { PrimaryGazeChannel(mode) };
	}

	private static void FillGazeFrameFromPose(ActorGazeKeyframe frame, ActorGazePose pose, ActorGazeChannel channel)
	{
		frame.Channel = channel;
		switch (channel)
		{
		case ActorGazeChannel.Torso:
			frame.Enabled = pose.TorsoEnabled;
			frame.Target = pose.TorsoTarget;
			break;
		case ActorGazeChannel.Head:
			frame.Enabled = pose.HeadEnabled;
			frame.Target = pose.HeadTarget;
			break;
		case ActorGazeChannel.Eyes:
			frame.Enabled = pose.EyesEnabled;
			frame.Target = pose.EyesTarget;
			break;
		}
	}

	private float EnsureUniqueActorGazeTime(float time, ActorGazeChannel channel)
	{
		while (ActorAnimationTimeline.GazeKeyframes.Any((ActorGazeKeyframe x) => x.Channel == channel && Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private void SelectActorGazeKeyframeById(string id, bool preview)
	{
		int num = ActorAnimationTimeline.GazeKeyframes.FindIndex((ActorGazeKeyframe x) => x.Id == id);
		if (num >= 0)
		{
			SelectActorGazeKeyframe(num, preview);
		}
	}

	private static ActorGazeKeyframe CloneActorGazeFrame(ActorGazeKeyframe frame)
	{
		return new ActorGazeKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Channel = frame.Channel,
			Enabled = frame.Enabled,
			Target = frame.Target,
			NativeMode = frame.NativeMode, NativeTargetId = frame.NativeTargetId, TargetActorSlot = frame.TargetActorSlot, FollowCamera = frame.FollowCamera,
			Interpolation = frame.Interpolation
		};
	}

	public void PrepareNewActorVfxEvent()
	{
		float time = Math.Max(0f, ActorVfxState.CurrentTime);
		ActorVfxState.SelectedKeyframeId = null;
		manualActorVfxFrame = new ActorVfxEventKeyframe
		{
			Time = time,
			TargetMode = ActorVfxTargetMode.Self
		};
	}

	public void SetActorVfxCurrentTime(float time)
	{
		ActorVfxState.CurrentTime = Math.Max(0f, time);
		ActorAnimationState.CurrentTime = ActorVfxState.CurrentTime;
		manualActorVfxFrame.Time = ActorVfxState.CurrentTime;
	}

	public bool PlayManualActorVfx()
	{
		if (SelectedActorWorkspaceEntry is { UsesLocalPresentation: true } mirror)
			return RequestLocalRoomTargetVfxPreview(mirror, manualActorVfxFrame);
		ActorBinding actorAnimationPlaybackBinding = GetActorAnimationPlaybackBinding();
		if (actorAnimationPlaybackBinding != null)
		{
			return actorVfxDriver.TryPlayManual(actorAnimationPlaybackBinding, manualActorVfxFrame);
		}
		return false;
	}

	public void AddActorVfxEventAtCurrentTime()
	{
		ActorVfxEventKeyframe frame = CloneActorVfxFrame(manualActorVfxFrame);
		frame.Id = NewKeyframeId();
		frame.Time = EnsureUniqueActorVfxTime(ActorVfxState.CurrentTime);
		ActorAnimationTimeline.VfxEvents.Add(frame);
		SortActorAnimationTimeline();
		SyncActorAnimationStateDuration();
		SelectActorVfxKeyframe(ActorAnimationTimeline.VfxEvents.FindIndex((ActorVfxEventKeyframe x) => x.Id == frame.Id), preview: false);
	}

	public void OverwriteActorVfxEventAtCurrentTime()
	{
		float time = Math.Max(0f, ActorVfxState.CurrentTime);
		ActorVfxEventKeyframe frame = CloneActorVfxFrame(manualActorVfxFrame);
		frame.Time = time;
		int num = ActorAnimationTimeline.VfxEvents.FindIndex((ActorVfxEventKeyframe x) => Math.Abs(x.Time - time) < 0.0005f);
		if (num >= 0)
		{
			frame.Id = ActorAnimationTimeline.VfxEvents[num].Id;
			ActorAnimationTimeline.VfxEvents[num] = frame;
		}
		else
		{
			frame.Id = NewKeyframeId();
			ActorAnimationTimeline.VfxEvents.Add(frame);
		}
		SortActorAnimationTimeline();
		SyncActorAnimationStateDuration();
		SelectActorVfxKeyframe(ActorAnimationTimeline.VfxEvents.FindIndex((ActorVfxEventKeyframe x) => x.Id == frame.Id), preview: false);
	}

	public void DeleteSelectedActorVfxEvent()
	{
		if (ActorVfxState.SelectedKeyframeId != null)
		{
			ActorAnimationTimeline.VfxEvents.RemoveAll((ActorVfxEventKeyframe x) => x.Id == ActorVfxState.SelectedKeyframeId);
			ForgetGroupMember("vfx", ActorVfxState.SelectedKeyframeId);
			ActorVfxState.SelectedKeyframeId = null;
			SyncActorAnimationStateDuration();
		}
	}

	public void SelectActorVfxKeyframe(int index, bool preview)
	{
		if (index >= 0 && index < ActorAnimationTimeline.VfxEvents.Count)
		{
			ActorVfxEventKeyframe actorVfxEventKeyframe = ActorAnimationTimeline.VfxEvents[index];
			ActorVfxState.SelectedKeyframeId = actorVfxEventKeyframe.Id;
			ActorVfxState.CurrentTime = actorVfxEventKeyframe.Time;
			ActorAnimationState.CurrentTime = actorVfxEventKeyframe.Time;
			manualActorVfxFrame = CloneActorVfxFrame(actorVfxEventKeyframe);
			if (preview)
			{
				PlayManualActorVfx();
			}
		}
	}

	private void TriggerVfxAtOrBefore(ActorAnimationTimeline timeline, ActorBinding binding, float time, bool preview = false)
	{
        if(!ActorLaneEnabled(binding,"vfx"))return;
		ActorVfxEventKeyframe actorVfxEventKeyframe = (from x in timeline.VfxEvents
			where x.Time <= time
			orderby x.Time
			select x).LastOrDefault();
		if (actorVfxEventKeyframe != null)
		{
			if (binding.LocalEntityGeneration != 0) TryPlayLocalMirrorVfx(binding, actorVfxEventKeyframe, preview);
			else if (preview) actorVfxDriver.TryPreview(binding, actorVfxEventKeyframe);
			else actorVfxDriver.TryPlay(binding, actorVfxEventKeyframe);
		}
	}

	private void TriggerVfxEvents(ActorAnimationTimeline timeline, ActorBinding binding, float previousTime, float currentTime)
	{
        if(!ActorLaneEnabled(binding,"vfx"))return;
		if (currentTime < previousTime)
		{
			TriggerVfxAtOrBefore(timeline, binding, currentTime);
			return;
		}
		foreach (ActorVfxEventKeyframe item in from x in timeline.VfxEvents
			where x.Time > previousTime && x.Time <= currentTime
			orderby x.Time
			select x)
		{
			if (binding.LocalEntityGeneration != 0) TryPlayLocalMirrorVfx(binding, item);
			else actorVfxDriver.TryPlay(binding, item);
		}
	}

    private void TriggerLoopedVfxEvents(TimelineActorEntity actor, float previous, float current, float period, int wraps)
    {
        var timeline = actor.AnimationTimeline;
        if (timeline.VfxEvents.Count == 0 || !ActorLaneEnabled(actor.Binding, "vfx")) return;
        for (int i = 0; i < wraps; i++)
        {
            TriggerVfxEvents(timeline, actor.Binding, previous, period);
            previous = -1; // Include the zero-time cue in the new cycle.
        }
        TriggerVfxEvents(timeline, actor.Binding, previous, current);
    }

	private float EnsureUniqueActorVfxTime(float time)
	{
		time = Math.Max(0f, time);
		while (ActorAnimationTimeline.VfxEvents.Any((ActorVfxEventKeyframe x) => Math.Abs(x.Time - time) < 0.0005f))
		{
			time += 0.001f;
		}
		return time;
	}

	private static ActorVfxEventKeyframe CloneActorVfxFrame(ActorVfxEventKeyframe frame)
	{
		return new ActorVfxEventKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			DisplayId = frame.DisplayId,
			ResourcePath = frame.ResourcePath,
			TargetMode = frame.TargetMode
		};
	}
}

