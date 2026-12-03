using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver
{
    private sealed class PathOwner
    {
        public ActorBinding Binding=null!;
        public nint Address,Model;
        public ActorDataPath Desired,Original,Last;
        public bool Applied,Pending;
        public int Ticks;
    }
    private readonly Dictionary<string,PathOwner> dataPaths=new();
    private Human* GetPathModel(ActorBinding binding)
    {
        var native=Resolve(binding);
        if(native==null||native->ModelContainer.ModelCharaId!=0||native->GameObject.DrawObject==null)return null;
        var model=(CharacterBase*)native->GameObject.DrawObject;
        if(resolveFixture==null&&model->GetModelType()!=CharacterBase.ModelType.Human)return null;
        return (Human*)model;
    }
    private static ActorDataPath ReadPath(Human* model)=>new(model->RaceSexId,(byte)model->FaceId);
    private static void WritePath(Human* model,ActorDataPath value)
    {
        // Ana ActorModelMemory.DataPath/DataHead, SDK fields at AA0/AA4.
        model->RaceSexId=value.Path;
        model->FaceId=(ushort)((model->FaceId&0xff00)|value.Head);
    }
    public bool TryReadDataPath(ActorBinding binding,out ActorDataPath value)
    {
        value=default;var model=GetPathModel(binding);if(model==null)return false;
        value=ReadPath(model);return value.IsValid;
    }
    public bool TryReadBaseDataPath(ActorBinding binding,out ActorDataPath value)
    {
        if(dataPaths.TryGetValue(Key(binding),out var owner)&&(nint)Resolve(binding)==owner.Address)
        {value=owner.Desired;return value.IsValid;}
        return TryReadDataPath(binding,out value);
    }
    public bool TryApplyDataPath(ActorBinding binding,ActorDataPath value)
    {
        UpdateScene();if(!value.IsValid)return false;
        var native=Resolve(binding);if(native==null||native->ModelContainer.ModelCharaId!=0)return false;
        string key=Key(binding);
        if(!dataPaths.TryGetValue(key,out var owner)||owner.Address!=(nint)native)
            dataPaths[key]=owner=new(){Binding=CopyBinding(binding),Address=(nint)native};
        owner.Desired=value;owner.Pending=true;owner.Ticks=0;
        if(!IsRedrawing(binding))ApplyDataPath(owner);
        Status="已设置角色数据路径。";return true;
    }
    private bool ApplyDataPath(PathOwner owner)
    {
        var model=GetPathModel(owner.Binding);if(model==null)return false;
        var current=ReadPath(model);
        if(!owner.Applied&&!current.IsValid)return false;
        if(!owner.Applied)owner.Original=current;
        else if(owner.Model==(nint)model&&current!=owner.Last)owner.Original=current;
        WritePath(model,owner.Desired);owner.Model=(nint)model;owner.Last=owner.Desired;owner.Applied=true;owner.Pending=false;return true;
    }
    private void UpdateDataPaths()
    {
        foreach(var pair in dataPaths.ToArray())
        {
            var owner=pair.Value;
            if((nint)Resolve(owner.Binding)!=owner.Address){dataPaths.Remove(pair.Key);continue;}
            if(IsRedrawing(owner.Binding))continue;
            if(!owner.Pending)continue;
            if(!ApplyDataPath(owner)&&++owner.Ticks>100){owner.Pending=false;Status="数据路径写入未完成：角色模型尚不可读取。";}
        }
    }
    private void ResetDataPath(ActorBinding binding)
    {
        if(!dataPaths.Remove(Key(binding),out var owner)||(nint)Resolve(owner.Binding)!=owner.Address||!owner.Applied)return;
        var model=GetPathModel(owner.Binding);
        if(model!=null&&ReadPath(model)==owner.Last&&owner.Original.IsValid)WritePath(model,owner.Original);
    }
}
