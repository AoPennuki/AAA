// Native field assignments and redraw sequence extracted from Brio 0.8.0.12
// ActorAppearance.FromCharacter, ActorAppearanceService.SetCharacterAppearance
// and ActorRedrawService (GPL-3.0). The shader partial applies the original
// Brio native color override; target lock/revert compatibility uses the original
// Glamourer flow. Broader optional mod services remain separate work.
using System;
using System.Linq;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver : IActorAppearanceDriver
{
	private sealed class Owned
	{
		public ActorBinding Binding=null!;public nint Address;public ActorAppearance Original,Last;public AppearanceImportOptions Options;public ModelShaderOverride? OriginalShaders;
	}
	private sealed class Redraw
	{
		public ActorBinding Binding=null!;public nint Address;public int Ticks;public bool Enabled;public ActorAppearance Desired;
        public ActorAppearance Previous;
        public bool UseNpcPath;
		public bool GlamourerRevert,GlamourerHandled,GlamourerSucceeded=true;public int GlamourerDelay;
	}
	private readonly IClientState client;private readonly IObjectTable objects;private readonly IPluginLog log;
	private readonly IFramework? framework;
	private readonly BrioGlamourerCompatibility? glamourer;
	private readonly Func<ActorBinding,nint>? resolveFixture;
	private readonly Dictionary<string,Owned> manual=new(),playback=new();
	private readonly Dictionary<string,Redraw> redraws=new();
	private readonly HashSet<string> timeoutRestores=new();
	private uint territory;private bool logged,disposed;
	public string Status {get;private set;}="尚未读取角色外观。";
	public event Action<ActorBinding>? ModelRedrawn;
	public bool IsRedrawing(ActorBinding binding)=>redraws.Count!=0&&redraws.ContainsKey(Key(binding));
	public BrioActorAppearanceDriver(IClientState client,IObjectTable objects,IPluginLog log,Func<ActorBinding,nint>? resolve=null,IFramework? framework=null,BrioGlamourerCompatibility? glamourer=null,ISigScanner? scanner=null,IGameInteropProvider? interop=null)
	{modelScanner=scanner;modelInterop=interop;this.client=client;this.objects=objects;this.log=log;this.framework=framework;this.glamourer=glamourer;resolveFixture=resolve;territory=client.TerritoryType;logged=client.IsLoggedIn;}
	private static string Key(ActorBinding b) => b.LocalEntityGeneration == 0
		? $"{b.GameObjectId}:{b.EntityId}:{b.ObjectIndex}:{b.DataId}"
		: $"{b.GameObjectId}:{b.EntityId}:{b.ObjectIndex}:{b.DataId}:{b.LocalEntityGeneration}";
	internal Func<ActorBinding, bool>? CanAccessDetachedActor { private get; init; }
	internal Func<ActorBinding, ICharacter?>? ResolveAppearanceCarrier { private get; init; }
	internal Func<ActorBinding, bool>? UsesRemotePresentation { private get; init; }
	private Character* Resolve(ActorBinding b)
	{
		if(disposed||(!client.IsLoggedIn&&!client.IsGPosing&&CanAccessDetachedActor?.Invoke(b)!=true))return null;
		if(resolveFixture!=null)return (Character*)resolveFixture(b);
		return ResolveAppearanceActor(b) is { } actor ? (Character*)actor.Address : null;
	}
	private ICharacter? ResolveAppearanceActor(ActorBinding binding) =>
		binding.LocalEntityGeneration != 0 && ResolveAppearanceCarrier is { } resolve
			? resolve(binding)
            : NativeRoomObjectIdentity.ResolveSlot(objects, binding) ??
                (ActorResolver.Resolve(binding, objects) is ICharacter actor && ActorResolver.SameLifetime(binding, actor)
                    ? actor : null);
	public bool TryRead(ActorBinding binding,out ActorAppearance appearance)
	{
		appearance=new();var native=Resolve(binding);if(native==null)return false;
		appearance.ModelCharaId=native->ModelContainer.ModelCharaId;
		appearance.Customize=*(ActorCustomize*)&native->DrawData.CustomizeData;
		fixed(EquipmentModelId* slots=native->DrawData.EquipmentModelIds)appearance.Equipment=*(ActorEquipment*)slots;
		appearance.Weapons.MainHand=native->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).ModelId;
		appearance.Weapons.OffHand=native->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).ModelId;
		appearance.Facewear=native->DrawData.GlassesIds[0];appearance.ExtendedAppearance.Transparency=native->Alpha;
		appearance.Runtime.IsHatHidden=native->DrawData.IsHatHidden;
		appearance.Runtime.IsVisorToggled=native->DrawData.IsVisorToggled;
		appearance.Runtime.IsVieraEarsHidden=native->DrawData.VieraEarsHidden;
		appearance.Runtime.IsMainHandHidden=native->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).IsHidden;
		appearance.Runtime.IsOffHandHidden=native->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).IsHidden;
		appearance.Runtime.IsPropHandHidden=native->DrawData.Weapon(DrawDataContainer.WeaponSlot.System).IsHidden;
        if(TryReadWeaponVisibility(binding,out var weaponFlags)){appearance.Runtime.IsMainHandHidden=weaponFlags.MainHidden;appearance.Runtime.IsOffHandHidden=weaponFlags.OffHidden;appearance.Runtime.IsPropHandHidden=weaponFlags.PropHidden;}
		return true;
	}
	private static bool SameBase(ActorAppearance a,ActorAppearance b)=>a.ModelCharaId==b.ModelCharaId && a.Customize.Equals(b.Customize) && a.Equipment.Equals(b.Equipment) && a.Weapons.Equals(b.Weapons) && a.Facewear==b.Facewear && a.Runtime.Equals(b.Runtime) && a.ExtendedAppearance.Transparency==b.ExtendedAppearance.Transparency;
	private static readonly AppearanceImportOptions[] Channels=[AppearanceImportOptions.Customize,AppearanceImportOptions.Equipment,AppearanceImportOptions.Weapon,AppearanceImportOptions.ExtendedAppearance];
	private static bool SameChannel(ActorAppearance a,ActorAppearance b,AppearanceImportOptions channel)=>channel switch
	{
		AppearanceImportOptions.Customize=>a.ModelCharaId==b.ModelCharaId&&a.Customize.Equals(b.Customize),
		AppearanceImportOptions.Equipment=>a.Equipment.Equals(b.Equipment)&&a.Facewear==b.Facewear,
		AppearanceImportOptions.Weapon=>a.Weapons.Equals(b.Weapons),
		_=>a.Runtime.Equals(b.Runtime)&&a.ExtendedAppearance.Transparency==b.ExtendedAppearance.Transparency
	};
	private static ActorAppearance CopyChannel(ActorAppearance from,ActorAppearance into,AppearanceImportOptions channel)
	{
		switch(channel)
		{
		case AppearanceImportOptions.Customize:into.ModelCharaId=from.ModelCharaId;into.Customize=from.Customize;break;
		case AppearanceImportOptions.Equipment:into.Equipment=from.Equipment;into.Facewear=from.Facewear;break;
		case AppearanceImportOptions.Weapon:into.Weapons=from.Weapons;break;
		default:into.Runtime=from.Runtime;into.ExtendedAppearance=from.ExtendedAppearance;break;
		}
		return into;
	}
	public bool TryReadBaseAppearance(ActorBinding binding,out ActorAppearance appearance)
	{
		UpdateScene();
		if(!TryRead(binding,out appearance))return false;
		if(playback.Count!=0 && playback.TryGetValue(Key(binding),out var state) && (nint)Resolve(binding)==state.Address)
			foreach(var channel in Channels)if(state.Options.HasFlag(channel)&&SameChannel(appearance,state.Last,channel))appearance=CopyChannel(state.Original,appearance,channel);
		return true;
	}
	public static bool IsValidModelId(int id) {if(id==0)return true;if(id<0)return false;var sheet=global::Brio.Resources.GameDataProvider.Instance.GetExcelSheet<Lumina.Excel.Sheets.ModelChara>();return sheet.TryGetRow((uint)id,out var row)&&row.Type is >=1 and <=3&&row.Model!=0;}
	public bool TryApply(ActorBinding binding,ActorAppearance appearance,AppearanceImportOptions options,bool temporary=false)
	{
		UpdateScene();
		if(!temporary)Reset(binding,temporaryOnly:true);
		if(!TryRead(binding,out var existing))return false;
		if(options.HasFlag(AppearanceImportOptions.Customize))
		{
			if(appearance.ModelCharaId<0){Status="模型 ID 不能为负数。";return false;}
			if(resolveFixture==null&&appearance.ModelCharaId!=0&&!IsValidModelId(appearance.ModelCharaId)){Status="模型 ID 不存在或没有可绘制模型，已拒绝写入。";return false;}
            if(resolveFixture==null&&appearance.ModelCharaId!=0&&!EnsureNpcModelSupport())return false;
			if(appearance.ModelCharaId==0)
			{
                var human = ReadHumanCustomizeBaseline(binding, existing);
                if (!HasHumanCustomize(appearance) && existing.ModelCharaId != 0 && human is { } baseline)
                    appearance.Customize = baseline.Customize;
                if (!HasHumanCustomize(appearance)) { Status = "种族或性别参数无效。"; return false; }
                try { AppearanceSanitizer.SanitizeAppearance(ref appearance, human ?? appearance); }
				catch(Exception e){Status="无法读取 Brio 原生捏脸菜单："+e.Message;return false;}
				// Anamnesis ActorCustomizeMemory.Race uses this same race-feature reset.
				if(existing.Customize.Race!=appearance.Customize.Race && appearance.Customize.Race is Races.Hyur or Races.Roegadyn)appearance.Customize.RaceFeatureType=1;
			}
		}
		else {appearance.ModelCharaId=existing.ModelCharaId;appearance.Customize=existing.Customize;}
		if(!options.HasFlag(AppearanceImportOptions.Equipment)){appearance.Equipment=existing.Equipment;appearance.Facewear=existing.Facewear;}
		if(!options.HasFlag(AppearanceImportOptions.Weapon))appearance.Weapons=existing.Weapons;
		if(!options.HasFlag(AppearanceImportOptions.ExtendedAppearance)){appearance.ExtendedAppearance=existing.ExtendedAppearance;appearance.Runtime=existing.Runtime;}
		if(!float.IsFinite(appearance.ExtendedAppearance.Transparency) || appearance.ExtendedAppearance.Transparency<0 || appearance.ExtendedAppearance.Transparency>3)return false;
		if(SameBase(existing,appearance))return true;
		var owners=temporary?playback:manual;string key=Key(binding);
		var address=(nint)Resolve(binding);
		if(!owners.TryGetValue(key,out var state) || state.Address!=address)
		{
			owners[key]=state=new(){Binding=CopyBinding(binding),Address=address,Original=existing,Last=existing};
			if(temporary&&options.HasFlag(AppearanceImportOptions.Customize)&&TryReadShaders(binding,out var originalColors))state.OriginalShaders=originalColors;
		}
		foreach(var channel in Channels)
			if(options.HasFlag(channel)&&(!state.Options.HasFlag(channel)||!SameChannel(existing,state.Last,channel)))state.Original=CopyChannel(existing,state.Original,channel);
		state.Options|=options;
		try
		{
			state.Last=appearance;Write(binding,appearance,options);
			Status="已写入 Brio 原生捏脸、装备及武器参数，等待模型重绘。";return true;
		}
		catch(Exception e){Status="外观应用失败："+e.Message;log.Warning(e,"Brio base appearance application failed");return false;}
	}
    private static bool HasHumanCustomize(ActorAppearance value) =>
        (byte)value.Customize.Race is >= 1 and <= 8 && (byte)value.Customize.Gender <= 1;

    private ActorAppearance? ReadHumanCustomizeBaseline(ActorBinding binding, ActorAppearance existing)
    {
        if (existing.ModelCharaId == 0 && HasHumanCustomize(existing)) return existing;
        if (manual.TryGetValue(Key(binding), out var owned) && owned.Original.ModelCharaId == 0 &&
            owned.Address == (nint)Resolve(binding) && HasHumanCustomize(owned.Original))
            return owned.Original;
        if (resolveFixture == null && objects.LocalPlayer is { } local &&
            TryRead(ActorResolver.Snapshot(local), out var appearance) && appearance.ModelCharaId == 0 && HasHumanCustomize(appearance))
            return appearance;
        return null;
    }

	private void Write(ActorBinding binding,ActorAppearance appearance,AppearanceImportOptions options)
	{
		var native=Resolve(binding);
        if (native == null || !TryRead(binding, out var before)) throw new InvalidOperationException("Actor is unavailable.");
		bool compatibilityRevert=false;
		if(glamourer!=null)
		{
			bool customizeChanged=before.ModelCharaId!=appearance.ModelCharaId||!before.Customize.Equals(appearance.Customize);
			bool equipmentChanged=!before.Equipment.Equals(appearance.Equipment)||before.Facewear!=appearance.Facewear;
			if(!glamourer.BeforeWrite(binding,customizeChanged,equipmentChanged,out compatibilityRevert))throw new InvalidOperationException(glamourer.Status);
		}
		string key=Key(binding);
		redraws.TryGetValue(key,out var pending);
		// Only a customize rewrite forces a new human model. Equipment and weapon writes are
		// read from DrawData every frame, and hiding the actor for them only times out.
		bool rebuild = options.HasFlag(AppearanceImportOptions.Customize);
        bool useNpcPath = rebuild && appearance.ModelCharaId == 0 && binding.LocalEntityGeneration == 0 && NpcPathForPlayers;
		if(rebuild && resolveFixture==null && (pending==null || pending.Enabled))native->GameObject.DisableDraw();
		native->ModelContainer.ModelCharaId=appearance.ModelCharaId;
		fixed(byte* dest=native->DrawData.CustomizeData.Data)Buffer.MemoryCopy(appearance.Customize.Data,dest,26,26);
		fixed(EquipmentModelId* slots=native->DrawData.EquipmentModelIds)*(ActorEquipment*)slots=appearance.Equipment;
		native->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).ModelId=appearance.Weapons.MainHand;
		native->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).ModelId=appearance.Weapons.OffHand;
		native->DrawData.GlassesIds[0]=appearance.Facewear;native->Alpha=appearance.ExtendedAppearance.Transparency;
		WriteRuntimeFlags(native,appearance);
		if(resolveFixture==null)
		{
            if (pending != null && !pending.Enabled && pending.Address == (nint)native)
            {
                pending.Desired = appearance;
                pending.UseNpcPath = useNpcPath;
                pending.GlamourerRevert |= compatibilityRevert;
            }
            else redraws[key] = new()
            {
                Binding = CopyBinding(binding), Address = (nint)native, Desired = appearance,
                Previous = pending?.Previous ?? before, UseNpcPath = useNpcPath, GlamourerRevert = compatibilityRevert
            };
		}
	}
	private static ActorBinding CopyBinding(ActorBinding binding) => new()
	{
		Source = binding.Source, Name = binding.Name, ObjectKind = binding.ObjectKind, GameObjectId = binding.GameObjectId,
		EntityId = binding.EntityId, DataId = binding.DataId, ObjectIndex = binding.ObjectIndex,
		NativeAddress = binding.NativeAddress, LocalEntityGeneration = binding.LocalEntityGeneration,
	};
	private static void WriteRuntimeFlags(Character* native,ActorAppearance appearance)
	{
		native->DrawData.IsHatHidden=appearance.Runtime.IsHatHidden;
		native->DrawData.IsVisorToggled=appearance.Runtime.IsVisorToggled;
		native->DrawData.VieraEarsHidden=appearance.Runtime.IsVieraEarsHidden;
		native->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).IsHidden=appearance.Runtime.IsMainHandHidden;
		native->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).IsHidden=appearance.Runtime.IsOffHandHidden;
		native->DrawData.Weapon(DrawDataContainer.WeaponSlot.System).IsHidden=appearance.Runtime.IsPropHandHidden;
	}
	private static void ApplyAfterRedraw(Character* native,ActorAppearance appearance)
	{
		// Same post-redraw setters as Brio ActorAppearanceService.
		native->DrawData.IsHatHidden=!appearance.Runtime.IsHatHidden;
		native->DrawData.HideHeadgear(0,appearance.Runtime.IsHatHidden);
		native->DrawData.SetVisor(appearance.Runtime.IsVisorToggled);
		native->DrawData.HideVieraEars(appearance.Runtime.IsVieraEarsHidden);
		native->DrawData.SetGlasses(0,appearance.Facewear);
		WriteRuntimeFlags(native,appearance);native->Alpha=appearance.ExtendedAppearance.Transparency;
	}
	public void Reset(ActorBinding binding,bool temporaryOnly=false)
	{
		if(!temporaryOnly){RestoreWeaponVisibility(binding);ResetShaders(binding);ResetDataPath(binding);}
		Restore(playback,binding);if(!temporaryOnly)Restore(manual,binding);
	}
	internal void ClearOmittedMirrorExtras(ActorBinding binding, bool keepDataPath, bool keepShaders)
	{
		if (!keepDataPath) ResetDataPath(binding);
		if (!keepShaders) ResetShaders(binding);
	}
	private void Restore(Dictionary<string,Owned> owners,ActorBinding binding)
	{
		string key=Key(binding);if(!owners.Remove(key,out var owned))return;
		if((nint)Resolve(owned.Binding)!=owned.Address||!TryRead(owned.Binding,out var current))return;
		var restored=current;
		foreach(var channel in Channels)if(owned.Options.HasFlag(channel)&&SameChannel(current,owned.Last,channel))restored=CopyChannel(owned.Original,restored,channel);
		if(!SameBase(current,restored))
			try{Write(owned.Binding,restored,owned.Options);}
			catch(Exception error){Status="外观恢复未完成："+error.Message;log.Warning(error,"Brio appearance restore failed for actor {Index}",binding.ObjectIndex);}
	}
	public void ResetAll(bool temporaryOnly=false)
	{
		foreach(var state in playback.Values.ToArray())Restore(playback,state.Binding);
		if(!temporaryOnly){foreach(var weapon in weaponVisibility.Values.ToArray())RestoreWeaponVisibility(weapon.Binding);foreach(var path in dataPaths.Values.ToArray())ResetDataPath(path.Binding);foreach(var shader in shaders.Values.ToArray())ResetShaders(shader.Binding);foreach(var state in manual.Values.ToArray())Restore(manual,state.Binding);}
	}
	private void UpdateScene()
	{
		if(territory!=client.TerritoryType || logged&&!client.IsLoggedIn){manual.Clear();playback.Clear();redraws.Clear();timeoutRestores.Clear();shaders.Clear();dataPaths.Clear();visibility.Clear();weaponVisibility.Clear();}
		territory=client.TerritoryType;logged=client.IsLoggedIn;
	}
	public void Update()
	{
		if(disposed)return;UpdateScene();UpdateShaders();UpdateDataPaths();UpdateWeaponVisibility();
		foreach(var pair in redraws.ToArray())
		{
			var job=pair.Value;var native=Resolve(job.Binding);
			if(native==null || (nint)native!=job.Address){redraws.Remove(pair.Key);continue;}
			if(++job.Ticks<2)continue;
			if(job.GlamourerDelay>0){job.GlamourerDelay--;continue;}
			bool remote = UsesRemotePresentation?.Invoke(job.Binding) == true;
			if (!job.Enabled && native->GameObject.IsReadyToDraw())
			{
				EnableRedraw(native, remote, job.UseNpcPath);
				job.Enabled = true;
                continue;
			}
			if (job.Enabled && IsRedrawModelReady(native->GameObject.DrawObject, remote))
			{
				if(job.GlamourerRevert&&!job.GlamourerHandled)
				{
					job.GlamourerHandled=true;
					job.GlamourerSucceeded=glamourer!.AfterRedraw(job.Binding,out int waitTicks);
					// Original RunOnTick(5), then WaitForDrawing(dontStartFor:2).
					if(waitTicks>0){job.GlamourerDelay=waitTicks+2;continue;}
				}
				redraws.Remove(pair.Key);
				timeoutRestores.Remove(pair.Key);
				try{ApplyAfterRedraw(native,job.Desired);ReapplyShaders(job.Binding);if(dataPaths.TryGetValue(pair.Key,out var path)){path.Pending=true;path.Ticks=0;ApplyDataPath(path);}Status=job.GlamourerSucceeded?"角色外观重绘完成。":glamourer!.Status;ModelRedrawn?.Invoke(job.Binding);}
				catch(Exception e){Status="模型已重绘，外观后处理失败："+e.Message;log.Warning(e,"Brio appearance post-redraw failed");}
			}
			else if(job.Ticks==100)
			{
				// Keep waiting: the model may still be loading. Forcing a draw here is what
				// previously left the actor invisible.
				Status="外观重绘超时，模型仍在加载。";
				var draw=native->GameObject.DrawObject;
				log.Warning($"[AAA appearance] timeout actor={pair.Key} draw={(nint)draw:X} ready={native->GameObject.IsReadyToDraw()} " +
					$"load={(draw==null?-1:draw->LoadState)} visible={(draw!=null&&draw->IsVisible)} " +
					$"model={native->ModelContainer.ModelCharaId} kind={(int)native->GameObject.ObjectKind}");
			}
			else if(job.Ticks>600)
			{
				redraws.Remove(pair.Key);
				// A failed rebuild must not leave the actor invisible: put the last known-good
				// appearance back and let its own redraw bring the model on screen.
				if(!timeoutRestores.Add(pair.Key))
				{
					if(native->GameObject.IsReadyToDraw())EnableRedraw(native, remote);
					Status="外观重绘超时，已尝试恢复显示。";
				}
                else
                {
                    Status = "外观重绘超时，正在恢复上一次可用外观。";
                    try { Write(job.Binding, job.Previous, AppearanceImportOptions.Default); }
                    catch (Exception error) { log.Warning(error, "Brio appearance timeout restore failed"); }
                }
			}
		}
        UpdateVisibility();
	}
	internal static bool IsRedrawModelReady(DrawObject* model, bool remote) =>
		model != null && (remote ? model->LoadState == 3 : model->IsVisible);

    internal static void EnableRedraw(Character* native, bool remote, bool useNpcPath = false)
    {
        // Keep identity stable across framework updates, including the room's slot and appearance checks.
        var original = native->GameObject.ObjectKind;
        if (!remote && useNpcPath && original == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc)
            native->GameObject.ObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.EventNpc;
        try { native->GameObject.EnableDraw(); }
        finally { native->GameObject.ObjectKind = original; }
        if (remote) LocalRoomEntityDriver.SetRemoteVisibility(native, false);
    }

    internal static bool NpcPathForPlayers { get; set; }

	public void Dispose()
	{
		if(disposed)return;UpdateScene();ResetAll();RestoreVisibility();
		foreach(var job in redraws.Values)
		{
			if(framework!=null){job.Ticks=0;_ = framework.RunOnTick(()=>FinishRestoreAfterUnload(job),delayTicks:2);}
			else{var native=Resolve(job.Binding);if(native!=null&&native->GameObject.IsReadyToDraw())native->GameObject.EnableDraw();}
		}
		redraws.Clear();manual.Clear();playback.Clear();npcKindHook?.Dispose();npcKindHook=null;disposed=true;
	}
	private void FinishRestoreAfterUnload(Redraw job)
	{
		// Brio's bounded DrawWhenReady sequence must finish a restore even if the
		// plugin UI has unloaded. Resolve the original lifetime before every step.
		if(!client.IsLoggedIn||client.TerritoryType!=territory)return;
		if (ResolveAppearanceActor(job.Binding) is not { } actor || actor.Address != job.Address) return;
		var native=(Character*)actor.Address;
		try
		{
			if(job.GlamourerDelay>0)job.GlamourerDelay--;
			else
			{
				if(!job.Enabled&&native->GameObject.IsReadyToDraw()){EnableRedraw(native, remote: false, job.UseNpcPath);job.Enabled=true;}
				if(job.Enabled&&native->GameObject.DrawObject!=null&&native->GameObject.DrawObject->IsVisible)
				{
					if(job.GlamourerRevert&&!job.GlamourerHandled)
					{
						job.GlamourerHandled=true;job.GlamourerSucceeded=glamourer!.AfterRedraw(job.Binding,out int waitTicks);
						if(waitTicks>0)job.GlamourerDelay=waitTicks+2;
					}
					if(job.GlamourerDelay==0){ApplyAfterRedraw(native,job.Desired);return;}
				}
			}
			if(++job.Ticks<100)_ = framework!.RunOnTick(()=>FinishRestoreAfterUnload(job));
			else log.Warning("Brio appearance restore timed out while unloading actor {Index}.",job.Binding.ObjectIndex);
		}
		catch(Exception e){log.Warning(e,"Brio appearance restore after unload failed");}
	}
}
