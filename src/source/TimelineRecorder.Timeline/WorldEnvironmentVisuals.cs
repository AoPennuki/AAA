#nullable enable
using System.Numerics;
using static TimelineRecorder.Timeline.WorldEnvironment;

namespace TimelineRecorder.Timeline;

public sealed record CloudSettings(uint? TopTexture, uint? SideTexture, Vector3 Color, Vector3 ShadowColor, float Gradient, float SideHeight)
{
    internal bool IsValid => TopTexture is null or <= 999 && SideTexture is null or <= 999 &&
        IsColor(Color) && IsColor(ShadowColor) && InRange(Gradient, 0, 2) && InRange(SideHeight, 0, 2);
}

public sealed record FogSettings(Vector4 Color, float Distance, float Thickness, float Opacity, float SkyVisibility)
{
    internal bool IsValid => IsColor(Color) && InRange(Distance, 0, 1000) && InRange(Thickness, 0, 100) &&
        InRange(Opacity, 0, 1) && InRange(SkyVisibility, 0, 1);
}

public sealed record RainSettings(Vector4 Color, float Intensity, float Thickness, float Weight, float Scattering, float Drops)
{
    internal bool IsValid => IsColor(Color) && InRange(Intensity, 0, 1) && InRange(Thickness, 0, 1) &&
        InRange(Weight, 0, 10) && InRange(Scattering, 0, 10) && InRange(Drops, 0, 1);
}

public sealed record StarSettings(float Density, float Intensity, float Constellations, float ConstellationIntensity,
    float GalaxyIntensity, Vector4 MoonColor, float MoonBrightness)
{
    internal bool IsValid => InRange(Density, 0, 20) && InRange(Intensity, 0, 2.5f) && InRange(Constellations, 0, 10) &&
        InRange(ConstellationIntensity, 0, 2.5f) && InRange(GalaxyIntensity, 0, 10) &&
        IsColor(MoonColor) && InRange(MoonBrightness, 0, 1);
}

public sealed record EnvironmentParticleSettings(uint? Texture, Vector4 Color, float Intensity, float Size, float Glow,
    float Weight, float Spread, float Speed, float Spin)
{
    internal bool IsValid => Texture is null or >= 1 and <= 999 && IsColor(Color) && InRange(Intensity, 0, 1) &&
        InRange(Size, 0, 20) && InRange(Glow, 0, 10) && InRange(Weight, 0, 10) && InRange(Spread, 0, 10) &&
        InRange(Speed, 0, 1) && InRange(Spin, 0, 5);
}

public sealed record WindSettings(float Direction, float Angle, float Speed)
{
    internal bool IsValid => InRange(Direction, 0, 360) && InRange(Angle, 0, 180) && InRange(Speed, 0, 1.5f);
}

public sealed record WaterPhaseSettings(float First, float Second, float Third, float Fourth)
{
    internal const float Limit = 100_000;
    internal bool IsValid => InRange(First, -Limit, Limit) && InRange(Second, -Limit, Limit) &&
        InRange(Third, -Limit, Limit) && InRange(Fourth, -Limit, Limit);
}
