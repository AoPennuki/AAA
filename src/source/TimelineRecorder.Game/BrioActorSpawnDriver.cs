// Core creation/copy/position/draw/delete flow extracted from Brio 0.8.0.12
// Game/Actor/ActorSpawnService.cs and ActorRedrawService.cs (GPL-3.0).
// Host adaptation: AAA owns only allocations it made, polls Brio's draw-ready
// sequence on its framework update, and uses its own timeline entity manager.
using System;
using Brio.Game.Actor.Extensions;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Timeline;
using NativeCharacter=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CopyFlags=FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterSetupContainer.CopyFlags;

namespace TimelineRecorder.Game;
public sealed unsafe class BrioActorSpawnDriver : IActorSpawnDriver
{
	private sealed class Owned
	{
		public ushort Index; public nint Address; public ActorBinding Binding=null!;
		public bool PresentationOnly;
		public bool AwaitingDraw=true; public int DrawTicks; public ActorWeaponVisibility Weapons;
		public readonly NativeMountTransition Mount = new();
		public LocalRoomEntityDriver.ModelOutline Outline;
		public (ActorMountFrame Frame, long Until)? MountPlayback;
	}
	private readonly IClientState client;
	private readonly IObjectTable objects;
	private readonly IPluginLog log;
	private readonly Dictionary<ushort,Owned> owned=new();
	private uint territory; private bool gpose, logged, disposed; private int lifetimeSweep;
	public string Status { get; private set; }="尚未生成 AAA 虚拟角色。";
	internal Func<bool>? CanSampleDetachedLocalPlayer { get; init; }
	public bool CanSpawn => !disposed && (client.IsLoggedIn || client.IsGPosing) && objects.LocalPlayer!=null;
	public BrioActorSpawnDriver(IClientState client,IObjectTable objects,IPluginLog log)
	{ this.client=client;this.objects=objects;this.log=log;territory=client.TerritoryType;gpose=client.IsGPosing;logged=client.IsLoggedIn; }
	public bool TryClone(ActorBinding? source,out ActorBinding created) => Clone(source, null, out created);

	public bool TryCloneNamed(ActorBinding? source,string name,out ActorBinding created) => Clone(source, name, out created);

	private bool Clone(ActorBinding? source,string? name,out ActorBinding created)
	{
		created=new(); Update();
		if(!CanSpawn) {Status="当前没有可复制的场景角色。";return false;}
		var original=source==null?objects.LocalPlayer:ActorResolver.Resolve(source,objects) as ICharacter;
		if(original==null) {Status="要复制的角色当前不可用。";return false;}
		var manager=ClientObjectManager.Instance();if(manager==null)return false;
		uint index=uint.MaxValue;
		try
		{
			// Brio's ordinary CreateBattleCharacter allocation, not a fake timeline row.
			// Companion copying is disabled here; it remains a separate later feature.
			// Brio SpawnFlags.ReserveCompanionSlot reserves the client slot used by MountObject.
			index=manager->CreateBattleCharacter(param:1);
			if(index==uint.MaxValue || index>ushort.MaxValue) {Status="客户端未能分配虚拟角色单位。";return false;}
			var target=manager->GetObjectByIndex((ushort)index);
			if(target==null)throw new InvalidOperationException("Created character pointer is null.");
			RegisterWithGPose(target);
			var src=(NativeCharacter*)original.Address;
            var weapons=new ActorWeaponVisibility(src->DrawData.Weapon(FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer.WeaponSlot.MainHand).IsHidden,src->DrawData.Weapon(FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer.WeaponSlot.OffHand).IsHidden,src->DrawData.Weapon(FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer.WeaponSlot.System).IsHidden,src->DrawData.IsWeaponHidden);
			CopyFlags flags=CopyFlags.WeaponHiding|CopyFlags.Position;
			// Original Brio double-copy for Penumbra/Glamourer compatibility.
			target->CharacterSetup.CopyFromCharacter(src,flags);
			target->CharacterSetup.CopyFromCharacter(target,CopyFlags.None);
            BrioActorAppearanceDriver.WriteWeaponFlags(target,weapons);
			if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || !WriteName(&target->GameObject,name))
			{
				int number=1;
				while(objects.Any(actor=>actor.Name.TextValue==$"虚拟单位 {number}"))number++;
				WriteName(&target->GameObject,$"虚拟单位 {number}");
			}
			var position=src->GameObject.Position;
			if(src->GameObject.DrawObject!=null && src->GameObject.DrawObject->IsVisible)position=src->GameObject.DrawObject->Object.Position;
			target->GameObject.DefaultPosition=position;target->GameObject.Position=position;
			target->GameObject.Rotation=src->GameObject.Rotation;target->GameObject.DefaultRotation=src->GameObject.Rotation;
			var wrapper=objects.CreateObjectReference((nint)target) as ICharacter;
			if(wrapper==null)throw new InvalidOperationException("Created unit is not a character.");
			created=ActorResolver.Snapshot(wrapper);
			owned.Add((ushort)index,new(){Index=(ushort)index,Address=(nint)target,Binding=created,Weapons=weapons});
			Status=client.IsGPosing?"已生成虚拟角色，等待模型绘制。":"已在普通场景分配虚拟角色，等待模型绘制（新分支待实测）。";
			return true;
		}
		catch(Exception ex)
		{
			if(index!=uint.MaxValue && index<=ushort.MaxValue)manager->DeleteObjectByIndex((ushort)index,0);
			Status="虚拟角色生成失败："+ex.Message;log.Warning(ex,"Brio actor creation failed");return false;
		}
	}
	private static bool WriteName(GameObject* actor,string name)
	{
		if(string.IsNullOrWhiteSpace(name)||Encoding.UTF8.GetByteCount(name)>63)return false;
		fixed(byte* pointer=actor->Name){var bytes=new Span<byte>(pointer,64);bytes.Clear();Encoding.UTF8.GetBytes(name.AsSpan(),bytes);}return true;
	}
	private void RegisterWithGPose(NativeCharacter* actor)
	{
		// This is the same early-return boundary as Brio GPoseService.
		if(!client.IsGPosing)return;
		var ef=EventFramework.Instance();if(ef!=null)ef->EventSceneModule.EventGPoseController.AddCharacterToGPose(actor);
	}
	private ICharacter? ResolveOwned(Owned item)
	{
		var manager=ClientObjectManager.Instance();if(manager==null)return null;
		var current=manager->GetObjectByIndex(item.Index);
		if((nint)current!=item.Address)return null;
		var wrapper=objects.CreateObjectReference(item.Address) as ICharacter;
		return wrapper!=null && ActorResolver.SameLifetime(item.Binding,wrapper)?wrapper:null;
	}
	private Owned? FindOwned(ActorBinding actor)
	{
		// Clones can share valid IDs too. Ownership must identify the exact table
		// occupant, and expire before an explicit UI action in a new scene.
		if(disposed||territory!=client.TerritoryType||logged&&!client.IsLoggedIn||gpose&&!client.IsGPosing)return null;
		foreach(var item in owned.Values)
		{
			var current=ResolveOwned(item);
			if(current!=null&&ActorResolver.SameLifetime(actor,current))return item;
		}
		return null;
	}
	public bool Owns(ActorBinding actor)=>FindOwned(actor)!=null;

	void IActorSpawnDriver.UpdateSelectionOutline(ActorBinding? selected)
	{
		if (disposed || territory != client.TerritoryType || logged && !client.IsLoggedIn ||
			gpose && !client.IsGPosing) return;
		foreach (var item in owned.Values)
		{
			bool selectedAddress = selected != null && selected.NativeAddress == item.Address;
			if (!selectedAddress && !item.Outline.IsApplied) continue;
			if (ResolveOwned(item) is not { } current)
			{
				item.Outline = default;
				continue;
			}
			bool highlight = selectedAddress && !item.AwaitingDraw && ActorResolver.SameLifetime(selected!, current);
			item.Outline.Update(((NativeCharacter*)current.Address)->GameObject.DrawObject, highlight);
		}
	}

	public ushort? ReadMount(ActorBinding binding)
	{
		if (ResolveMountSource(binding) is not { } actor) return null;
		return ((NativeCharacter*)actor.Address)->Mount.MountId;
	}

	public ActorMountFrame? ReadMountFrame(ActorBinding binding)
	{
		if (ResolveMountSource(binding) is not { } live) return null;
		return NativeMountTransition.Read((NativeCharacter*)live.Address);
	}

	private ICharacter? ResolveMountSource(ActorBinding binding)
	{
		bool loggedIn = client.IsLoggedIn;
		if (!loggedIn && CanSampleDetachedLocalPlayer == null) return null;
		var actor = NativeRoomObjectIdentity.ResolveSlot(objects, binding);
		if (actor == null || loggedIn) return actor;
		return objects.LocalPlayer?.Address == actor.Address &&
			CanSampleDetachedLocalPlayer?.Invoke() == true ? actor : null;
	}

	public bool TrySetMount(ActorBinding binding, ushort mount)
	{
		var ownedActor = FindOwned(binding);
		if (ownedActor == null || ownedActor.AwaitingDraw) return false;
		return ownedActor.Mount.TrySet((NativeCharacter*)ownedActor.Address, mount);
	}

	public bool TryApplyMountFrame(ActorBinding binding, ActorMountFrame mount)
	{
		if (!mount.IsValid || FindOwned(binding) is not { } owner) return false;
		if (owner.MountPlayback?.Frame != mount)
			owner.MountPlayback = (mount, Environment.TickCount64 + 4000);
		if (!ApplyMountFrame(binding, mount)) return false;
		owner.MountPlayback = null;
		return true;
	}

	private bool ApplyMountFrame(ActorBinding binding, ActorMountFrame mount)
	{
		return FindOwned(binding) is { AwaitingDraw: false } owner &&
			owner.Mount.TryApply((NativeCharacter*)owner.Address, mount);
	}
	public bool IsReady(ActorBinding actor) {var item=FindOwned(actor);if(item==null||item.AwaitingDraw)return false;var native=(NativeCharacter*)item.Address;return native->GameObject.DrawObject!=null;}
	public bool TryDelete(ActorBinding actor)
	{
		var item=FindOwned(actor);if(item==null)return false;
		var manager=ClientObjectManager.Instance();if(manager==null)return false;
		manager->DeleteObjectByIndex(item.Index,0);owned.Remove(item.Index);Status="已删除 AAA 生成的虚拟角色。";return true;
	}
    public bool TryRestrictToPresentation(ActorBinding actor)
    {
        if (FindOwned(actor) is not { } owned || ResolveOwned(owned) == null) return false;
        owned.PresentationOnly = true;
        HideNativeTarget((GameObject*)owned.Address);
        return true;
    }

    public bool IsPresentationOnly(ActorBinding actor) => FindOwned(actor)?.PresentationOnly == true;

    internal static void HideNativeTarget(GameObject* actor)
    {
        if ((actor->TargetableStatus & ObjectTargetableFlags.IsTargetable) == 0) return;
        actor->TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
        actor->UpdateFlags |= ObjectUpdateFlags.TargetableStatus;
    }

	public void Update()
	{
		if(disposed)return;
		if(territory!=client.TerritoryType || logged&&!client.IsLoggedIn)owned.Clear(); // The scene owns teardown across zoning/logout.
		else if(gpose&&!client.IsGPosing)DestroyOwned();
		else if(!gpose&&client.IsGPosing)foreach(var item in owned.Values)if(ResolveOwned(item)!=null)RegisterWithGPose((NativeCharacter*)item.Address);
		territory=client.TerritoryType;gpose=client.IsGPosing;logged=client.IsLoggedIn;
		if(owned.Count==0)return;
		bool pending=false;foreach(var item in owned.Values)if(item.AwaitingDraw||item.MountPlayback.HasValue||item.PresentationOnly){pending=true;break;}
		if(!pending && ++lifetimeSweep%30!=0)return;
		foreach(var item in owned.Values.ToArray())
		{
			var wrapper=ResolveOwned(item);if(wrapper==null){owned.Remove(item.Index);continue;}
			if (item.PresentationOnly) HideNativeTarget((GameObject*)item.Address);
			if (!item.AwaitingDraw)
			{
				if (item.MountPlayback is { } mount &&
					(Environment.TickCount64 >= mount.Until || ApplyMountFrame(item.Binding, mount.Frame)))
					item.MountPlayback = null;
				continue;
			}
			if(++item.DrawTicks<2)continue;
			var actor=(NativeCharacter*)item.Address;
			if (actor->GameObject.IsReadyToDraw())
            {
                actor->GameObject.EnableDraw();
                if (item.PresentationOnly) HideNativeTarget(&actor->GameObject);
                BrioActorAppearanceDriver.WriteWeaponFlags(actor, item.Weapons);
                item.AwaitingDraw = false;
                Status = "虚拟角色已启用绘制。";
            }
			else if(item.DrawTicks>100) {Status="虚拟角色模型未就绪，已清理本次创建。";TryDelete(item.Binding);}
		}
	}
	private void DestroyOwned()
	{
		var manager=ClientObjectManager.Instance();if(manager!=null)foreach(var item in owned.Values.ToArray())if(ResolveOwned(item)!=null)manager->DeleteObjectByIndex(item.Index,0);
		owned.Clear();
	}
	public void Dispose(){if(disposed)return;if(territory!=client.TerritoryType || logged&&!client.IsLoggedIn)owned.Clear();else DestroyOwned();disposed=true;}
}
