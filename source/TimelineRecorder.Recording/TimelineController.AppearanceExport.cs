using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public string DefaultCharacterAppearancePath(string actorId)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId)??throw new InvalidOperationException("角色目标已删除。");
        var invalid=Path.GetInvalidFileNameChars();
        string name=new string(actor.DisplayName.Select(c=>invalid.Contains(c)?'_':c).ToArray()).Trim();
        return Path.Combine(CharacterLibrary.DirectoryPath,(name.Length==0?"appearance":name)+".chara");
    }
    public void SaveCharacterAppearance(string actorId,string path)
    {
        var actor=ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==actorId)??throw new InvalidOperationException("角色目标已删除。");
        if(appearanceDriver==null||appearanceDriver.IsRedrawing(actor.Binding)||!appearanceDriver.TryRead(actor.Binding,out var appearance))
            throw new InvalidOperationException("角色模型尚未就绪，未写入外观文件。");
        var file=AnamnesisCharaFile.FromAppearance(appearance); // Original Brio native-to-.chara mapping.
        ModelShaderOverride? shaders=appearanceDriver.TryReadShaders(actor.Binding,out var material)?material:null;
        if(parameterDriver?.TryRead(actor.Binding,ActorParameterChannel.Size,out var scale)==true)file.HeightMultiplier=scale.Value.X;
        else if(file.HeightMultiplier<=0)file.HeightMultiplier=1;
        var mainHand=file.MainHand;var offHand=file.OffHand;
        mainHand.Scale=parameterDriver?.TryRead(actor.Binding,ActorParameterChannel.MainHandSize,out var main)==true?main.Value:Vector3.One;
        offHand.Scale=parameterDriver?.TryRead(actor.Binding,ActorParameterChannel.OffHandSize,out var off)==true?off.Value:Vector3.One;
        mainHand.Color=offHand.Color=Vector3.One;file.MainHand=mainHand;file.OffHand=offHand;
        CharacterLibrary.Write(path,file,shaders);
        ActorProjectStatus="已保存角色外观："+path;
    }
}
