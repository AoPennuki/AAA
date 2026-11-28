using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Brio.Resources.Extra;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private readonly IActorAppearanceDriver? appearanceDriver;
    public AnamnesisCharacterLibrary CharacterLibrary { get; } = new();
    private ActorAppearance manualAppearance = new();
    private string? appearanceOwner;
    private string appearanceMessage = "";
    public string CharacterAppearancePath { get; set; } = "";
    public string AppearanceStatus => string.IsNullOrEmpty(appearanceMessage) ? appearanceDriver?.Status ?? "外观后端未连接。" : appearanceMessage;
    public bool CanEditAppearance => appearanceDriver != null && SelectedActorWorkspaceEntry != null;
    private sealed record AppearanceRestore(ActorBinding Binding, ActorRootKeyframe? Root, IReadOnlyList<ActorAnimationKeyframe> Animations, ActorGazePose? Gaze, int? ModelId);
    private readonly Dictionary<string, AppearanceRestore> pendingAppearanceRestores = new();
    private sealed record GazeRestore(ActorBinding Binding,ActorGazePose Pose){public int Ticks;}
    private readonly Dictionary<string,GazeRestore> pendingGazeRestores=new();
    private void UpdateGazeRestores()
    {
        foreach(var pair in pendingGazeRestores.ToArray())
        {
            var restore=pair.Value;
            if(++restore.Ticks>120||!ActorWorkspaceEntries.Any(a=>SameActorBinding(a.Binding,restore.Binding))){pendingGazeRestores.Remove(pair.Key);continue;}
            if(appearanceDriver?.IsRedrawing(restore.Binding)==true)continue;
            if(actorGazeDriver.TryApply(restore.Binding,restore.Pose))pendingGazeRestores.Remove(pair.Key);
        }
    }
    private void CancelGazeRestore(ActorBinding binding)
    {foreach(var pair in pendingGazeRestores.Where(p=>SameActorBinding(p.Value.Binding,binding)).ToArray())pendingGazeRestores.Remove(pair.Key);}


    public ActorAppearance ManualAppearance
    {
        get
        {
            if(appearanceOwner!=SelectedActorWorkspaceEntry?.Id)ReadActorAppearance();
            return manualAppearance;
        }
    }
    public bool TryGetActorAppearance(out ActorAppearance appearance)
    {
        appearance=new();
        if(SelectedActorWorkspaceEntry==null || (appearanceOwner!=SelectedActorWorkspaceEntry.Id&&!ReadActorAppearance()))return false;
        appearance=manualAppearance;return appearanceDriver!=null;
    }
    public bool ReadActorAppearance()
    {
        if(SelectedActorWorkspaceEntry is not { } actor || appearanceDriver?.TryRead(actor.Binding,out var live)!=true) return false;
        manualAppearance=live;appearanceOwner=actor.Id;appearanceMessage="";return true;
    }
    public bool ApplyManualAppearance(ActorAppearance appearance,AppearanceImportOptions options=AppearanceImportOptions.Default)
    {
        if(SelectedActorWorkspaceEntry is not { } actor || appearanceDriver==null)return false;
        PrepareAppearanceRedraw(actor);
        if(!appearanceDriver.TryApply(actor.Binding,appearance,options)){pendingAppearanceRestores.Remove(actor.Id);return false;}
        if(!appearanceDriver.IsRedrawing(actor.Binding))pendingAppearanceRestores.Remove(actor.Id);
        appearanceOwner=actor.Id;
        if(appearanceDriver.TryRead(actor.Binding,out var live)){manualAppearance=live;CaptureAppearanceForArchive(actor);}
        appearanceMessage="";return true;
    }
    public bool ApplyManualWeapon(bool mainHand, WeaponModelId weapon, ModelDatabase.ModelInfo? choice = null)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || !TryGetActorAppearance(out var appearance))
            return false;

        var previous = mainHand ? appearance.Weapons.MainHand : appearance.Weapons.OffHand;
        bool replaced = choice != null || weapon.Id != previous.Id || weapon.Type != previous.Type || weapon.Variant != previous.Variant;
        if (mainHand)
        {
            appearance.Weapons.MainHand = weapon;
            if (replaced && !actor.IndependentOffHand)
            {
                // Use the selected item row when several items share a main-hand model.
                var item = choice ?? GameDataProvider.Instance?.ModelDatabase.GetModelById(weapon, ActorEquipSlot.MainHand);
                var offHand = new WeaponModelId { Value = item?.Item?.ModelSub ?? 0 };
                if (offHand.Id != 0)
                {
                    offHand.Stain0 = weapon.Stain0;
                    offHand.Stain1 = weapon.Stain1;
                }
                appearance.Weapons.OffHand = offHand;
            }
        }
        else
        {
            appearance.Weapons.OffHand = weapon;
        }

        if (!ApplyManualAppearance(appearance, AppearanceImportOptions.Weapon))
            return false;
        if (!mainHand && replaced)
            actor.IndependentOffHand = true;
        return true;
    }
    public bool TryReadActorWeaponVisibility(out ActorWeaponVisibility value)
    {value=default;return SelectedActorWorkspaceEntry is {} actor&&appearanceDriver?.TryReadWeaponVisibility(actor.Binding,out value)==true;}
    public bool SetActorWeaponVisibility(bool? main,bool? off)
    {
        if(SelectedActorWorkspaceEntry is not {} actor||appearanceDriver?.TrySetWeaponsVisible(actor.Binding,main,off)!=true)return false;
        ReadActorAppearance();CaptureAppearanceForArchive(actor);return true;
    }
    public bool ApplyModelCatalogEntry(ModelCatalogEntry choice,bool carryWeapons=true)
    {
        if(!TryGetActorAppearance(out var current))return false;
        current.ModelCharaId=choice.ModelId;
        var options=AppearanceImportOptions.Customize;
        if(choice.Preset is { } preset)
        {
            current.Customize=preset.Customize;current.Equipment=preset.Equipment;current.Facewear=preset.Facewear;
            options|=AppearanceImportOptions.Equipment;
            if(carryWeapons){current.Weapons=preset.Weapons;options|=AppearanceImportOptions.Weapon;}
        }
        else if(carryWeapons){current.Weapons=new();options|=AppearanceImportOptions.Weapon;}
        return ApplyManualAppearance(current,options);
    }
    public bool ImportCharacterAppearance(string path,AppearanceImportOptions options=AppearanceImportOptions.All,string? actorId=null)
    {
        var actor=actorId==null?SelectedActorWorkspaceEntry:ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId);
        if(actor==null||appearanceDriver==null)return false;
        try
        {
            var document=CharacterLibrary.Read(path);
            StopAll();
            if(!appearanceDriver.TryRead(actor.Binding,out var current))return false;
            PrepareAppearanceRedraw(actor);
            if(!appearanceDriver.TryApply(actor.Binding,document.MergeInto(current,options),options)){pendingAppearanceRestores.Remove(actor.Id);return false;}
            if(options.HasFlag(AppearanceImportOptions.Shaders)&&document.ShaderOverride.HasOverride)
                if(!appearanceDriver.TryApplyShaders(actor.Binding,document.ShaderOverride))return false;
            if(!appearanceDriver.IsRedrawing(actor.Binding))pendingAppearanceRestores.Remove(actor.Id);
            CharacterAppearancePath=document.Path;appearanceMessage="";
            if(actorSpawnDriver?.Owns(actor.Binding)==true&&System.Text.RegularExpressions.Regex.IsMatch(actor.DisplayName,@"^虚拟单位\s+[0-9]+$"))
            {
                string name=Path.GetFileNameWithoutExtension(document.Path).Trim();
                if(name.Length>0)RenameActorWorkspaceEntry(actor.Id,name);
            }
            CaptureAppearanceForArchive(actor);
            if(SelectedActorWorkspaceEntry?.Id==actor.Id)ReadActorAppearance();
            // BustScale is never applied: it is a bone control. Brio's original
            // color buffer has no independent SkinGloss/HairGloss slots.
            if(document.Character.SkinGloss.HasValue||document.Character.HairGloss.HasValue)appearanceMessage="已导入客户端参数与支持的材质颜色；SkinGloss/HairGloss 没有对应的 Brio 原生槽位。";
            return true;
        }
        catch(Exception error){appearanceMessage="外观存档导入失败："+error.Message;log.Warning(error,"Anamnesis character import failed");return false;}
    }
    public void ResetActorAppearance()
    {
        if(SelectedActorWorkspaceEntry is not { } actor || appearanceDriver==null)return;
        PrepareAppearanceRedraw(actor);appearanceDriver.Reset(actor.Binding);
        if (ReadActorAppearance()) actor.IndependentOffHand = false;
        CaptureAppearanceForArchive(actor);
        if(!appearanceDriver.IsRedrawing(actor.Binding))pendingAppearanceRestores.Remove(actor.Id);
    }
    private void PrepareAppearanceRedraw(TimelineActorEntity actor)
        => PrepareAppearanceRedraw(actor.Binding,actor.Id);
    private void PrepareAppearanceRedraw(ActorBinding binding,string owner)
    {
        if(pendingAppearanceRestores.ContainsKey(owner))return;
        ActorRootKeyframe? root=null;
        var previous=actorDriver.CurrentBinding;
        if(actorDriver.TryBindActor(binding)&&actorDriver.TryRead(out var liveRoot))root=CloneActorFrame(liveRoot);
        if(previous!=null&&!SameActorBinding(previous,binding))actorDriver.TryBindActor(previous);
        IReadOnlyList<ActorAnimationKeyframe> animations=Array.Empty<ActorAnimationKeyframe>();
        if(actorAnimationDriver.TryReadAll(binding,out var liveAnimations))animations=liveAnimations.Select(CloneActorAnimationFrame).ToArray();
        ActorGazePose? gaze=actorGazeDriver.TryRead(binding,out var liveGaze)?liveGaze:null;
        int? modelId=appearanceDriver?.TryRead(binding,out var appearance)==true?appearance.ModelCharaId:null;
        pendingAppearanceRestores[owner]=new(CloneBinding(binding),root,animations,gaze,modelId);
    }
    private void OnAppearanceModelRedrawn(ActorBinding binding)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>SameActorBinding(a.Binding,binding));
        var owner=actor?.Id;
        if(owner==null&&racePlayback.TryGetValue(RaceIdentity(binding),out var race))owner=race.Owner;
        if(owner==null)owner=pendingAppearanceRestores.FirstOrDefault(p=>SameActorBinding(p.Value.Binding,binding)).Key;
        if(owner!=null&&pendingAppearanceRestores.Remove(owner,out var restore))
        {
            if(restore.Root!=null)actorDriver.TryApply(binding,restore.Root);
            bool sameModel=restore.ModelId.HasValue&&appearanceDriver?.TryRead(binding,out var current)==true&&current.ModelCharaId==restore.ModelId.Value;
            if(sameModel)
            {
                foreach(var frame in restore.Animations.Where(k=>k.ActionTimelineId!=0))TryApplyPlaybackActorAnimation(binding,frame);
                if(restore.Gaze!=null){actorGazeDriver.Reset(binding);pendingGazeRestores[owner!]=new(CloneBinding(binding),restore.Gaze);}
            }
            else { StopManualAnimationLoop(binding);CancelGazeRestore(binding);actorGazeDriver.Reset(binding); }
        }
        // Model construction resets native action controllers. Reapply only native
        // animation/lip parameters, without replaying VFX or other event side effects.
        if(!ReapplyRaceActionAfterRedraw(binding)&&actor!=null&&(IsDirectorPlaying || IsActorWorkspacePlaying))
        {
            float time=ActorAnimationTime(actor,IsDirectorPlaying?directorActorAnimationPlaybackTime:actorWorkspaceAnimationPlaybackTime);
            foreach(var frame in LatestActorAnimationFramesAtOrBefore(actor.AnimationTimeline,time))TryApplyPlaybackActorAnimation(binding,frame);
        }
        if(actor!=null&&SelectedActorWorkspaceEntry?.Id==actor.Id){ReadActorAppearance();ReadActorParameters();}
    }
}
