#nullable enable
using System.Linq;
using System.Numerics;
using Brio.Resources;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private uint[]? skyTextures;
    private bool environmentApplyFailed;

    private void DrawEnvironmentVisuals()
    {
        if (!UiLayout.Tree(UiText.T("天空与环境光", "Sky and Ambient Lighting", "空と環境光"))) return;
        try
        {
            if (controller.ReadWorldEnvironment(out var status) is not { } native)
            {
                ImGui.TextWrapped(status switch
                {
                    EnvironmentReadStatus.NotLoggedIn => UiText.T("登录并进入场景后可读取环境。", "Enter a scene to read environment settings."),
                    EnvironmentReadStatus.SceneLoading => UiText.T("正在等待当前场景加载完成。", "Waiting for the current scene to load."),
                    EnvironmentReadStatus.UnsupportedSdk => UiText.T("当前 Dalamud SDK 版本未通过环境接口核验。", "The environment interface has not been verified for this Dalamud SDK."),
                    EnvironmentReadStatus.UnsupportedClient => UiText.T("当前游戏客户端未通过核验。本版环境工具仅支持已核验的国服 7.58 构建。", "This build supports environment tools on the verified CN 7.58 client only."),
                    EnvironmentReadStatus.ImageReadFailed => UiText.T("暂时无法读取游戏文件，将自动重试。", "The game image could not be read. Retrying automatically."),
                    EnvironmentReadStatus.NativeEntryChanged => UiText.T("游戏的环境接口已变化。", "The game's environment interface has changed."),
                    _ => UiText.T("当前无法读取环境接口。", "The environment interface is unavailable.")
                });
                return;
            }

            var value = controller.ManualWorld.Environment ?? new();
            var draft = value;
            bool skyEnabled = draft.SkyTextureId.HasValue;
            if (ImGui.Checkbox(UiText.T("替换天空贴图", "Override Sky Texture", "空のテクスチャを変更"), ref skyEnabled))
            {
                var textures = AvailableSkyTextures();
                uint? defaultSky = native.SkyTextureId is { } active && textures.Contains(active)
                    ? active : textures.Length > 0 ? textures[0] : null;
                draft = draft with { SkyTextureId = skyEnabled ? defaultSky : null };
            }
            if (draft.SkyTextureId is { } sky)
            {
                var textures = AvailableSkyTextures();
                if (ImGui.BeginCombo(UiText.T("天空贴图", "Sky Texture", "空のテクスチャ"), $"{sky:D3}"))
                {
                    foreach (var id in textures)
                        if (ImGui.Selectable($"{id:D3}", id == sky))
                            draft = draft with { SkyTextureId = id };
                    ImGui.EndCombo();
                }
                if (draft.SkyTextureId is { } texture && textures.Contains(texture) &&
                    ImBrio.Textures.GetFromGame(WorldEnvironment.SkyTexturePath(texture)) is { } preview)
                    ImGui.Image(preview.GetWrapOrEmpty().Handle, new Vector2(112, 48));
            }
            bool lightingEnabled = draft.Lighting != null;
            ImGui.BeginDisabled(!lightingEnabled && native.Lighting == null);
            if (ImGui.Checkbox(UiText.T("调整环境光", "Override Ambient Lighting", "環境光を変更"), ref lightingEnabled))
                draft = draft with { Lighting = lightingEnabled ? native.Lighting : null };
            ImGui.EndDisabled();
            if (draft.Lighting is { } lighting)
            {
                var sun = lighting.Sunlight;
                var moon = lighting.Moonlight;
                var ambient = lighting.Ambient;
                float saturation = lighting.Saturation;
                float temperature = lighting.Temperature;
                const ImGuiColorEditFlags colors = ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr;
                ImGui.ColorEdit3(UiText.T("日光颜色", "Sunlight Color", "日光の色"), ref sun, colors);
                ImGui.ColorEdit3(UiText.T("月光颜色", "Moonlight Color", "月光の色"), ref moon, colors);
                ImGui.ColorEdit3(UiText.T("环境光颜色", "Ambient Color", "環境光の色"), ref ambient, colors);
                ImGui.SliderFloat(UiText.T("环境光饱和度", "Ambient Saturation", "環境光の彩度"), ref saturation, 0, 5);
                ImGui.SliderFloat(UiText.T("环境光色温", "Ambient Temperature", "環境光の色温度"), ref temperature, -2.5f, 2.5f);
                var updated = new AmbientLightSettings(
                    Vector3.Clamp(sun, Vector3.Zero, new(100)),
                    Vector3.Clamp(moon, Vector3.Zero, new(100)),
                    Vector3.Clamp(ambient, Vector3.Zero, new(100)), saturation, temperature);
                if (updated.IsValid) draft = draft with { Lighting = updated };
            }
            draft = DrawAdvancedEnvironment(draft, native);
            if (draft != value)
            {
                controller.ManualWorld.Environment = draft;
                environmentApplyFailed = !controller.PreviewWorldEnvironment();
            }
            if (environmentApplyFailed)
                ImGui.TextWrapped(UiText.T("环境预览未启用。请确认贴图可用且地图已加载。", "Preview could not start. Check the texture and wait for the map to load."));
        }
        finally { ImGui.TreePop(); }
    }

    private uint[] AvailableSkyTextures() => skyTextures ??= Enumerable.Range(0, 1000).Select(id => (uint)id)
        .Where(id => GameDataProvider.Instance.FileExists(WorldEnvironment.SkyTexturePath(id))).ToArray();
}
