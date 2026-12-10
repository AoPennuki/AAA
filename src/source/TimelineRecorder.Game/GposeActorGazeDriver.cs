using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Animation;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;
using Ktisis.Structs.Actors;

namespace TimelineRecorder.Game;

public sealed class GposeActorGazeDriver : IActorGazeDriver, IActorGazePlaybackDriver, IDisposable
{

	[UnmanagedFunctionPointer(CallingConvention.ThisCall)]
	private delegate sbyte ApplyLookAtDelegate(nint controller, ref Gaze target, int channel, nint unknown);

	[UnmanagedFunctionPointer(CallingConvention.ThisCall)]
	private delegate void ControlGazeDelegate(nint lookAt);
	private Hook<ControlGazeDelegate>? controlGazeHook;
	private readonly IGameInteropProvider interop;
	private readonly Func<Vector3?> cameraPosition;
	private readonly Func<bool> isExternalPoseActive;
	private Vector3? currentCameraPosition;
	private bool observedGposeState;
	private readonly Func<nint,bool>? modelReadyFixture;

	private sealed class ActiveGaze
	{
		public required ActorBinding Binding;
		public required ActorGazePose Pose;
		public Func<ActorBinding, ICharacter?>? RemoteResolver;
		public nint ActorAddress, DrawAddress;
		public uint Owned;
		public ActorGazePose? LivePose;
		public uint PlaybackChannels;
		public readonly Gaze[] Last = new Gaze[3];
		public readonly Gaze[] Original = new Gaze[3];
        public readonly Dictionary<ulong,(ActorBinding Binding,nint Address)> Targets=new();
	}

	private const string ApplyLookAtSignature = "E8 ?? ?? ?? ?? 8B D6 48 8B CF E8 ?? ?? ?? ?? EB 2A";

	private const int TorsoChannel = 0;

	private const int HeadChannel = 1;

	private const int EyesChannel = 2;

	private readonly ISigScanner scanner;

	private readonly IClientState clientState;

	private readonly ITargetManager targetManager;

	private readonly IObjectTable objectTable;

	private readonly IPluginLog log;

	private readonly Dictionary<string, ActiveGaze> activeGazes = new Dictionary<string, ActiveGaze>(StringComparer.Ordinal);
	private readonly List<ActiveGaze> updateGazeSnapshot = new();
	private readonly HashSet<string> yieldedActors = new(StringComparer.Ordinal);

	private ApplyLookAtDelegate? applyLookAt;

	private bool initializationAttempted;
	private string? initializationError;

	public string Status { get; private set; } = "GPose 上身、头部与眼神控制尚未启用。";

	public bool IsGPosing => clientState.IsGPosing;
	public bool IsExternalPoseActive => isExternalPoseActive();

	public bool IsAvailable => EnsureInitialized();
	internal Func<ulong, ActorBinding?>? ReadReadyRemoteTarget { private get; set; }
	internal Func<bool>? IsSceneAvailable { private get; set; }

	private bool CanAccessScene => IsSceneAvailable?.Invoke() != false;

	public GposeActorGazeDriver(ISigScanner scanner, IClientState clientState, ITargetManager targetManager, IObjectTable objectTable, IPluginLog log, IGameInteropProvider interop, Func<Vector3?> cameraPosition, Func<bool>? isExternalPoseActive = null, Func<nint,bool>? modelReadyFixture = null)
	{
		this.modelReadyFixture = modelReadyFixture;
		this.interop = interop;
		this.cameraPosition = cameraPosition;
		this.isExternalPoseActive = isExternalPoseActive ?? (() => false);
		this.scanner = scanner;
		this.clientState = clientState;
		observedGposeState = clientState.IsGPosing;
		this.targetManager = targetManager;
		this.objectTable = objectTable;
		this.log = log;
	}

	// Ktisis ActorPropertyList.GetCameraLerpFor: start halfway toward the camera.
	public bool TryGetDefaultTarget(ActorBinding binding, out Vector3 target)
	{
		target = default;
		var actor = ResolveActor(binding);
		if (actor == null || actor.Address == 0) return false;
		var position = actor.Position;
		var camera = cameraPosition();
		target = camera.HasValue ? Vector3.Lerp(position, camera.Value, .5f) : position;
		return float.IsFinite(target.X) && float.IsFinite(target.Y) && float.IsFinite(target.Z);
	}

	public unsafe bool TryRead(ActorBinding binding, out ActorGazePose pose)
	{
		pose = new ActorGazePose();
		if (!CanAccessScene) return false;
		IGameObject gameObject = ResolveActor(binding);
		if (!(gameObject is ICharacter) || gameObject.Address == IntPtr.Zero)
		{
			Status = "找不到唯一匹配的注视角色，请核对演员绑定与对象索引。";
			return false;
		}
		try
		{
			CharacterLookAtController* controller = &((Character*)gameObject.Address)->LookAt.Controller;
			bool torso = ReadChannel(controller, 0, out var enabled, out var target, out var mode, out var objectId);
			bool head = ReadChannel(controller, 1, out var enabled2, out var target2, out var mode2, out var objectId2);
			bool eyes = ReadChannel(controller, 2, out var enabled3, out var target3, out var mode3, out var objectId3);
			pose = new ActorGazePose
			{
				Channels = (torso ? 1u : 0u) | (head ? 2u : 0u) | (eyes ? 4u : 0u),
				TorsoEnabled = enabled,
				TorsoTarget = target, TorsoNativeMode = mode, TorsoNativeTargetId = objectId,
				HeadEnabled = enabled2,
				HeadTarget = target2, HeadNativeMode = mode2, HeadNativeTargetId = objectId2,
				EyesEnabled = enabled3,
				EyesTarget = target3, EyesNativeMode = mode3, EyesNativeTargetId = objectId3
			};
			if (activeGazes.TryGetValue(BindingKey(binding), out var active) && active.ActorAddress == gameObject.Address)
			{
				var control = ClonePose(active.Pose);
				control.Channels &= active.Owned;
				control.ControlledChannels = control.Channels;
				// The game's selection may change its solver output after our write.
				// Keep the authored target for both the editor and room capture.
				pose = WithOtherChannels(control, pose);
			}
			if (pose.TorsoEnabled && pose.TorsoNativeMode == 1 &&
				TryReadEffectiveObjectPoint((Character*)gameObject.Address, 0, out var torsoPoint))
			{
				pose.TorsoTarget = torsoPoint;
				pose.ResolvedObjectChannels |= 1u;
			}
			if (pose.HeadEnabled && pose.HeadNativeMode == 1 &&
				TryReadEffectiveObjectPoint((Character*)gameObject.Address, 1, out var headPoint))
			{
				pose.HeadTarget = headPoint;
				pose.ResolvedObjectChannels |= 2u;
			}
			if (pose.EyesEnabled && pose.EyesNativeMode == 1 &&
				TryReadEffectiveObjectPoint((Character*)gameObject.Address, 2, out var eyesPoint))
			{
				pose.EyesTarget = eyesPoint;
				pose.ResolvedObjectChannels |= 4u;
			}
			Status = initializationError ?? (yieldedActors.Contains(BindingKey(binding)) ? "注视已让给其他控制，请先释放后重新启用。" : $"已读取 {gameObject.Name}（对象索引 {gameObject.ObjectIndex}）的上身、头部与眼神目标" + (IsGPosing ? "。" : "（普通场景）。"));
			return pose.Channels != 0;
		}
		catch (Exception ex)
		{
			Status = "读取注视目标失败：" + ex.GetType().Name;
			log.Warning(ex, "Failed to read GPose gaze state.");
			return false;
		}
	}

	public bool TryApplyLive(ActorBinding binding, ActorGazePose pose) => ApplyLive(binding, pose, null);

	internal bool TryApplyRemoteLive(ActorBinding binding, ActorGazePose pose, Func<ActorBinding, ICharacter?> resolver) =>
		ApplyLive(binding, pose, resolver);

	private bool ApplyLive(ActorBinding binding, ActorGazePose pose, Func<ActorBinding, ICharacter?>? resolver)
	{
		ObserveGposeTransition();
		string key = BindingKey(binding);
		activeGazes.TryGetValue(key, out var active);
		uint disabled = ((pose.Channels & 1) != 0 && !pose.TorsoEnabled ? 1u : 0u)
			| ((pose.Channels & 2) != 0 && !pose.HeadEnabled ? 2u : 0u)
			| ((pose.Channels & 4) != 0 && !pose.EyesEnabled ? 4u : 0u);
		var live = WithOtherChannels(pose, active?.LivePose);
		var merged = WithOtherChannels(pose, active?.Pose);
		live.Channels &= ~disabled;
		merged.Channels &= ~disabled;
		bool result = ApplyPose(binding, merged, out active, reselectTargets: true, remoteResolver: resolver);
		if (active != null)
		{
			// An invalid target can fail independently of another successfully applied channel.
			live.Channels &= active.Owned;
			active.LivePose = live.Channels == 0 ? null : live;
			active.PlaybackChannels &= ~pose.Channels;
			if (merged.Channels == 0) activeGazes.Remove(key);
		}
		return result;
	}

	public bool TryApply(ActorBinding binding, ActorGazePose pose) => ApplyPlayback(binding, pose, null, false);

	internal bool TryApplyRemote(ActorBinding binding, ActorGazePose pose, Func<ActorBinding, ICharacter?> resolver,
		bool rebindTargets) => ApplyPlayback(binding, pose, resolver, rebindTargets);

	private bool ApplyPlayback(ActorBinding binding, ActorGazePose pose, Func<ActorBinding, ICharacter?>? resolver,
		bool rebindTargets)
	{
		ObserveGposeTransition();
		string key = BindingKey(binding);
		var combined = activeGazes.TryGetValue(key, out var active) && active.LivePose is { } live &&
			(live.Channels & ~pose.Channels) != 0 ? WithOtherChannels(pose, live) : pose;
		bool result = ApplyPose(binding, combined, out active, rebindTargets, resolver);
		if (active != null) active.PlaybackChannels = pose.Channels;
		return result;
	}

	private static ActorGazePose WithOtherChannels(ActorGazePose pose, ActorGazePose? previous)
	{
		var merged = ClonePose(pose);
		if (previous == null) return merged;
		uint other = previous.Channels & ~pose.Channels;
		if ((other & 1) != 0)
		{
			merged.TorsoEnabled = previous.TorsoEnabled; merged.TorsoTarget = previous.TorsoTarget;
			merged.TorsoNativeMode = previous.TorsoNativeMode; merged.TorsoNativeTargetId = previous.TorsoNativeTargetId;
			merged.TorsoFollowCamera = previous.TorsoFollowCamera;
		}
		if ((other & 2) != 0)
		{
			merged.HeadEnabled = previous.HeadEnabled; merged.HeadTarget = previous.HeadTarget;
			merged.HeadNativeMode = previous.HeadNativeMode; merged.HeadNativeTargetId = previous.HeadNativeTargetId;
			merged.HeadFollowCamera = previous.HeadFollowCamera;
		}
		if ((other & 4) != 0)
		{
			merged.EyesEnabled = previous.EyesEnabled; merged.EyesTarget = previous.EyesTarget;
			merged.EyesNativeMode = previous.EyesNativeMode; merged.EyesNativeTargetId = previous.EyesNativeTargetId;
			merged.EyesFollowCamera = previous.EyesFollowCamera;
		}
		merged.Channels |= other;
		return merged;
	}

	void IActorGazePlaybackDriver.ReleasePlayback(ActorBinding? binding)
	{
		ObserveGposeTransition();
		if (binding != null)
		{
			if (activeGazes.TryGetValue(BindingKey(binding), out var active)) ReleasePlayback(active);
			return;
		}
		if (activeGazes.Count != 0)
			foreach (var active in new List<ActiveGaze>(activeGazes.Values)) ReleasePlayback(active);
	}

	private void ReleasePlayback(ActiveGaze active)
	{
		if (active.PlaybackChannels == 0) return;
		if (active.LivePose == null) Reset(active.Binding);
		else if (ApplyPose(active.Binding, active.LivePose, out _)) active.PlaybackChannels = 0;
	}

	void IActorGazePlaybackDriver.ReleasePlaybackExcept(IReadOnlyCollection<ActorBinding> preserved)
	{
		ObserveGposeTransition();
		var identities = preserved.Select(BindingKey).ToHashSet(StringComparer.Ordinal);
		foreach (var active in activeGazes.Where(pair => !identities.Contains(pair.Key)).Select(pair => pair.Value).ToArray())
			ReleasePlayback(active);
	}

	private bool ApplyPose(ActorBinding binding, ActorGazePose pose, out ActiveGaze? submitted, bool reselectTargets = false,
		Func<ActorBinding, ICharacter?>? remoteResolver = null)
	{
		submitted = null;
		if (!CanAccessScene || SuspendForExternalPose()) return false;
		string key = BindingKey(binding);
		activeGazes.TryGetValue(key, out var active);
		remoteResolver ??= active?.RemoteResolver;
		var readyActor = ResolveActor(binding, remoteResolver);
        if(readyActor is not ICharacter||readyActor.Address==0||!IsModelReady(readyActor.Address)){Status="模型注视控制器尚未就绪，已保留当前注视状态。";return false;}
		if (!EnsureInitialized())
		{
			return false;
		}
		if (pose.TorsoFollowCamera || pose.HeadFollowCamera || pose.EyesFollowCamera) currentCameraPosition = cameraPosition();
		if (yieldedActors.Contains(key)) { Status = "注视已让给其他控制，请释放后重新启用。"; return false; }
		if (active == null)
		{
			active = CreateActive(binding, pose, readyActor);
			activeGazes[key] = active;
		}
		else active.Pose = ClonePose(pose);
		active.RemoteResolver = remoteResolver;
		if (reselectTargets) active.Targets.Clear();
		else if (remoteResolver != null) ForgetUnusedRemoteTargets(active, pose);
		bool result = ApplyNow(binding, pose);
		activeGazes.TryGetValue(key, out submitted);
		return result;
	}

	private static void ForgetUnusedRemoteTargets(ActiveGaze active, ActorGazePose pose)
	{
		foreach (ulong id in active.Targets.Keys)
		{
			bool usedByTorso = (pose.Channels & 1u) != 0 && pose.TorsoEnabled && !pose.TorsoFollowCamera &&
				pose.TorsoNativeMode == 1 && pose.TorsoNativeTargetId == id;
			bool usedByHead = (pose.Channels & 2u) != 0 && pose.HeadEnabled && !pose.HeadFollowCamera &&
				pose.HeadNativeMode == 1 && pose.HeadNativeTargetId == id;
			bool usedByEyes = (pose.Channels & 4u) != 0 && pose.EyesEnabled && !pose.EyesFollowCamera &&
				pose.EyesNativeMode == 1 && pose.EyesNativeTargetId == id;
			if (!usedByTorso && !usedByHead && !usedByEyes) active.Targets.Remove(id);
		}
	}

	public void Update()
	{
		if (!CanAccessScene) return;
		ObserveGposeTransition();
		if (SuspendForExternalPose()) return;
		if (activeGazes.Count == 0 || !EnsureInitialized()) return;
		currentCameraPosition = cameraPosition();
		updateGazeSnapshot.Clear();
		updateGazeSnapshot.AddRange(activeGazes.Values);
		try
		{
			foreach (ActiveGaze item in updateGazeSnapshot) ApplyNow(item.Binding, item.Pose);
		}
		finally { updateGazeSnapshot.Clear(); }
	}

	// Ktisis ActorPropertyList.DrawGazeTab disables gaze editing while posing.
	// Reads and position capture remain available while writes are suspended.
	private bool SuspendForExternalPose()
	{
		if (!IsExternalPoseActive) return false;
		if (activeGazes.Count != 0) ResetAll();
		Status = "Ktisis 姿态模式已启用，注视写入已释放；仍可读取和记录参数。";
		return true;
	}

	private void ObserveGposeTransition()
	{
		bool current = IsGPosing;
		if (current == observedGposeState) return;
		observedGposeState = current;
		ResetAll();
		Status = "场景模式已切换，原演员的注视控制已释放。";
	}

	public void Reset(ActorBinding binding)
	{
		string key = BindingKey(binding);
		if (activeGazes.TryGetValue(key, out var active)) Release(active);
		activeGazes.Remove(key);
		yieldedActors.Remove(key);
	}

	public void ResetAll()
	{
		foreach (var active in new List<ActiveGaze>(activeGazes.Values)) Release(active);
		ForgetScene();
		Status = "上身、头部与眼神覆盖已释放。";
	}

	internal void ForgetScene()
	{
		activeGazes.Clear();
		yieldedActors.Clear();
	}

	public void Dispose()
	{
		try { ResetAll(); }
		finally
		{
			controlGazeHook?.Dispose();
			controlGazeHook = null;
			applyLookAt = null;
		}
	}

	private bool EnsureInitialized()
	{
		if (applyLookAt != null)
		{
			return true;
		}
		if (initializationAttempted)
		{
			return false;
		}
		initializationAttempted = true;
		try
		{
			nint num = scanner.ScanText("E8 ?? ?? ?? ?? 8B D6 48 8B CF E8 ?? ?? ?? ?? EB 2A");
			if (num == IntPtr.Zero)
			{
				Status = initializationError = "当前游戏版本未找到可靠的 LookAt 控制入口；可以读取，但无法写入。";
				return false;
			}
			applyLookAt = Marshal.GetDelegateForFunctionPointer<ApplyLookAtDelegate>(num);
			nint solver = scanner.ScanText("E8 ?? ?? ?? ?? 48 83 C3 08 48 83 EF 01 75 CF");
			if (solver == IntPtr.Zero) throw new InvalidOperationException("Ktisis gaze solver not found.");
			controlGazeHook = interop.HookFromAddress<ControlGazeDelegate>(solver, ControlGazeDetour);
			controlGazeHook.Enable();
			Status = "GPose LookAt 控制入口已就绪。";
			return true;
		}
		catch (Exception ex)
		{
			controlGazeHook?.Dispose(); controlGazeHook = null; applyLookAt = null;
			Status = initializationError = "初始化 LookAt 控制失败，当前只能读取：" + ex.GetType().Name;
			log.Warning(ex, "Failed to initialize GPose gaze driver.");
			return false;
		}
	}

	// Ktisis ActorModule.ControlGazeDetour applies the actor's gaze immediately
	// before the client solver. Always call the original, including on failure.
	private unsafe ActiveGaze? FindActiveGaze(nint lookAt)
	{
		foreach (var active in activeGazes.Values)
			if ((nint)(&((Character*)active.ActorAddress)->LookAt) == lookAt) return active;
		return null;
	}

	private unsafe void ControlGazeDetour(nint lookAt)
	{
		try
		{
			if (!CanAccessScene) return;
			// The client invokes this solver for unrelated visible actors too.
			// Match the owned LookAt address before resolving objects or allocating.
			var match = FindActiveGaze(lookAt);
			if (match == null) return;
			ObserveGposeTransition();
			if (SuspendForExternalPose()) return;
			if (match.Pose.TorsoFollowCamera || match.Pose.HeadFollowCamera || match.Pose.EyesFollowCamera)
				currentCameraPosition = cameraPosition();
			ApplyNow(match.Binding, match.Pose);
		}
		catch (Exception ex) { log.Warning(ex, "Ktisis-style gaze update failed before solve."); }
		finally { controlGazeHook!.Original(lookAt); }
	}

	private static unsafe ActiveGaze CreateActive(ActorBinding binding, ActorGazePose pose, IGameObject actor)
	{
		var active = new ActiveGaze { Binding = CloneBinding(binding), Pose = ClonePose(pose), ActorAddress = actor.Address,
			DrawAddress = (nint)((Character*)actor.Address)->GameObject.DrawObject };
		var native = &((Character*)actor.Address)->LookAt.Controller;
		for (int i=0; i<3; i++) active.Original[i] = ReadNative(native, i);
		return active;
	}

	private unsafe void Release(ActiveGaze active)
	{
		if (active.Owned == 0 || applyLookAt == null || !CanAccessScene) return;
		var actor = ResolveActor(active.Binding);
		if (actor is not ICharacter || actor.Address != active.ActorAddress || actor.Address == 0
			|| (nint)((Character*)actor.Address)->GameObject.DrawObject != active.DrawAddress) return;
		if (!IsModelReady(actor.Address)) return;
		try
		{
			var controller = &((Character*)actor.Address)->LookAt.Controller;
			for (int i=0; i<3; i++)
			{
				if ((active.Owned & (1u << i)) == 0 || !SameNative(active.Last[i], ReadNative(controller, i))) continue;
				var original = active.Original[i];
				applyLookAt((nint)controller, ref original, i, 0);
			}
		}
		catch (Exception ex) { log.Warning(ex, "Failed to release gaze controls."); }
	}

	private static bool SameNative(Gaze a, Gaze b) => a.Mode == b.Mode && a.Unk5 == b.Unk5
		&& (a.Mode == GazeMode.Object ? a.TargetId == b.TargetId : a.Mode is GazeMode.Rotate or GazeMode.Target ? Vector3.DistanceSquared(a.Pos, b.Pos) < 1e-10f : true);
	private static unsafe Gaze ReadNative(CharacterLookAtController* controller, int index)
	{
		ref var param = ref controller->Params[index].TargetParam;
		return Unsafe.As<CharacterLookAtTargetParam, Gaze>(ref param);
	}

	private unsafe bool ApplyNow(ActorBinding binding, ActorGazePose pose)
	{
		if (!CanAccessScene) return false;
		IGameObject gameObject = ResolveActor(binding);
		ApplyLookAtDelegate applyLookAtDelegate = applyLookAt;
		if (!(gameObject is ICharacter) || gameObject.Address == IntPtr.Zero || applyLookAtDelegate == null)
		{
			return false;
		}
		if (!IsModelReady(gameObject.Address))
		{
			Status = "当前模型不支持人形注视，或注视控制器尚未就绪；已保留关键帧。";
			return false;
		}
		try
		{
			string key = BindingKey(binding);
			if (!activeGazes.TryGetValue(key, out var active)) return false;
			if (active.ActorAddress != gameObject.Address)
			{ activeGazes.Remove(key); yieldedActors.Add(key); Status = "注视演员已更换，已停止写入。"; return false; }
			var native = &((Character*)gameObject.Address)->LookAt.Controller;
			var drawAddress = (nint)((Character*)gameObject.Address)->GameObject.DrawObject;
			if (active.DrawAddress != drawAddress)
			{
				active.DrawAddress = drawAddress;
				active.Owned = 0;
			}
			// Match Ktisis: while explicitly controlled, write immediately before
			// the client solver even if the client has refreshed its target fields.
			// Comparing those fields to the previous write incorrectly surrendered
			// control as soon as the game updated them.
			uint requested = pose.Channels & 7u;
			uint invalid = 0;
			if ((requested & 1u) != 0 && (!ValidChannel(active,pose.TorsoEnabled, pose.TorsoTarget, pose.TorsoNativeMode, pose.TorsoNativeTargetId))) invalid |= 1u;
			if ((requested & 2u) != 0 && (!ValidChannel(active,pose.HeadEnabled, pose.HeadTarget, pose.HeadNativeMode, pose.HeadNativeTargetId))) invalid |= 2u;
			if ((requested & 4u) != 0 && (!ValidChannel(active,pose.EyesEnabled, pose.EyesTarget, pose.EyesNativeMode, pose.EyesNativeTargetId))) invalid |= 4u;
			requested &= ~invalid;
			for (int i=0; i<3; i++)
			{
				uint mask = 1u << i;
				if ((active.Owned & mask) != 0 && (requested & mask) == 0)
				{
					if (SameNative(active.Last[i], ReadNative(native, i)))
					{ var original = active.Original[i]; applyLookAtDelegate((nint)native, ref original, i, 0); }
					active.Owned &= ~mask;
				}
				else if ((active.Owned & mask) == 0 && (requested & mask) != 0) active.Original[i] = ReadNative(native, i);
			}
			nint controller = (nint)native;
			Gaze target = CreateResolvedTarget(active,pose.TorsoEnabled, pose.TorsoFollowCamera ? currentCameraPosition ?? pose.TorsoTarget : pose.TorsoTarget, pose.TorsoFollowCamera ? 3u : pose.TorsoNativeMode, pose.TorsoNativeTargetId);
			Gaze target2 = CreateResolvedTarget(active,pose.HeadEnabled, pose.HeadFollowCamera ? currentCameraPosition ?? pose.HeadTarget : pose.HeadTarget, pose.HeadFollowCamera ? 3u : pose.HeadNativeMode, pose.HeadNativeTargetId);
			Gaze target3 = CreateResolvedTarget(active,pose.EyesEnabled, pose.EyesFollowCamera ? currentCameraPosition ?? pose.EyesTarget : pose.EyesTarget, pose.EyesFollowCamera ? 3u : pose.EyesNativeMode, pose.EyesNativeTargetId);
			// Ktisis stores the last camera position in its actor gaze state. If
			// the active camera temporarily disappears, keep that last position.
			if (currentCameraPosition is Vector3 camera)
			{
				if (pose.TorsoFollowCamera) active.Pose.TorsoTarget = camera;
				if (pose.HeadFollowCamera) active.Pose.HeadTarget = camera;
				if (pose.EyesFollowCamera) active.Pose.EyesTarget = camera;
				if (active.LivePose is { } live)
				{
					if (live.TorsoFollowCamera) live.TorsoTarget = camera;
					if (live.HeadFollowCamera) live.HeadTarget = camera;
					if (live.EyesFollowCamera) live.EyesTarget = camera;
				}
			}
			var gaze = new ActorGaze();
			if ((requested & 1) != 0) gaze[GazeControl.Torso] = target;
			if ((requested & 2) != 0) gaze[GazeControl.Head] = target2;
			if ((requested & 4) != 0) gaze[GazeControl.Eyes] = target3;
			ApplyKtisisGaze(controller, gaze, applyLookAtDelegate);
			// Recorded explicit disabled keys also need to clear their channel.
			if ((requested & 1) != 0 && target.Mode == GazeMode.Disabled) applyLookAtDelegate(controller, ref target, 0, IntPtr.Zero);
			if ((requested & 2) != 0 && target2.Mode == GazeMode.Disabled) applyLookAtDelegate(controller, ref target2, 1, IntPtr.Zero);
			if ((requested & 4) != 0 && target3.Mode == GazeMode.Disabled) applyLookAtDelegate(controller, ref target3, 2, IntPtr.Zero);
			for (int i=0; i<3; i++) if ((requested & (1u << i)) != 0) active.Last[i] = ReadNative(native, i);
			active.Owned = requested;
			Status = invalid != 0 ? "部分注视目标无效或不可用；其他通道仍在播放。" : $"正在控制 {gameObject.Name} 的上身、头部与眼神目标。";
			return invalid == 0;
		}
		catch (Exception ex)
		{
			activeGazes.Remove(BindingKey(binding));
			Status = "应用注视目标失败：" + ex.GetType().Name;
			log.Warning(ex, "Failed to apply GPose gaze state.");
			return false;
		}
	}

	private unsafe bool IsModelReady(nint address)
	{
		if (modelReadyFixture != null) return modelReadyFixture(address);
		var actor = (Character*)address;
		if (actor == null || actor->GameObject.DrawObject == null) return false;
		var model = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)actor->GameObject.DrawObject;
		// A visible monster is not a ready human LookAt controller. The native
		// setter dereferences its owner/model; managed catch cannot catch that AV.
		return model->GetModelType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human
			&& actor->LookAt.Controller.OwnerObject != null && actor->LookAt.Controller.ParamCount >= 3;
	}

	// Ktisis 0.4.1.2 ActorModule.ControlGazeDetour: retain its original
	// per-channel loop and mode translation; AAA supplies the actor binding.
	private static void ApplyKtisisGaze(nint controller, ActorGaze gaze, ApplyLookAtDelegate actorLookAt)
	{
		for (var i = -1; i < 3; i++)
		{
			var type = (GazeControl)i;
			var ctrl = gaze[type];
			if (ctrl.Mode != 0)
			{
				if (ctrl.Mode == GazeMode._KtisisFollowCam_) ctrl.Mode = GazeMode.Target;
				if (ctrl.Mode == GazeMode._KtisisFollowGizmo_) ctrl.Mode = GazeMode.Target;
				actorLookAt(controller, ref ctrl, (int)type, IntPtr.Zero);
				if (type == GazeControl.All) break;
			}
		}
	}

	private unsafe bool TryReadEffectiveObjectPoint(Character* actor, int channel, out Vector3 point)
	{
		point = default;
		if (actor == null || (uint)channel >= 3 || !IsModelReady((nint)actor)) return false;
		var controller = &actor->LookAt.Controller;
		if (controller->ParamCount <= channel) return false;
		var current = ReadNative(controller, channel);
		if (current.Mode == GazeMode.Target)
		{
			// The existing driver already submitted an absolute point for this channel.
			point = current.Pos;
			return FinitePoint(point);
		}
		var draw = actor->GameObject.DrawObject;
		if (current.Mode != GazeMode.Object || draw == null || draw->LoadState != 3 ||
			controller->ParamCount <= channel || !IsModelReady((nint)actor)) return false;
		var skeleton = ((CharacterBase*)draw)->Skeleton;
		var module = skeleton == null ? null : skeleton->LookAtIkModule;
		if (module == null || module->Skeleton != skeleton || module->Groups == null ||
			module->GroupCount > 64 || module->PartialSkeletonCount == 0) return false;

		// The CN native look-at controller passes this signed group index to its point setter.
		const int groupIndexOffset = 0x1BC;
		ref var param = ref controller->Params[channel];
		int groupIndex = ((sbyte*)Unsafe.AsPointer(ref param))[groupIndexOffset];
		if ((uint)groupIndex >= module->GroupCount) return false;
		var group = module->Groups[groupIndex];
		if (group == null || (group->Flags & LookAtIkModule.GroupFlags.IsEnabled) == 0) return false;
		point = group->TargetPosition;
		return FinitePoint(point);
	}

	private static bool FinitePoint(Vector3 point) =>
		float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

	private unsafe bool ReadChannel(CharacterLookAtController* controller, int channel, out bool enabled, out Vector3 target, out uint mode, out ulong objectId)
	{
		// An object target stores its ID in the same union as Pos.
		var raw = ReadNative(controller, channel);
		mode = (uint)raw.Mode; objectId = mode == 1 ? raw.TargetId.Id : 0;
		enabled = mode != 0; target = mode == 1 ? Vector3.Zero : raw.Pos;
		if (!enabled && (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z))) target = Vector3.Zero;
		// Ktisis displays the field even when an object target is unset.
		// Write validation is separate; an empty ID must not hide all three channels.
		return mode <= 3 && float.IsFinite(target.X) && float.IsFinite(target.Y) && float.IsFinite(target.Z);
	}

	private bool ValidChannel(ActiveGaze active,bool enabled, Vector3 target, uint? nativeMode, ulong objectId)
	{
		if (!enabled) return true;
		uint mode = nativeMode ?? 3;
		return mode switch
		{
			1 => TryResolveGazeObject(active,objectId,out _,out _),
			2 or 3 => float.IsFinite(target.X) && float.IsFinite(target.Y) && float.IsFinite(target.Z),
			_ => false
		};
	}

    private unsafe bool TryResolveGazeObject(ActiveGaze active,ulong id,out Vector3 position,out bool worldPoint)
    {
        position=default;worldPoint=false;var actor=ResolveObjectId(id);
        if(id==0||actor==null||actor.Address==0)return false;
        var nativeId=(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectId)id;
        worldPoint=nativeId.Type==2||actor.ObjectIndex>=200;
        if(!worldPoint)return true;
        if(active.Targets.TryGetValue(id,out var saved))
        {
            if (saved.Address != actor.Address || !ActorResolver.SameLifetime(saved.Binding, actor) ||
                saved.Binding.LocalEntityGeneration != 0 && active.RemoteResolver?.Invoke(saved.Binding)?.Address != actor.Address)
                return false;
        }
        else
        {
            var target = active.RemoteResolver != null ? ReadReadyRemoteTarget?.Invoke(id) : null;
            active.Targets[id] = (target ?? ActorResolver.Snapshot(actor), actor.Address);
        }
        var native=(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
        position=actor.Position;
        if(native->DrawObject!=null)position=native->DrawObject->Object.Position;
        float height=native->Height;
        position.Y+=float.IsFinite(height)&&height>.01f?height*.85f:1.2f;
        return float.IsFinite(position.X)&&float.IsFinite(position.Y)&&float.IsFinite(position.Z);
    }
    private Gaze CreateResolvedTarget(ActiveGaze active,bool enabled,Vector3 target,uint? mode,ulong id)
    {
        if(enabled&&mode==1&&TryResolveGazeObject(active,id,out var point,out bool worldPoint)&&worldPoint)return CreateTarget(true,point,3,0);
        return CreateTarget(enabled,target,mode,id);
    }

	internal bool TryReadAppliedMirrorTargetPoint(ActorBinding binding, ActorGazeChannel channel, ulong targetId,
		out Vector3 point)
	{
		point = default;
		int index = (int)channel;
		if (!CanAccessScene || targetId == 0 || (uint)index >= 3 ||
			!activeGazes.TryGetValue(BindingKey(binding), out var active) ||
			(active.Owned & (1u << index)) == 0 || active.Last[index].Mode != GazeMode.Target ||
			ReadReadyRemoteTarget?.Invoke(targetId) == null) return false;
		point = active.Last[index].Pos;
		return true;
	}

	public unsafe bool TryGetTargetWorldPosition(ulong id, out Vector3 target)
	{
		target = default;
		if (!CanAccessScene || id == 0 || ResolveObjectId(id) is not ICharacter actor || actor.Address == 0) return false;
		var native = &((Character*)actor.Address)->GameObject;
		float height = native->Height;
		bool localCarrier = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectId)id).Type == 2 ||
			actor.ObjectIndex >= 200;
		Vector3 root = localCarrier && native->DrawObject != null && native->DrawObject->LoadState == 3
			? native->DrawObject->Object.Position : actor.Position;
		target = root + Vector3.UnitY * (float.IsFinite(height) && height > .01f ? height * .85f : 1.2f);
		return float.IsFinite(target.X) && float.IsFinite(target.Y) && float.IsFinite(target.Z);
	}

	private static Gaze CreateTarget(bool enabled, Vector3 target, uint? nativeMode, ulong objectId)
	{
		uint mode = enabled ? nativeMode ?? 3u : 0u;
		var result = new Gaze { Mode = (GazeMode)mode };
		if (mode == 1) result.TargetId = objectId; else if (mode is 2 or 3) result.Pos = target;
		return result;
	}

    public unsafe bool TryGetTargetId(ActorBinding binding,out ulong id)
    {
        id=0;
        if (!CanAccessScene) return false;
        var actor=NativeRoomObjectIdentity.ResolveSlot(objectTable,binding);
        if (actor == null || !NativeRoomObjectIdentity.TryReadRegistered(
            (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address, out var registered)) return false;
        id=registered.Id;
        return true;
    }

	private IGameObject? ResolveActor(ActorBinding binding)
	{
		return ResolveActor(binding, activeGazes.GetValueOrDefault(BindingKey(binding))?.RemoteResolver);
	}

	private IGameObject? ResolveActor(ActorBinding binding, Func<ActorBinding, ICharacter?>? remoteResolver) =>
		remoteResolver == null ? ActorResolver.Resolve(binding, objectTable, targetManager.Target) : remoteResolver(binding);

	private unsafe IGameObject? ResolveObjectId(ulong id)
	{
        var native=NativeRoomObjectIdentity.Lookup((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectId)id);
        if (native == null || native->ObjectIndex >= objectTable.Length) return null;
        var live = objectTable[native->ObjectIndex];
        return live?.Address == (nint)native && NativeRoomObjectIdentity.TryReadRegistered(native, out var registered) &&
            registered.Id == id ? live : null;
	}

	private static string BindingKey(ActorBinding binding)
	{
		if (binding.LocalEntityGeneration != 0)
			return $"{binding.GameObjectId}:{binding.ObjectIndex}:{binding.NativeAddress}:{binding.LocalEntityGeneration}";
		return $"{binding.GameObjectId}:{binding.EntityId}:{binding.ObjectIndex}:{binding.DataId}:{binding.Name}";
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

	private static ActorGazePose ClonePose(ActorGazePose pose)
	{
		return new ActorGazePose
		{
			Time = pose.Time, Channels = pose.Channels, ControlledChannels = pose.ControlledChannels,
			TorsoEnabled = pose.TorsoEnabled,
			TorsoTarget = pose.TorsoTarget, TorsoNativeMode = pose.TorsoNativeMode, TorsoNativeTargetId = pose.TorsoNativeTargetId, TorsoFollowCamera = pose.TorsoFollowCamera,
			HeadEnabled = pose.HeadEnabled,
			HeadTarget = pose.HeadTarget, HeadNativeMode = pose.HeadNativeMode, HeadNativeTargetId = pose.HeadNativeTargetId, HeadFollowCamera = pose.HeadFollowCamera,
			EyesEnabled = pose.EyesEnabled,
			EyesTarget = pose.EyesTarget, EyesNativeMode = pose.EyesNativeMode, EyesNativeTargetId = pose.EyesNativeTargetId, EyesFollowCamera = pose.EyesFollowCamera
		};
	}
}
