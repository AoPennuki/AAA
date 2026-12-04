#nullable enable
using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed record WorldEnvironment(uint? SkyTextureId = null, AmbientLightSettings? Lighting = null)
{
    public CloudSettings? Clouds { get; init; }
    public FogSettings? Fog { get; init; }
    public RainSettings? Rain { get; init; }
    public StarSettings? Stars { get; init; }
    public EnvironmentParticleSettings? Particles { get; init; }
    public WindSettings? Wind { get; init; }
    public WaterPhaseSettings? Water { get; init; }
    public float? IndoorBrightness { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? IndoorSsao { get; init; }

    internal bool HasOverrides => HasWeatherOverrides || Lighting != null || Water != null || IndoorBrightness.HasValue || IndoorSsao.HasValue;
    internal bool HasWeatherOverrides => SkyTextureId.HasValue || Clouds != null || Fog != null || Rain != null ||
        Stars != null || Particles != null || Wind != null;
    internal WorldEnvironment WithoutWeatherOverrides() => this with
    {
        SkyTextureId = null, Clouds = null, Fog = null, Rain = null, Stars = null, Particles = null, Wind = null
    };

    internal bool IsValid => SkyTextureId is null or <= 999 && Lighting?.IsValid != false &&
        Clouds?.IsValid != false && Fog?.IsValid != false && Rain?.IsValid != false &&
        Stars?.IsValid != false && Particles?.IsValid != false && Wind?.IsValid != false && Water?.IsValid != false &&
        (IndoorBrightness == null || InRange(IndoorBrightness.Value, 0, 1));
    internal static string SkyTexturePath(uint id) => $"bgcommon/nature/sky/texture/sky_{id:D3}.tex";
    internal static string CloudTexturePath(uint id) => $"bgcommon/nature/cloud/texture/cloud_{id:D3}.tex";
    internal static string CloudSideTexturePath(uint id) => $"bgcommon/nature/cloud/texture/cloudside_{id:D3}.tex";
    internal static string ParticleTexturePath(uint id) => id == 1
        ? "bgcommon/nature/snow/texture/snow.tex"
        : $"bgcommon/nature/dust/texture/dust_{id - 2:D3}.tex";

    internal static bool InRange(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;
    internal static bool IsColor(Vector3 color) => InRange(color.X, 0, 100) && InRange(color.Y, 0, 100) && InRange(color.Z, 0, 100);
    internal static bool IsColor(Vector4 color) => IsColor(new Vector3(color.X, color.Y, color.Z)) && InRange(color.W, 0, 1);
}

public sealed record AmbientLightSettings(Vector3 Sunlight, Vector3 Moonlight, Vector3 Ambient, float Saturation, float Temperature)
{
    // These four sliders are unlabeled in the upstream environment editor.
    public float? Unknown1 { get; init; }
    public float? Unknown2 { get; init; }
    public float? Unknown3 { get; init; }
    public float? Unknown4 { get; init; }
    internal bool IsValid => WorldEnvironment.IsColor(Sunlight) && WorldEnvironment.IsColor(Moonlight) && WorldEnvironment.IsColor(Ambient) &&
        float.IsFinite(Saturation) && Saturation is >= 0 and <= 5 &&
        float.IsFinite(Temperature) && Temperature is >= -2.5f and <= 2.5f &&
        ValidSlider(Unknown1, 10) && ValidSlider(Unknown2, 100) && ValidSlider(Unknown3, 100) && ValidSlider(Unknown4, 1);

    private static bool ValidSlider(float? value, float max) => !value.HasValue || WorldEnvironment.InRange(value.Value, 0, max);
}
