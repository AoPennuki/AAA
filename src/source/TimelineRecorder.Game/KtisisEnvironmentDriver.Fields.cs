// Named fields adapted from Ktisis EnvState and Structs/Env/Weather at
// ae50257292a700cdc813e0c239ece7ec51df56ac. See LICENSES/Ktisis-0.4.1.2.txt.
#nullable enable
using System.Numerics;
using System.Runtime.InteropServices;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class KtisisEnvironmentDriver
{
    [StructLayout(LayoutKind.Explicit)]
    internal struct EnvironmentFields
    {
        [FieldOffset(0x008)] internal uint Sky;
        [FieldOffset(0x020)] internal Vector3 Sunlight;
        [FieldOffset(0x02C)] internal Vector3 Moonlight;
        [FieldOffset(0x038)] internal Vector3 Ambient;
        [FieldOffset(0x044)] private float LightUnknown1;
        [FieldOffset(0x048)] internal float Saturation;
        [FieldOffset(0x04C)] internal float Temperature;
        [FieldOffset(0x050)] private float LightUnknown2;
        [FieldOffset(0x054)] private float LightUnknown3;
        [FieldOffset(0x058)] private float LightUnknown4;

        [FieldOffset(0x098)] private float ConstellationIntensity;
        [FieldOffset(0x09C)] private float Constellations;
        [FieldOffset(0x0A0)] private float Stars;
        [FieldOffset(0x0A4)] private float GalaxyIntensity;
        [FieldOffset(0x0A8)] private float StarIntensity;
        [FieldOffset(0x0AC)] private Vector4 MoonColor;
        [FieldOffset(0x0BC)] private float MoonBrightness;

        [FieldOffset(0x0C0)] private Vector4 FogColor;
        [FieldOffset(0x0D0)] private float FogDistance;
        [FieldOffset(0x0D4)] private float FogThickness;
        [FieldOffset(0x0E0)] private float FogOpacity;
        [FieldOffset(0x0E4)] private float FogSkyVisibility;

        [FieldOffset(0x148)] private Vector3 CloudColor;
        [FieldOffset(0x154)] private Vector3 CloudShadowColor;
        [FieldOffset(0x160)] private float CloudGradient;
        [FieldOffset(0x164)] private float CloudSideHeight;
        [FieldOffset(0x168)] private uint CloudTopTexture;
        [FieldOffset(0x16C)] private uint CloudSideTexture;

        [FieldOffset(0x170)] private float RainDrops;
        [FieldOffset(0x174)] private float RainIntensity;
        [FieldOffset(0x178)] private float RainWeight;
        [FieldOffset(0x17C)] private float RainScattering;
        [FieldOffset(0x184)] private float RainThickness;
        [FieldOffset(0x188)] private Vector4 RainColor;

        [FieldOffset(0x1A8)] private float ParticleIntensity;
        [FieldOffset(0x1AC)] private float ParticleWeight;
        [FieldOffset(0x1B0)] private float ParticleSpread;
        [FieldOffset(0x1B4)] private float ParticleSpeed;
        [FieldOffset(0x1B8)] private float ParticleSize;
        [FieldOffset(0x1BC)] private Vector4 ParticleColor;
        [FieldOffset(0x1CC)] private float ParticleGlow;
        [FieldOffset(0x1D0)] private float ParticleSpin;
        [FieldOffset(0x1D4)] private uint ParticleTexture;

        [FieldOffset(0x1D8)] private float WindDirection;
        [FieldOffset(0x1DC)] private float WindAngle;
        [FieldOffset(0x1E0)] private float WindSpeed;

        internal readonly WorldEnvironment Read()
        {
            var lighting = new AmbientLightSettings(Sunlight, Moonlight, Ambient, Saturation, Temperature)
            {
                Unknown1 = Slider(LightUnknown1, 10),
                Unknown2 = Slider(LightUnknown2, 100),
                Unknown3 = Slider(LightUnknown3, 100),
                Unknown4 = Slider(LightUnknown4, 1)
            };
            var clouds = new CloudSettings(TextureId(CloudTopTexture), TextureId(CloudSideTexture),
                CloudColor, CloudShadowColor, CloudGradient, CloudSideHeight);
            var fog = new FogSettings(FogColor, FogDistance, FogThickness, FogOpacity, FogSkyVisibility);
            var rain = new RainSettings(RainColor, RainIntensity, RainThickness, RainWeight, RainScattering, RainDrops);
            var stars = new StarSettings(Stars, StarIntensity, Constellations, ConstellationIntensity, GalaxyIntensity, MoonColor, MoonBrightness);
            var particles = new EnvironmentParticleSettings(TextureId(ParticleTexture),
                ParticleColor, ParticleIntensity, ParticleSize, ParticleGlow, ParticleWeight, ParticleSpread, ParticleSpeed, ParticleSpin);
            var wind = new WindSettings(WindDirection, WindAngle, WindSpeed);
            return new WorldEnvironment(TextureId(Sky), lighting.IsValid ? lighting : null)
            {
                Clouds = clouds.IsValid ? clouds : null,
                Fog = fog.IsValid ? fog : null,
                Rain = rain.IsValid ? rain : null,
                Stars = stars.IsValid ? stars : null,
                Particles = particles.IsValid ? particles : null,
                Wind = wind.IsValid ? wind : null
            };

            static uint? TextureId(uint id) => id <= 999 ? id : null;
            static float? Slider(float value, float maximum) => WorldEnvironment.InRange(value, 0, maximum) ? value : null;
        }

        internal void Apply(WorldEnvironment settings)
        {
            if (settings.SkyTextureId is { } sky) Sky = sky;
            if (settings.Lighting is { } lighting)
            {
                Sunlight = lighting.Sunlight;
                Moonlight = lighting.Moonlight;
                Ambient = lighting.Ambient;
                Saturation = lighting.Saturation;
                Temperature = lighting.Temperature;
                if (lighting.Unknown1 is { } first) LightUnknown1 = first;
                if (lighting.Unknown2 is { } second) LightUnknown2 = second;
                if (lighting.Unknown3 is { } third) LightUnknown3 = third;
                if (lighting.Unknown4 is { } fourth) LightUnknown4 = fourth;
            }
            if (settings.Clouds is { } clouds)
            {
                if (clouds.TopTexture is { } top) CloudTopTexture = top;
                if (clouds.SideTexture is { } side) CloudSideTexture = side;
                CloudColor = clouds.Color;
                CloudShadowColor = clouds.ShadowColor;
                CloudGradient = clouds.Gradient;
                CloudSideHeight = clouds.SideHeight;
            }
            if (settings.Fog is { } fog)
            {
                FogColor = fog.Color;
                FogDistance = fog.Distance;
                FogThickness = fog.Thickness;
                FogOpacity = fog.Opacity;
                FogSkyVisibility = fog.SkyVisibility;
            }
            if (settings.Rain is { } rain)
            {
                RainColor = rain.Color;
                RainIntensity = rain.Intensity;
                RainThickness = rain.Thickness;
                RainWeight = rain.Weight;
                RainScattering = rain.Scattering;
                RainDrops = rain.Drops;
            }
            if (settings.Stars is { } stars)
            {
                Stars = stars.Density;
                StarIntensity = stars.Intensity;
                Constellations = stars.Constellations;
                ConstellationIntensity = stars.ConstellationIntensity;
                GalaxyIntensity = stars.GalaxyIntensity;
                MoonColor = stars.MoonColor;
                MoonBrightness = stars.MoonBrightness;
            }
            if (settings.Particles is { } particles)
            {
                if (particles.Texture is { } texture) ParticleTexture = texture;
                ParticleColor = particles.Color;
                ParticleIntensity = particles.Intensity;
                ParticleSize = particles.Size;
                ParticleGlow = particles.Glow;
                ParticleWeight = particles.Weight;
                ParticleSpread = particles.Spread;
                ParticleSpeed = particles.Speed;
                ParticleSpin = particles.Spin;
            }
            if (settings.Wind is { } wind)
            {
                WindDirection = wind.Direction;
                WindAngle = wind.Angle;
                WindSpeed = wind.Speed;
            }
        }
    }
}
