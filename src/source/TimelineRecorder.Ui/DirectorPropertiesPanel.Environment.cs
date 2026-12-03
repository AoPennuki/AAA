#nullable enable
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private bool externalEnvironmentOpenFailed;

    internal void DrawEnvironmentEditorButton()
    {
        if (ImGui.Button(UiText.T("Ktisis 环境编辑器", "Ktisis Environment Editor", "Ktisis 環境エディター")))
            externalEnvironmentOpenFailed = window.OpenExternalEnvironment?.Invoke() != true;

        if (externalEnvironmentOpenFailed && ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T(
                "无法打开。请启用随包提供的 Ktisis，并等当前场景加载完成。",
                "Enable the bundled Ktisis and wait for the current scene to load.",
                "同梱の Ktisis を有効にして、現在のシーンの読み込み完了を待ってください。"));
    }
}
