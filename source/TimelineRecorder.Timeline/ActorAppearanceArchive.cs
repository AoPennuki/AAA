using System;
using Brio.Files;
using TimelineRecorder.Game;
using Brio.Game.Actor.Appearance;

namespace TimelineRecorder.Timeline;
// Persist the original Brio/Anamnesis data mapping, plus runtime visibility.
// There are no skeleton/pose buffers in this archive.
public sealed class ActorAppearanceArchive
{
    public AnamnesisCharaFile Character { get; set; }=new();
    public ActorRuntimeOptions Runtime { get; set; }=new();
    public ModelShaderOverride? Shaders { get; set; }
    public ActorDataPath? DataPath { get; set; }
    public bool IsValid => (!DataPath.HasValue||DataPath.Value.IsValid)&&(!Shaders.HasValue||ShaderParameters.IsValid(Shaders.Value))&& Character!=null && Character.ModelType<=int.MaxValue && float.IsFinite(Character.Transparency)
        &&Character.Transparency is >=0 and <=3 && (Character.ModelType!=0 || ((byte)Character.Race is >=1 and <=8&&(byte)Character.Gender<=1));
    public static ActorAppearanceArchive FromAppearance(ActorAppearance appearance)=>new(){Character=AnamnesisCharaFile.FromAppearance(appearance),Runtime=appearance.Runtime};
    public ActorAppearance ToAppearance()
    {
        if(!IsValid)throw new ArgumentException("Invalid saved actor appearance.");
        ActorAppearance result=Character;result.Runtime=Runtime;return result;
    }
    public ActorAppearanceArchive Clone(){var result=FromAppearance(ToAppearance());result.Shaders=Shaders;result.DataPath=DataPath;return result;}
}
