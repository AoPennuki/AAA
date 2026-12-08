using System;

namespace TimelineRecorder.Timeline;

public enum SceneLightFalloff { Linear, Quadratic, Cubic }

// Named controls adapted from Ktisis LightWindow.cs. See LICENSES/Ktisis-0.4.1.2.txt.
public sealed record SceneLightSettings(
    SceneLightFalloff Falloff = SceneLightFalloff.Quadratic,
    float FalloffFactor = 1,
    float AngularFalloff = 0,
    bool Reflections = false,
    bool DynamicShadows = false,
    bool CharacterShadows = false,
    bool ObjectShadows = false,
    float CharacterShadowRange = 0,
    float ShadowNear = .01f,
    float? ShadowFar = null)
{
    internal bool IsValid => Enum.IsDefined(Falloff) && FiniteRange(FalloffFactor, 0, 100) &&
        FiniteRange(AngularFalloff, 0, 179) && FiniteRange(CharacterShadowRange, 0, 1000) &&
        FiniteRange(ShadowNear, .01f, 999.99f) && (!ShadowFar.HasValue || FiniteRange(ShadowFar.Value, ShadowNear + .01f, 1000));

    private static bool FiniteRange(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;
}
