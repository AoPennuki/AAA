#nullable enable
using System;
using System.Linq;
using System.Numerics;
using Brio.Resources;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private uint[]? cloudTopTextures, cloudSideTextures, particleTextures;

    private WorldEnvironment DrawAdvancedEnvironment(WorldEnvironment value, WorldEnvironment native)
    {
        if (UiLayout.Tree(UiText.T("云层", "Clouds")))
        {
            var clouds = ToggleEffect(value.Clouds, native.Clouds ?? new(null, null, Vector3.One, Vector3.One, 1, 1));
            if (clouds != null)
            {
                cloudTopTextures ??= FindTextures(WorldEnvironment.CloudTexturePath);
                cloudSideTextures ??= FindTextures(WorldEnvironment.CloudSideTexturePath);
                var updated = clouds with
                {
                    TopTexture = DrawEffectTexture(UiText.T("顶部贴图", "Top Texture"), Existing(clouds.TopTexture, cloudTopTextures),
                        cloudTopTextures, WorldEnvironment.CloudTexturePath),
                    SideTexture = DrawEffectTexture(UiText.T("侧面贴图", "Side Texture"), Existing(clouds.SideTexture, cloudSideTextures),
                        cloudSideTextures, WorldEnvironment.CloudSideTexturePath),
                    Color = Color(UiText.T("云层颜色", "Cloud Color"), clouds.Color),
                    ShadowColor = Color(UiText.T("云影颜色", "Shadow Color"), clouds.ShadowColor),
                    Gradient = Slider(UiText.T("云影渐变", "Shadow Gradient"), clouds.Gradient, 0, 2),
                    SideHeight = Slider(UiText.T("侧面高度", "Side Height"), clouds.SideHeight, 0, 2)
                };
                if (updated.IsValid) clouds = updated;
            }
            value = value with { Clouds = clouds };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("雾", "Fog")))
        {
            var fog = ToggleEffect(value.Fog, native.Fog ?? new(Vector4.One, 1000, 0, 0, 1));
            if (fog != null)
            {
                var updated = new FogSettings(Color(UiText.T("雾颜色", "Fog Color"), fog.Color),
                    Slider(UiText.T("距离", "Distance"), fog.Distance, 0, 1000),
                    Slider(UiText.T("浓度", "Thickness"), fog.Thickness, 0, 100),
                    Slider(UiText.T("不透明度", "Opacity"), fog.Opacity, 0, 1),
                    Slider(UiText.T("天空可见度", "Sky Visibility"), fog.SkyVisibility, 0, 1));
                if (updated.IsValid) fog = updated;
            }
            value = value with { Fog = fog };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("雨", "Rain")))
        {
            var rain = ToggleEffect(value.Rain, native.Rain ?? new(Vector4.One, 0, 0.5f, 1, 1, 0));
            if (rain != null)
            {
                var updated = new RainSettings(Color(UiText.T("雨颜色", "Rain Color"), rain.Color),
                    Slider(UiText.T("强度", "Intensity"), rain.Intensity, 0, 1),
                    Slider(UiText.T("雨滴粗细", "Thickness"), rain.Thickness, 0, 1),
                    Slider(UiText.T("重量", "Weight"), rain.Weight, 0, 10),
                    Slider(UiText.T("散射", "Scattering"), rain.Scattering, 0, 10),
                    Slider(UiText.T("雨滴量", "Raindrops"), rain.Drops, 0, 1));
                if (updated.IsValid) rain = updated;
            }
            value = value with { Rain = rain };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("星空与月亮", "Stars and Moon")))
        {
            var stars = ToggleEffect(value.Stars, native.Stars ?? new(0, 1, 0, 1, 0, Vector4.One, 1));
            if (stars != null)
            {
                var updated = new StarSettings(Slider(UiText.T("星星密度", "Star Density"), stars.Density, 0, 20),
                    Slider(UiText.T("星星亮度", "Star Brightness"), stars.Intensity, 0, 2.5f),
                    Slider(UiText.T("星座密度", "Constellation Density"), stars.Constellations, 0, 10),
                    Slider(UiText.T("星座亮度", "Constellation Brightness"), stars.ConstellationIntensity, 0, 2.5f),
                    Slider(UiText.T("银河亮度", "Galaxy Brightness"), stars.GalaxyIntensity, 0, 10),
                    Color(UiText.T("月亮颜色", "Moon Color"), stars.MoonColor),
                    Slider(UiText.T("月亮亮度", "Moon Brightness"), stars.MoonBrightness, 0, 1));
                if (updated.IsValid) stars = updated;
            }
            value = value with { Stars = stars };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("环境粒子", "Environment Particles")))
        {
            var particles = ToggleEffect(value.Particles, native.Particles ?? new(null, Vector4.One, 0, 1, 0, 1, 1, 0.5f, 1));
            if (particles != null)
            {
                particleTextures ??= FindTextures(WorldEnvironment.ParticleTexturePath, first: 1);
                var updated = new EnvironmentParticleSettings(
                    DrawEffectTexture(UiText.T("粒子贴图", "Particle Texture"), Existing(particles.Texture, particleTextures),
                        particleTextures, WorldEnvironment.ParticleTexturePath),
                    Color(UiText.T("粒子颜色", "Particle Color"), particles.Color),
                    Slider(UiText.T("强度", "Intensity"), particles.Intensity, 0, 1),
                    Slider(UiText.T("大小", "Size"), particles.Size, 0, 20),
                    Slider(UiText.T("发光", "Glow"), particles.Glow, 0, 10),
                    Slider(UiText.T("重量", "Weight"), particles.Weight, 0, 10),
                    Slider(UiText.T("扩散", "Spread"), particles.Spread, 0, 10),
                    Slider(UiText.T("速度", "Speed"), particles.Speed, 0, 1),
                    Slider(UiText.T("旋转", "Spin"), particles.Spin, 0, 5));
                if (updated.IsValid) particles = updated;
            }
            value = value with { Particles = particles };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("风", "Wind")))
        {
            var wind = ToggleEffect(value.Wind, native.Wind ?? new(0, 0, 0));
            if (wind != null)
            {
                var updated = new WindSettings(Slider(UiText.T("方向（度）", "Direction (degrees)"), wind.Direction, 0, 360),
                    Slider(UiText.T("角度（度）", "Angle (degrees)"), wind.Angle, 0, 180),
                    Slider(UiText.T("风速", "Wind Speed"), wind.Speed, 0, 1.5f));
                if (updated.IsValid) wind = updated;
            }
            value = value with { Wind = wind };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("水流", "Water Flow")))
        {
            bool enabled = value.Water != null;
            ImGui.BeginDisabled(!enabled && native.Water == null);
            bool changed = ImGui.Checkbox(UiText.T("固定水流进度", "Hold Water Phase"), ref enabled);
            ImGui.EndDisabled();
            var water = changed ? enabled ? native.Water : null : value.Water;
            if (water != null)
            {
                water = new WaterPhaseSettings(
                    WaterPhase(UiText.T("水流进度 1", "Water Phase 1"), water.First),
                    WaterPhase(UiText.T("水流进度 2", "Water Phase 2"), water.Second),
                    WaterPhase(UiText.T("水流进度 3", "Water Phase 3"), water.Third),
                    WaterPhase(UiText.T("水流进度 4", "Water Phase 4"), water.Fourth));
            }
            if (water?.IsValid != false) value = value with { Water = water };
            ImGui.TreePop();
        }
        if (UiLayout.Tree(UiText.T("住宅室内光", "Housing Interior Light")))
        {
            bool enabled = value.IndoorBrightness.HasValue;
            ImGui.BeginDisabled(!enabled && !native.IndoorBrightness.HasValue);
            bool changed = ImGui.Checkbox(UiText.T("覆盖室内亮度", "Override Indoor Brightness"), ref enabled);
            ImGui.EndDisabled();
            float? brightness = changed ? enabled ? native.IndoorBrightness : null : value.IndoorBrightness;
            if (brightness is { } selected && native.IndoorBrightness.HasValue)
                brightness = Slider(UiText.T("室内亮度", "Indoor Brightness"), selected, 0, 1);
            if (!native.IndoorBrightness.HasValue)
                ImGui.TextDisabled(UiText.T("进入住宅室内后可预览。", "Preview is available in a housing interior."));
            value = value with { IndoorBrightness = brightness };
            ImGui.TreePop();
        }
        return value;
    }

    private static T? ToggleEffect<T>(T? value, T initial) where T : class
    {
        bool enabled = value != null;
        bool changed = ImGui.Checkbox(UiText.T("覆盖当前效果", "Override Current Effect"), ref enabled);
        return changed ? enabled ? initial : null : value;
    }

    private static uint[] FindTextures(Func<uint, string> path, int first = 0) =>
        Enumerable.Range(first, 1000 - first).Select(id => (uint)id)
            .Where(id => GameDataProvider.Instance.FileExists(path(id))).ToArray();

    private static uint? Existing(uint? id, uint[] available) =>
        id is { } texture && Array.BinarySearch(available, texture) >= 0 ? texture : null;

    private static uint? DrawEffectTexture(string label, uint? id, uint[] available, Func<uint, string> path)
    {
        string follow = UiText.T("跟随场景", "Follow Scene");
        if (ImGui.BeginCombo(label, id?.ToString("D3") ?? follow))
        {
            if (ImGui.Selectable(follow, id == null)) id = null;
            foreach (uint choice in available)
                if (ImGui.Selectable(choice.ToString("D3"), choice == id)) id = choice;
            ImGui.EndCombo();
        }
        if (id is { } texture && ImBrio.Textures.GetFromGame(path(texture)) is { } preview)
            ImGui.Image(preview.GetWrapOrEmpty().Handle, new Vector2(100, 42));
        return id;
    }

    private static float Slider(string label, float value, float min, float max)
    {
        ImGui.SliderFloat(label, ref value, min, max);
        return value;
    }

    private static float WaterPhase(string label, float value)
    {
        ImGui.DragFloat(label, ref value, .01f, -WaterPhaseSettings.Limit, WaterPhaseSettings.Limit, "%.3f");
        return value;
    }

    private static Vector3 Color(string label, Vector3 value)
    {
        ImGui.ColorEdit3(label, ref value, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr);
        return value;
    }

    private static Vector4 Color(string label, Vector4 value)
    {
        ImGui.ColorEdit4(label, ref value, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr);
        return value;
    }
}
