#nullable enable
using System;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Timeline;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace TimelineRecorder.Game;

// Shared AAA mount lifecycle. Native create, draw readiness and child animation are
// independent steps. Callers must prove ownership of the specific actor first.
internal sealed unsafe class NativeMountTransition
{
	public ushort? PendingMount;
	public ushort? DesiredMount;
	public bool AttemptedMountRecovery;
	public int MountCreates, MountRemoves;
	public long MountRequestAt;
	public long MountDrawAt;
	public nint MountDraw;
	public ushort MountAnimation;
	private ushort unavailableRemoteAnimation;

	internal static ActorMountFrame? Read(NativeCharacter* actor, bool remotePlayback = false)
	{
		var child = actor->Mount.MountObject;
		ushort mount = actor->Mount.MountId;
		if (mount == 0) return child == null ? new(0, 0, 1) : null;
		if (child == null || child->GameObject.DrawObject == null) return null;
		if (remotePlayback && (!RemoteMountOwned(actor, child) || child->GameObject.DrawObject->LoadState != 3 ||
			ActionTimelineSequencer.MemberFunctionPointers.GetSlotSpeed == null)) return null;
		ushort animation = ActorAnimationDriver.ReadCurrentTimeline(child, 0);
		float speed = child->Timeline.TimelineSequencer.GetSlotSpeed(0);
		return new(mount, animation, float.IsFinite(speed) ? Math.Clamp(speed, 0f, 8f) : 1f);
	}


	internal bool TrySet(NativeCharacter* actor, ushort mount, bool remotePlayback = false)
	{
		if (actor->GameObject.DrawObject == null) return false;
		var child = actor->Mount.MountObject;
		bool alreadyDismounted = remotePlayback && mount == 0 && RemoteDismounted(actor, child);
		if (remotePlayback && !alreadyDismounted && !RemoteMountOwned(actor, child)) return false;
		if (DesiredMount != mount)
		{
			DesiredMount = mount;
			ResetRequests();
		}
		if (alreadyDismounted) return true;
		if (mount > short.MaxValue || mount != 0 &&
			!global::Brio.Resources.GameDataProvider.Instance.GetExcelSheet<Lumina.Excel.Sheets.Mount>().HasRow(mount)) return false;
		if (FFXIVClientStructs.FFXIV.Client.Game.Character.MountContainer.Addresses.CreateAndSetupMount.Value == 0) return false;
		if (actor->Mount.MountId != mount || (mount == 0 && child != null))
		{
			ushort request = mount != 0 && (actor->Mount.MountId != 0 || child != null) ? (ushort)0 : mount;
			long now = Environment.TickCount64;
			if (PendingMount == request && now - MountRequestAt < 1500) return false;
			if (request == 0 ? MountRemoves >= 2 : MountCreates >= 2) return false;
			if (request == 0) MountRemoves++; else MountCreates++;
			PendingMount = request;
			MountRequestAt = now;
			MountDraw = 0;
			MountAnimation = 0;
			actor->Mount.CreateAndSetupMount((short)request, 0, 0, 0, 0, 0, 0);
			return false;
		}
		if (mount != 0)
		{
			if (child == null)
			{
				long now = Environment.TickCount64;
				if (PendingMount == null)
				{
					PendingMount = mount;
					MountRequestAt = now;
				}
				else if (!AttemptedMountRecovery && now - MountRequestAt >= 1500)
				{
					AttemptedMountRecovery = true;
					PendingMount = 0;
					MountRequestAt = now;
					actor->Mount.CreateAndSetupMount(0, 0, 0, 0, 0, 0, 0);
				}
				return false;
			}
			if (MountDraw != (nint)child ||
				(child->GameObject.DrawObject == null && Environment.TickCount64 - MountDrawAt >= 500))
			{
				if (!child->GameObject.IsReadyToDraw()) return false;
				child->GameObject.EnableDraw();
				MountDraw = (nint)child;
				MountDrawAt = Environment.TickCount64;
			}
			if (child->GameObject.DrawObject == null ||
				remotePlayback && child->GameObject.DrawObject->LoadState != 3) return false;
			actor->Mode = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes.Mounted;
			actor->ModeParam = 0;
		}
		else if (actor->Mode == FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes.Mounted)
		{
			actor->Mode = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes.Normal;
			actor->ModeParam = 0;
		}
		PendingMount = null;
		return true;
	}

	internal void ResetRequests()
	{
		PendingMount = null;
		AttemptedMountRecovery = false;
		MountCreates = MountRemoves = 0;
	}


	internal bool TryApply(NativeCharacter* actor, ActorMountFrame mount, bool remotePlayback = false)
	{
		if (!TrySet(actor, mount.Id, remotePlayback)) return false;
		if (mount.Id == 0 || mount.Animation == 0) return true;
		var child = actor->Mount.MountObject;
		if (child == null || (nint)child != MountDraw) return false;
		// The mounted model is ready even when this client lacks an optional child animation.
		if (!global::Brio.Resources.GameDataProvider.Instance.ActionTimelines.HasRow(mount.Animation) ||
			remotePlayback && (ActionTimelineSequencer.MemberFunctionPointers.SetSlotTimeline == null ||
				ActionTimelineSequencer.MemberFunctionPointers.SetSlotSpeed == null ||
				ActionTimelineSequencer.MemberFunctionPointers.GetSlotSpeed == null))
		{
			if (remotePlayback) unavailableRemoteAnimation = mount.Animation;
			return true;
		}
		if (MountAnimation != mount.Animation || ActorAnimationDriver.ReadCurrentTimeline(child, 0) != mount.Animation)
		{
			child->Timeline.TimelineSequencer.SetSlotTimeline(0, mount.Animation);
			MountAnimation = mount.Animation;
		}
		child->Timeline.TimelineSequencer.SetSlotSpeed(0, mount.Speed);
		return true;
	}

	internal bool MatchesRemotePlayback(NativeCharacter* actor, ActorMountFrame mount)
	{
		var child = actor->Mount.MountObject;
		if (mount.Id == 0) return RemoteDismounted(actor, child);
		if (actor->Mount.MountId != mount.Id || !RemoteMountOwned(actor, child)) return false;
		if (child == null || (nint)child != MountDraw || child->GameObject.DrawObject == null ||
			child->GameObject.DrawObject->LoadState != 3 ||
			actor->Mode != FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes.Mounted) return false;
		return mount.Animation == 0 || mount.Animation == unavailableRemoteAnimation ||
			(ActorAnimationDriver.ReadCurrentTimeline(child, 0) == mount.Animation &&
				MathF.Abs(child->Timeline.TimelineSequencer.GetSlotSpeed(0) - mount.Speed) < .001f);
	}

	private static bool RemoteDismounted(NativeCharacter* actor, NativeCharacter* child) =>
		child == null && actor->Mount.MountId == 0 &&
		actor->Mode != FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes.Mounted;

	internal static NativeCharacter* ResolveRemoteMount(NativeCharacter* actor)
	{
		var child = actor->Mount.MountObject;
		return child != null && RemoteMountOwned(actor, child) ? child : null;
	}

	internal static void SetRemoteVisibility(NativeCharacter* actor, bool visible)
	{
		var child = ResolveRemoteMount(actor);
		if (child == null) return;
		if (!visible) child->GameObject.RenderFlags |= VisibilityFlags.Model;
		else if (child->GameObject.DrawObject != null && child->GameObject.DrawObject->LoadState == 3)
			child->GameObject.RenderFlags &= ~VisibilityFlags.Model;
	}

	private static bool RemoteMountOwned(NativeCharacter* actor, NativeCharacter* child) =>
		actor->Mount.OwnerObject == actor &&
		(child == null || (child != actor && child->GameObject.ObjectKind == ObjectKind.Mount &&
			NativeCharacter.MemberFunctionPointers.GetParentCharacter != null && child->GetParentCharacter() == actor));
}
