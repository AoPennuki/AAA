using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;

using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

using Ktisis.Interop.Hooking;
using Ktisis.Interop.Ipc;
using Ktisis.Scene.Entities.Game;
using Ktisis.Services.Game;

namespace Ktisis.Editor.Posing;

public unsafe delegate void SkeletonInitHandler(IGameObject owner, Skeleton* skeleton, ushort partialId);

public sealed class PosingModule : HookModule {
	private const string SetBoneSignature = "48 8B C4 48 89 58 18 55 56 57 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 0F 29 70 B8 0F 29 78 A8 44 0F 29 40 ?? 44 0F 29 48 ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B B1";
	private const string SyncBoneSignature = "48 83 EC 18 80 79 38 00";
	private const string PreserveBoneSignature = "4C 8B DC 53 56 57 41 56 41 57 48 81 EC ?? ?? ?? ?? 41 0F 29 73";
	private const string CalculateBoneSignature = "40 53 48 83 EC 10 4C 8B 49 28";

	// These are the four detours installed by FreezeWorldActor. Each prefix was
	// present in the same native routine in both inspected CN client builds.
	private static readonly (string Signature, int Length, string Digest)[] WorldPoseProof = [
		(SetBoneSignature, 46, "B7A5D730E3F48BDC035E10F22688915E9553566E586EAC3AF8A19CC1EF4DE3F4"),
		(SyncBoneSignature, 72, "873A727D511BB5E28A638A91229C5501903A607FF9B9273696FEF97590E4609A"),
		(PreserveBoneSignature, 64, "D1FF9EA71C3F5D6B255B51F26C28AC97DBBE5666FA1F6444F60EF7EC8CBAF09A"),
		(CalculateBoneSignature, 72, "FE63F2E7F1E59C451A252C2F99AE6A1C94FA6E3072C65CB275D2747289650244"),
	];

	internal static bool HasCompatibleWorldPoseHooks(ISigScanner scanner) {
		foreach (var (signature, length, digest) in WorldPoseProof) {
			if (!scanner.TryScanText(signature, out var address)) return false;
			var prefix = new byte[length];
			Marshal.Copy(address, prefix, 0, length);
			if (Convert.ToHexString(SHA256.HashData(prefix)) != digest) return false;
		}
		return true;
	}

	private readonly PosingManager Manager;
	private readonly ActorService _actors;
	private readonly IpcProvider _ipc;
	private volatile WorldPoseFreeze? _worldFreeze;

	public event SkeletonInitHandler? OnSkeletonInit;
	public event Action? OnDisconnect;

	public PosingModule(
		IHookMediator hook,
		PosingManager manager,
		ActorService actors,
		IpcProvider ipc
	) : base(hook) {
		this.Manager = manager;
		this._actors = actors;
		this._ipc = ipc;
	}
	
	// Module interface
	
	public bool IsEnabled { get; private set; }
	private volatile bool _groupPoseFreeze;

	public override void EnableAll() {
		this._groupPoseFreeze = true;
		base.EnableAll();
		this.IsEnabled = true;
		this._ipc.InvokePosingChanged(this.IsEnabled);
	}

	public override void DisableAll() {
		this._groupPoseFreeze = false;
		this.IsEnabled = false;
		try { base.DisableAll(); }
		finally { this.ReleaseWorldFreeze(); }
		this._ipc.InvokePosingChanged(this.IsEnabled);
	}

	internal void FreezeWorldActor(ActorEntity actor) {
		if (!this.IsInit || this.IsEnabled || WorldPoseFreeze.TryCreate(actor) is not { } freeze) return;
		this._worldFreeze = freeze;
		try {
			this._setBoneModelSpaceHook.Enable();
			this._syncModelSpaceHook.Enable();
			this._unknownDetour.Enable();
			this._calcBoneModelSpaceHook.Enable();
			this.IsEnabled = true;
			this._ipc.InvokePosingChanged(true);
			Ktisis.Log.Info($"Kawari pose frozen for object index {actor.Actor.ObjectIndex}.");
		} catch {
			this.DisableAll();
			throw;
		}
	}

	internal bool WorldFreezeExpired => this._worldFreeze is { IsCurrent: false };

	internal bool HoldsWorldActor(IGameObject actor) => this._worldFreeze?.Matches(actor) == true;

	private void ReleaseWorldFreeze() {
		var freeze = this._worldFreeze;
		this._worldFreeze = null;
		if (freeze == null) return;
		freeze.Release();
		Ktisis.Log.Info("Kawari actor pose released.");
	}

	public override void Dispose() {
		this.ReleaseWorldFreeze();
		base.Dispose();
	}
	
	// Posing hooks - thanks to perchbird (@lmcintyre) for his initial implementation of these.
	// https://github.com/ktisis-tools/Ktisis/pull/8
	
	// SetBoneModelSpace
	
	[Signature(SetBoneSignature, DetourName = nameof(SetBoneModelSpace))]
	private Hook<SetBoneModelSpaceDelegate> _setBoneModelSpaceHook = null!;
	private delegate ulong SetBoneModelSpaceDelegate(nint partial, ushort boneId, nint transform, bool enableSecondary, bool enablePropagate);

	private ulong SetBoneModelSpace(nint partial, ushort boneId, nint transform, bool enableSecondary, bool enablePropagate) =>
		this._groupPoseFreeze || this._worldFreeze?.ContainsPartial(partial) == true
			? boneId
			: this._setBoneModelSpaceHook.Original(partial, boneId, transform, enableSecondary, enablePropagate);
	
	// SyncModelSpace

	[Signature(SyncBoneSignature, DetourName = nameof(SyncModelSpace))]
	private Hook<SyncModelSpaceDelegate> _syncModelSpaceHook = null!;
	private unsafe delegate void SyncModelSpaceDelegate(hkaPose* pose);

	private unsafe void SyncModelSpace(hkaPose* pose) {
		if (this.Manager.IsSolvingIk || !this.HoldsPose(pose))
			this._syncModelSpaceHook.Original(pose);
		
		// do nothing
	}

	private unsafe bool HoldsPose(hkaPose* pose) => this._groupPoseFreeze || this._worldFreeze?.ContainsPose((nint)pose) == true;

	// call externally to overwrite posed face with unfrozen model pose
	public unsafe void SyncFaceModelSpace(ActorEntity actor) {
		var cBase = actor.GetCharacter();
		var skeleton = cBase->Skeleton;
		var pose = skeleton->PartialSkeletons[1].GetHavokPose(0);
		this._syncModelSpaceHook.Original(pose);
	}
	
	// CalcBoneModelSpace
	[Signature(PreserveBoneSignature, DetourName = nameof(DetourUnknown))]  // asm at 44 0F 11 50 ?? 48 8B 43 was causing drift, we jump over this function to avoid it
	private Hook<DetourUnknownFunctDelegate> _unknownDetour = null!;
	private unsafe delegate nint DetourUnknownFunctDelegate(nint a1, nint a2, hkaPose* a3);

	private unsafe nint DetourUnknown(nint a1, nint a2, hkaPose* a3) => this.HoldsPose(a3)
		? (nint)a3->BoneFlags.Data : this._unknownDetour.Original(a1, a2, a3);
	
	[Signature(CalculateBoneSignature, DetourName = nameof(CalcBoneModelSpace))]
	private Hook<CalcBoneModelSpaceDelegate> _calcBoneModelSpaceHook = null!;
	private unsafe delegate hkQsTransformf* CalcBoneModelSpaceDelegate(hkaPose* pose, int boneIdx);

	private unsafe hkQsTransformf* CalcBoneModelSpace(hkaPose* pose, int boneIdx) {
		if (this.Manager.IsSolvingIk || !this.HoldsPose(pose))
			return this._calcBoneModelSpaceHook.Original(pose, boneIdx);
		
		return pose->ModelPose.Data + boneIdx;
	}
	
	// LookAtIK

	[Signature("48 8B C4 48 89 58 08 48 89 70 10 F3 0F 11 58", DetourName = nameof(LookAtIK))]
	private Hook<LookAtIKDelegate> _lookAtIKHook = null!;
	private delegate nint LookAtIKDelegate(nint a1, nint a2, nint a3, float a4, nint a5, nint a6);

	private nint LookAtIK(nint a1, nint a2, nint a3, float a4, nint a5, nint a6) => nint.Zero;
	
	// KineDriver

	[Signature("48 8B C4 55 57 48 83 EC 58", DetourName = nameof(KineDriverDetour))]
	private Hook<KineDriverDelegate> _kineDriverHook = null!;
	private delegate nint KineDriverDelegate(nint a1, nint a2);

	private nint KineDriverDetour(nint a1, nint a2) {
		return nint.Zero;
	}
	
	// AnimFrozen

	[Signature("E8 ?? ?? ?? ?? 0F B6 F8 84 C0 74 12", DetourName = nameof(AnimFrozen))]
	private Hook<AnimFrozenDelegate> _animFrozenHook = null!;
	private delegate byte AnimFrozenDelegate(nint a1, int a2);

	private byte AnimFrozen(nint a1, int a2) => 1;
	
	// UpdatePos

	[Signature("E8 ?? ?? ?? ?? 84 DB 74 3A", DetourName = nameof(UpdatePosDetour))]
	private Hook<UpdatePosDelegate> _updatePosHook = null!;
	private delegate void UpdatePosDelegate(nint gameObject);

	private void UpdatePosDetour(nint gameObject) { }
	
	// Pose preservation handlers

	[Signature("E8 ?? ?? ?? ?? 48 C1 E5 08", DetourName = nameof(SetSkeletonDetour))]
	private Hook<SetSkeletonDelegate> _setSkeletonHook = null!;
	private unsafe delegate byte SetSkeletonDelegate(Skeleton* skeleton, ushort partialId, nint a3);
	private unsafe byte SetSkeletonDetour(Skeleton* skeleton, ushort partialId, nint a3) {
		var result = this._setSkeletonHook.Original(skeleton, partialId, a3);
		try {
			this.HandleRestoreState(skeleton, partialId);
		} catch (Exception err) {
			Ktisis.Log.Error($"Failed to handle SetSkeleton:\n{err}");
		}
		return result;
	}

	private unsafe void HandleRestoreState(Skeleton* skeleton, ushort partialId) {
		if (!this.Manager.IsValid || !this.IsEnabled || skeleton->PartialSkeletons == null) return;
		
		var partial = skeleton->PartialSkeletons[partialId];
		var pose = partial.GetHavokPose(0);
		if (pose == null) return;

		this._syncModelSpaceHook.Original(pose);

		var actor = this._actors.GetSkeletonOwner(skeleton);
		if (actor == null) return;
		Ktisis.Log.Verbose($"Restoring partial {partialId} for {actor.Name} ({actor.ObjectIndex})");
		
		if (partialId == 0)
			this._updatePosHook.Original(actor.Address);
		this.OnSkeletonInit?.Invoke(actor, skeleton, partialId);
	}

	[Signature("E8 ?? ?? ?? ?? 84 C0 0F 44 FE", DetourName = nameof(DisconnectDetour))]
	private Hook<DisconnectDelegate> _disconnectHook = null!;
	private delegate nint DisconnectDelegate(nint a1);

	private nint DisconnectDetour(nint a1) {
		try {
			this.OnDisconnect?.Invoke();
		} catch (Exception err) {
			Ktisis.Log.Error(err.ToString());
		}
		return this._disconnectHook.Original(a1);
	}
}
