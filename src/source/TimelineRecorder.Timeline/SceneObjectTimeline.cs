#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Brio.Services.Timeline;

namespace TimelineRecorder.Timeline;
public enum SceneObjectKind { Model, StaticVfx, Prop, Furniture, ActorVfx, PointLight, SpotLight }
public sealed class SceneObjectFrame
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public float Time {get;set;}
    public WorldObjectKeyframe Value {get;set;}=new(){Rotation=Quaternion.Identity,Scale=Vector3.One,Color=Vector4.One};
    public Vector3 Intensity {get;set;}=Vector3.One;
    public float Speed {get;set;}=1;
    public float LightRange { get; set; } = 8;
    public float LightIntensity { get; set; } = 1;
    public float LightAngle { get; set; } = 45;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SceneLightSettings? LightSettings { get; set; }
    public bool Visible {get;set;}=true;
    public KeyframeInterpolationMode Interpolation {get;set;}
    public SceneObjectFrame Clone()=>new(){Id=Id,Time=Time,Value=Value,Intensity=Intensity,Speed=Speed,LightRange=LightRange,LightIntensity=LightIntensity,LightAngle=LightAngle,LightSettings=LightSettings,Visible=Visible,Interpolation=Interpolation};
    internal bool Normalize()
    {
        var value = Value;
        float rotationLength = value.Rotation.LengthSquared();
        if (LightSettings is { IsValid: false } ||
            !Finite(value.Position) || !Finite(value.Scale) || !Finite(value.Color) || !Finite(Intensity) ||
            !float.IsFinite(rotationLength) || rotationLength < .00001f) return false;
        if (!float.IsFinite(Speed) || Speed < 0) Speed = 1;
        LightRange = ClampLight(LightRange, .01f, 200, 8);
        LightIntensity = ClampLight(LightIntensity, 0, 100, 1);
        LightAngle = ClampLight(LightAngle, 1, 179, 45);
        value.Rotation = Quaternion.Normalize(value.Rotation);
        Value = value;
        return true;
    }

    private static float ClampLight(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool Finite(Vector4 v) => Finite(new Vector3(v.X, v.Y, v.Z)) && float.IsFinite(v.W);
}
public sealed class SceneObjectCue
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public float Time {get;set;}
    public bool Start {get;set;}=true;
    public SceneObjectCue Clone()=>new(){Id=Id,Time=Time,Start=Start};
}
public sealed class SceneObjectEntry
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public string Name {get;set;}="";
    public SceneObjectKind Kind {get;set;}
    public string Path {get;set;}="";
    public bool Enabled {get;set;}=true;
    public string? CasterActorId {get;set;}
    public string? TargetActorId {get;set;}
    public int CasterActorSlot {get;set;}
    public int TargetActorSlot {get;set;}
    public ushort PropModel {get;set;}
    public ushort PropType {get;set;}
    public ushort PropVariant {get;set;}=1;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FurnitureGroupId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LoopStaticVfx { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? TrajectoryColor { get; set; }
    public SceneObjectFrame Initial {get;set;}=new();
    public List<SceneObjectFrame> Keys {get;set;}=new();
    public List<SceneObjectCue> Cues {get;set;}=new();
    public HashSet<string> DisabledTracks {get;set;}=new(StringComparer.Ordinal);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsVfx => Kind is SceneObjectKind.StaticVfx or SceneObjectKind.ActorVfx;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLight => IsLightKind(Kind);
    internal static bool IsLightKind(SceneObjectKind kind) => kind is SceneObjectKind.PointLight or SceneObjectKind.SpotLight;
    public float Duration => Math.Max(Keys.Count == 0 ? 0 : Keys.Max(static key => key.Time),
        Cues.Count == 0 ? 0 : Cues.Max(static cue => cue.Time));
    public SceneObjectEntry Clone()=>new(){Id=Id,Name=Name,Kind=Kind,Path=Path,Enabled=Enabled,CasterActorId=CasterActorId,TargetActorId=TargetActorId,CasterActorSlot=CasterActorSlot,TargetActorSlot=TargetActorSlot,PropModel=PropModel,PropType=PropType,PropVariant=PropVariant,FurnitureGroupId=FurnitureGroupId,LoopStaticVfx=LoopStaticVfx,TrajectoryColor=TrajectoryColor,Initial=Initial.Clone(),Keys=Keys.Select(k=>k.Clone()).ToList(),Cues=Cues.Select(c=>c.Clone()).ToList(),DisabledTracks=new(DisabledTracks,StringComparer.Ordinal)};
    // Original Brio WorldObjectTimelineCapability sampling, driven in AAA seconds.
    public SceneObjectFrame Sample(float time)
    {
        SceneObjectFrame? before = null, after = null;
        // A stable time sort picked the first matching end key and the last matching start key.
        // Keep the same tie behavior without sorting or allocating a copy on every playback frame.
        foreach (var key in Keys)
        {
            if (key.Time >= time)
            {
                if (after == null || key.Time < after.Time) after = key;
            }
            else if (before == null || key.Time.CompareTo(before.Time) >= 0) before = key;
        }
        if(after==null)return (before??Initial).Clone();
        if(before==null||after.Time==time)return after.Clone();
        if(after.Interpolation==KeyframeInterpolationMode.Cut)return before.Clone();
        float t=Math.Clamp((time-before.Time)/(after.Time-before.Time),0,1);
        // Brio interpolates P/R/S/Color with Vector3.Lerp / Quaternion.Slerp.
        return new(){Time=time,Value=WorldObjectKeyframe.Lerp(before.Value,after.Value,t),Speed=before.Speed+(after.Speed-before.Speed)*t,Intensity=Vector3.Lerp(before.Intensity,after.Intensity,t),Visible=before.Visible,
            LightRange=float.Lerp(before.LightRange,after.LightRange,t), LightIntensity=float.Lerp(before.LightIntensity,after.LightIntensity,t),
            LightAngle=float.Lerp(before.LightAngle,after.LightAngle,t), LightSettings=before.LightSettings};
    }
    public void Normalize()
    {
        TrajectoryColor = TimelineIo.NormalizeTrajectoryColor(TrajectoryColor);
       if (Kind != SceneObjectKind.Furniture || !Guid.TryParseExact(FurnitureGroupId, "N", out _)) FurnitureGroupId = null;
        if (Kind != SceneObjectKind.StaticVfx) LoopStaticVfx = false;
        Keys??=new();Cues??=new();DisabledTracks??=new();Initial??=new();
        Keys.RemoveAll(k=>!float.IsFinite(k.Time)||k.Time<0);Cues.RemoveAll(k=>!float.IsFinite(k.Time)||k.Time<0);
        Keys.Sort((a,b)=>a.Time.CompareTo(b.Time));Cues.Sort((a,b)=>a.Time.CompareTo(b.Time));
        foreach (var frame in Keys.Prepend(Initial))
            if (!frame.Normalize()) throw new ArgumentException("世界物体参数含无效数值。");
    }
}
