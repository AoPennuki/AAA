using System;
using System.Linq;
using System.Collections.Generic;
using Brio.Game.Actor.Appearance;
using Brio.Game.Actor.Interop;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Shader;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver
{
    private sealed class ShaderOwner
    {
        public ActorBinding Binding=null!;
        public nint Address,Buffer;
        public ModelShaderOverride Override,Original,Last;
        public bool Pending,Applied;
        public int Ticks;
    }
    private readonly Dictionary<string,ShaderOwner> shaders=new();

    // Brio CharacterExtensions.GetHuman/GetShaderParams, using the SDK's
    // ConstantBuffer guard before the original Brio ShaderParams overlay.
    private BrioHuman.ShaderParams* GetShaders(ActorBinding binding)
    {
        var native=Resolve(binding);
        if(native==null||native->GameObject.DrawObject==null)return null;
        var model=(CharacterBase*)native->GameObject.DrawObject;
        if(resolveFixture==null&&model->GetModelType()!=CharacterBase.ModelType.Human)return null;
        var human=(Human*)model;
        var buffer=human->CustomizeParameterCBuffer;
        if(buffer==null||buffer->ByteSize<sizeof(CustomizeParameter))return null;
        return (BrioHuman.ShaderParams*)buffer->TryGetSourcePointer();
    }
    public bool TryReadShaders(ActorBinding binding,out ModelShaderOverride value)
    {
        value=new();UpdateScene();
        if(!IsRedrawing(binding))
        {
            var buffer=GetShaders(binding);
            if(buffer!=null){value=CaptureShaders(*buffer);return ShaderParameters.IsValid(value);}
        }
        if(shaders.TryGetValue(Key(binding),out var owned)&&(nint)Resolve(binding)==owned.Address)
        {value=owned.Override;return true;}
        return false;
    }
    public bool TryReadBaseShaders(ActorBinding binding,out ModelShaderOverride value)
    {
        UpdateScene();
        if(playback.TryGetValue(Key(binding),out var temporary)&&(nint)Resolve(binding)==temporary.Address&&temporary.OriginalShaders is { } original)
        {value=original;return true;}
        return TryReadShaders(binding,out value);
    }
    public bool TryApplyShaders(ActorBinding binding,ModelShaderOverride value)
    {
        UpdateScene();
        if(!ShaderParameters.IsValid(value)){Status="材质参数包含无效数值。";return false;}
        if(!value.HasOverride)return true;
        var native=Resolve(binding);if(native==null)return false;
        string key=Key(binding);
        if(!shaders.TryGetValue(key,out var owned)||owned.Address!=(nint)native)
            shaders[key]=owned=new(){Binding=CopyBinding(binding),Address=(nint)native};
        owned.Override=ShaderParameters.Merge(owned.Override,value);
        owned.Pending=true;owned.Ticks=0;
        if(IsRedrawing(binding))return true;
        if(ApplyShaders(owned))return true;
        // Newly spawned models can be absent until the native redraw finishes.
        Status="材质颜色已排队，等待角色模型可读取。";return true;
    }
    private static ModelShaderOverride CaptureShaders(BrioHuman.ShaderParams source)=>new()
    {
        SkinColor=source.SkinColor,MuscleTone=source.MuscleTone,MouthColor=source.MouthColor,
        HairColor=source.HairColor,HairHighlight=source.HairHighlight,
        LeftEyeColor=source.LeftEyeColor,RightEyeColor=source.RightEyeColor,FeatureColor=source.FeatureColor
    };
    private bool ApplyShaders(ShaderOwner owner)
    {
        if((nint)Resolve(owner.Binding)!=owner.Address)return false;
        var buffer=GetShaders(owner.Binding);if(buffer==null)return false;
        var current=CaptureShaders(*buffer);
        // Refresh restoration values for a rebuilt model or a field changed by
        // another writer; never retain a stale native buffer pointer to write later.
        if(!owner.Applied||owner.Buffer!=(nint)buffer)owner.Original=current;
        else owner.Original=ShaderParameters.RebaseOriginal(owner.Original,owner.Last,current,owner.Override);
        owner.Override.Apply(ref *buffer); // Original Brio ModelShaderOverride.Apply.
        owner.Buffer=(nint)buffer;owner.Last=CaptureShaders(*buffer);owner.Applied=true;
        owner.Pending=false;owner.Ticks=0;return true;
    }
    private void ReapplyShaders(ActorBinding binding)
    {
        if(shaders.TryGetValue(Key(binding),out var owner))
        {owner.Pending=true;owner.Ticks=0;ApplyShaders(owner);}
    }
    private void UpdateShaders()
    {
        foreach(var pair in shaders.ToArray())
        {
            var owner=pair.Value;
            if((nint)Resolve(owner.Binding)!=owner.Address){shaders.Remove(pair.Key);continue;}
            if(!owner.Pending||IsRedrawing(owner.Binding))continue;
            if(ApplyShaders(owner))continue;
            if(++owner.Ticks>=100){shaders.Remove(pair.Key);Status="材质颜色应用超时；当前模型没有可写入的人形材质缓冲区。";}
        }
    }
    private void ResetShaders(ActorBinding binding)
    {
        if(!shaders.Remove(Key(binding),out var owner)||!owner.Applied||(nint)Resolve(binding)!=owner.Address)return;
        var buffer=GetShaders(binding);
        if(buffer==null||owner.Buffer!=(nint)buffer)return;
        ShaderParameters.RestoreUnchanged(owner.Original,owner.Last,CaptureShaders(*buffer),owner.Override).Apply(ref *buffer);
    }
}
