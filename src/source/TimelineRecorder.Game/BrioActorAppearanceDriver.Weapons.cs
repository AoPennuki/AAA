// Original Brio IsHidden assignments, with AAA parent-layer and per-hand ownership.
using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver
{
    private sealed class WeaponDrawGate {public nint Pointer;public bool Original,Last;}
    private sealed class WeaponVisibilityOwner
    {
        public ActorBinding Binding=null!;public nint Address;
        public ActorWeaponVisibility Original,Desired,Last;
        public uint Overrides,ShowRequests;
        public readonly WeaponDrawGate[] Draws=Enumerable.Range(0,9).Select(_=>new WeaponDrawGate()).ToArray();
    }
    private readonly Dictionary<string,WeaponVisibilityOwner> weaponVisibility=new();
    private static ActorWeaponVisibility ReadWeaponFlags(Character* actor)=>new(actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).IsHidden,actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).IsHidden,actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.System).IsHidden,actor->DrawData.IsWeaponHidden);
    internal static void WriteWeaponFlags(Character* actor,ActorWeaponVisibility value)
    {
        actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.MainHand).IsHidden=value.MainHidden;
        actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.OffHand).IsHidden=value.OffHidden;
        actor->DrawData.Weapon(DrawDataContainer.WeaponSlot.System).IsHidden=value.PropHidden;
        actor->DrawData.IsWeaponHidden=value.GlobalHidden;
    }
    private WeaponVisibilityOwner WeaponOwner(ActorBinding binding,Character* native)
    {
        string key=Key(binding);
        if(!weaponVisibility.TryGetValue(key,out var state)||state.Address!=(nint)native)
        {
            var flags=ReadWeaponFlags(native);
            weaponVisibility[key]=state=new(){Binding=CopyBinding(binding),Address=(nint)native,Original=flags,Desired=flags,Last=flags};
        }
        return state;
    }
    private static bool Flag(ActorWeaponVisibility value,int index)=>index switch{0=>value.MainHidden,1=>value.OffHidden,2=>value.PropHidden,_=>value.GlobalHidden};
    private static ActorWeaponVisibility With(ActorWeaponVisibility value,int index,bool hidden)=>index switch{0=>value with{MainHidden=hidden},1=>value with{OffHidden=hidden},2=>value with{PropHidden=hidden},_=>value with{GlobalHidden=hidden}};
    private static void RefreshWeaponFlags(WeaponVisibilityOwner state,Character* native)
    {
        var current=ReadWeaponFlags(native);
        for(int i=0;i<4;i++)if(Flag(current,i)!=Flag(state.Last,i))
        {
            state.Original=With(state.Original,i,Flag(current,i));
            if((state.Overrides&(1u<<i))==0)state.Desired=With(state.Desired,i,Flag(current,i));
        }
    }
    public bool TryReadWeaponVisibility(ActorBinding binding,out ActorWeaponVisibility value)
    {
        value=default;UpdateScene();var actor=Resolve(binding);if(actor==null)return false;
        if(weaponVisibility.TryGetValue(Key(binding),out var state)&&state.Address==(nint)actor){RefreshWeaponFlags(state,actor);value=state.Desired;}
        else value=ReadWeaponFlags(actor);
        return true;
    }
    public bool TryApplyCopiedWeaponVisibility(ActorBinding binding,ActorWeaponVisibility value)
    {
        UpdateScene();var actor=Resolve(binding);if(actor==null)return false;
        var state=WeaponOwner(binding,actor);state.Original=state.Desired=value;state.Overrides=15;
        state.ShowRequests=(!value.MainHidden?1u:0)|(!value.OffHidden?2u:0)|(!value.PropHidden?4u:0);
        ApplyWeaponVisibility(state,actor);return true;
    }
    public bool TrySetWeaponsVisible(ActorBinding binding,bool? main,bool? off)
    {
        UpdateScene();var actor=Resolve(binding);if(actor==null)return false;
        var state=WeaponOwner(binding,actor);RefreshWeaponFlags(state,actor);
        if(main.HasValue){state.Desired=state.Desired with{MainHidden=!main.Value};state.Overrides|=1;if(main.Value)state.ShowRequests|=1;}
        if(off.HasValue){state.Desired=state.Desired with{OffHidden=!off.Value};state.Overrides|=2;if(off.Value)state.ShowRequests|=2;}
        if(main==true||off==true){state.Desired=state.Desired with{GlobalHidden=false};state.Overrides|=8;}
        if(!IsRedrawing(binding))ApplyWeaponVisibility(state,actor);return true;
    }
    private static void GateWeaponDraw(DrawObject* model,WeaponDrawGate gate,bool hidden,bool forceShow)
    {
        if(hidden)
        {
            if(model==null){gate.Pointer=0;return;}
            if(gate.Pointer!=(nint)model){gate.Pointer=(nint)model;gate.Original=model->IsVisible;}
            else if(model->IsVisible!=gate.Last)gate.Original=model->IsVisible;
            model->IsVisible=false;gate.Last=false;
        }
        else
        {
            if(model!=null&&(forceShow||gate.Pointer==(nint)model&&model->IsVisible==gate.Last))model->IsVisible=forceShow||gate.Original;
            gate.Pointer=0;
        }
    }
    private void ApplyWeaponVisibility(WeaponVisibilityOwner state,Character* actor)
    {
        RefreshWeaponFlags(state,actor);
        bool hidden=visibility.TryGetValue(Key(state.Binding),out var parent)&&parent.Address==(nint)actor&&!parent.Visible;
        var physical=hidden?state.Desired with{MainHidden=true,OffHidden=true,PropHidden=true}:state.Desired;
        WriteWeaponFlags(actor,physical);state.Last=physical;
        for(int i=0;i<3;i++)
        {
            ref var data=ref actor->DrawData.Weapon((DrawDataContainer.WeaponSlot)i);
            bool hide=physical.GlobalHidden||Flag(physical,i),show=!hidden&&(state.ShowRequests&(1u<<i))!=0;
            GateWeaponDraw((DrawObject*)data.Weapon,state.Draws[i*3],hide,show);
            GateWeaponDraw(data.DrawData.DrawObject,state.Draws[i*3+1],hide,show);
            GateWeaponDraw((DrawObject*)data.DrawData.CharacterBase,state.Draws[i*3+2],hide,show);
            if(!hidden&&(data.Weapon!=null||data.DrawData.DrawObject!=null||data.DrawData.CharacterBase!=null))state.ShowRequests&=~(1u<<i);
        }
    }
    private void UpdateWeaponVisibility()
    {
        foreach(var pair in weaponVisibility.ToArray())
        {
            var state=pair.Value;var actor=Resolve(state.Binding);
            if(actor==null||(nint)actor!=state.Address){weaponVisibility.Remove(pair.Key);continue;}
            if(!IsRedrawing(state.Binding))ApplyWeaponVisibility(state,actor);
        }
    }
    private void RestoreWeaponVisibility(ActorBinding binding)
    {
        if(!weaponVisibility.Remove(Key(binding),out var state))return;
        var actor=Resolve(binding);if(actor==null||(nint)actor!=state.Address)return;
        var flags=ReadWeaponFlags(actor);
        for(int i=0;i<4;i++)if(Flag(flags,i)==Flag(state.Last,i))flags=With(flags,i,Flag(state.Original,i));
        WriteWeaponFlags(actor,flags);
        for(int i=0;i<3;i++)
        {
            ref var data=ref actor->DrawData.Weapon((DrawDataContainer.WeaponSlot)i);
            GateWeaponDraw((DrawObject*)data.Weapon,state.Draws[i*3],flags.GlobalHidden||Flag(flags,i),false);
            GateWeaponDraw(data.DrawData.DrawObject,state.Draws[i*3+1],flags.GlobalHidden||Flag(flags,i),false);
            GateWeaponDraw((DrawObject*)data.DrawData.CharacterBase,state.Draws[i*3+2],flags.GlobalHidden||Flag(flags,i),false);
        }
    }
}
