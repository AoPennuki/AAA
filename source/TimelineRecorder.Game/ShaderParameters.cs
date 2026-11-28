using System;
using System.Numerics;
using Brio.Game.Actor.Appearance;

namespace TimelineRecorder.Game;
// Host lifetime/validation around the original Brio parameter override.
public static class ShaderParameters
{
    public static bool IsValid(ModelShaderOverride v)=>Valid(v.SkinColor)&&Valid(v.MuscleTone)&&Valid(v.MouthColor)
        &&Valid(v.HairColor)&&Valid(v.HairHighlight)&&Valid(v.LeftEyeColor)&&Valid(v.RightEyeColor)&&Valid(v.FeatureColor);
    private static bool Valid(float? v)=>!v.HasValue||float.IsFinite(v.Value);
    private static bool Valid(Vector3? v)=>!v.HasValue||(float.IsFinite(v.Value.X)&&float.IsFinite(v.Value.Y)&&float.IsFinite(v.Value.Z));
    private static bool Valid(Vector4? v)=>!v.HasValue||(float.IsFinite(v.Value.X)&&float.IsFinite(v.Value.Y)&&float.IsFinite(v.Value.Z)&&float.IsFinite(v.Value.W));
    public static ModelShaderOverride Merge(ModelShaderOverride a,ModelShaderOverride b)=>new()
    {
        SkinColor=b.SkinColor??a.SkinColor,MuscleTone=b.MuscleTone??a.MuscleTone,MouthColor=b.MouthColor??a.MouthColor,
        HairColor=b.HairColor??a.HairColor,HairHighlight=b.HairHighlight??a.HairHighlight,
        LeftEyeColor=b.LeftEyeColor??a.LeftEyeColor,RightEyeColor=b.RightEyeColor??a.RightEyeColor,FeatureColor=b.FeatureColor??a.FeatureColor
    };
    public static ModelShaderOverride RestoreUnchanged(ModelShaderOverride original,ModelShaderOverride last,ModelShaderOverride current,ModelShaderOverride mask)=>new()
    {
        SkinColor=mask.SkinColor.HasValue&&current.SkinColor==last.SkinColor?original.SkinColor:null,
        MuscleTone=mask.MuscleTone.HasValue&&current.MuscleTone==last.MuscleTone?original.MuscleTone:null,
        MouthColor=mask.MouthColor.HasValue&&current.MouthColor==last.MouthColor?original.MouthColor:null,
        HairColor=mask.HairColor.HasValue&&current.HairColor==last.HairColor?original.HairColor:null,
        HairHighlight=mask.HairHighlight.HasValue&&current.HairHighlight==last.HairHighlight?original.HairHighlight:null,
        LeftEyeColor=mask.LeftEyeColor.HasValue&&current.LeftEyeColor==last.LeftEyeColor?original.LeftEyeColor:null,
        RightEyeColor=mask.RightEyeColor.HasValue&&current.RightEyeColor==last.RightEyeColor?original.RightEyeColor:null,
        FeatureColor=mask.FeatureColor.HasValue&&current.FeatureColor==last.FeatureColor?original.FeatureColor:null
    };
    public static ModelShaderOverride RebaseOriginal(ModelShaderOverride original,ModelShaderOverride last,ModelShaderOverride current,ModelShaderOverride mask)=>Merge(current,RestoreUnchanged(original,last,current,mask));
}
