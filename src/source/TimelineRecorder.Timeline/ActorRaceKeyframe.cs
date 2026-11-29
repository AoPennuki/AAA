using System;
using Brio.Game.Actor.Appearance;

namespace TimelineRecorder.Timeline;

// One discrete client customization block, not skeleton or animation samples.
public sealed class ActorRaceKeyframe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public float Time { get; set; }
    public int ModelCharaId { get; set; }
    public byte[] Customize { get; set; } = new byte[ActorCustomize.Count];
    public ActorRaceKeyframe Clone() => new() { Id=Id,Time=Time,ModelCharaId=ModelCharaId,Customize=(byte[])Customize.Clone() };
    public bool SameParameters(ActorRaceKeyframe other) => ModelCharaId==other.ModelCharaId && Customize.AsSpan().SequenceEqual(other.Customize);
    public bool IsValid => float.IsFinite(Time)&&Time>=0&&ModelCharaId>=0&&Customize is {Length:ActorCustomize.Count}
        &&(ModelCharaId!=0 || (Customize[0] is >=1 and <=8 && Customize[1]<=1));
    public static unsafe ActorRaceKeyframe FromAppearance(ActorAppearance appearance,float time)
    {
        var key=new ActorRaceKeyframe{ModelCharaId=appearance.ModelCharaId,Time=time};
        fixed(byte* destination=key.Customize)Buffer.MemoryCopy(appearance.Customize.Data,destination,ActorCustomize.Count,ActorCustomize.Count);
        return key;
    }
    public unsafe ActorAppearance ApplyTo(ActorAppearance appearance)
    {
        if(!IsValid)throw new ArgumentException("Invalid client race/customization keyframe.");
        appearance.ModelCharaId=ModelCharaId;
        fixed(byte* source=Customize)Buffer.MemoryCopy(source,appearance.Customize.Data,ActorCustomize.Count,ActorCustomize.Count);
        return appearance;
    }
}
