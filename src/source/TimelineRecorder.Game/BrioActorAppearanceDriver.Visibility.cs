using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver
{
    private sealed class VisibilityOwner
    {
        public ActorBinding Binding=null!;public nint Address,Model;
        public bool Original,Last,Visible;
    }
    private readonly Dictionary<string,VisibilityOwner> visibility=new();
    public bool IsModelAvailable(ActorBinding binding) => ReadReadyModel(binding).HasValue;

    public ActorModelReadback? ReadReadyModel(ActorBinding binding)
    {
        if (IsRedrawing(binding)) return null;
        var actor = Resolve(binding);
        if (actor == null) return null;
        var renderer = actor->GameObject.DrawObject;
        int modelId = actor->ModelContainer.ModelCharaId;
        return renderer != null && renderer->LoadState == 3 && modelId >= 0
            ? new(modelId, (nint)renderer) : null;
    }

    public bool TrySetVisible(ActorBinding binding,bool visible)
    {
        UpdateScene();var native=Resolve(binding);if(native==null)return false;
        string key=Key(binding);var model=native->GameObject.DrawObject;
        if(!visibility.TryGetValue(key,out var owner)||owner.Address!=(nint)native)
            visibility[key]=owner=new(){Binding=CopyBinding(binding),Address=(nint)native,Model=(nint)model,Original=model!=null&&model->IsVisible,Last=model!=null&&model->IsVisible};
        // Capture authored weapon flags BEFORE turning on the parent gate.
        WeaponOwner(binding,native);
        owner.Visible=visible;
        if(!IsRedrawing(binding))ApplyActorVisibility(native,owner);
        return true;
    }
    private void ApplyActorVisibility(Character* native,VisibilityOwner owner)
    {
        var model=native->GameObject.DrawObject;
        if(model!=null)
        {
            if((nint)model!=owner.Model){owner.Model=(nint)model;owner.Original=model->IsVisible;}
            model->IsVisible=owner.Visible;owner.Last=owner.Visible;
        }
        ApplyWeaponVisibility(WeaponOwner(owner.Binding,native),native);
    }
    private void UpdateVisibility()
    {
        foreach(var pair in visibility.ToArray())
        {
            var owner=pair.Value;var native=Resolve(owner.Binding);
            if(native==null||(nint)native!=owner.Address){visibility.Remove(pair.Key);continue;}
            if(!IsRedrawing(owner.Binding))ApplyActorVisibility(native,owner);
        }
    }
    private void RestoreVisibility()
    {
        foreach(var owner in visibility.Values)
        {
            var native=Resolve(owner.Binding);
            if(native==null||(nint)native!=owner.Address)continue;
            if(native->GameObject.DrawObject!=null&&(nint)native->GameObject.DrawObject==owner.Model&&native->GameObject.DrawObject->IsVisible==owner.Last)native->GameObject.DrawObject->IsVisible=owner.Original;
        }
        visibility.Clear();
    }
}
