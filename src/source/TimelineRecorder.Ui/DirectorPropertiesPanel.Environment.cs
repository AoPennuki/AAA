#nullable enable
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private bool externalEnvironmentOpenFailed;

    internal void DrawEnvironmentEditorButton()
    {
        if (ImGui.Button(UiText.T("环境编辑器", "Environment Editor", "環境エディター")))
            externalEnvironmentOpenFailed = window.OpenExternalEnvironment?.Invoke() != true;
        if (externalEnvironmentOpenFailed)
            ImGui.TextDisabled(UiText.T("工作区暂不可用，请确认地图已加载。", "The workspace is unavailable while the map loads."));
    }
}
