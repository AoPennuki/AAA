#nullable enable
using Aaa.MapAdditionalContent;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private void DrawMapAdditionalContent()
    {
        if (window.MapAdditionalContent is not { } additional) return;
        additional.ObservePanel();
        var view = additional.Current;

        ImGui.TextUnformatted(UiText.T("额外加载", "Additional Scenery"));

        if (view.State is MapAdditionalContentRuntime.Status.Ready or MapAdditionalContentRuntime.Status.Failed)
        {
            if (ImGui.SmallButton(UiText.T("加载测试布景", "Load Test Scenery"))) additional.Choose(view, load: true);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("补载当前布局缺席的测试布景", "Load test scenery missing from the current layout"));
        }
        if (view.State is MapAdditionalContentRuntime.Status.Preparing or MapAdditionalContentRuntime.Status.Activated or
            MapAdditionalContentRuntime.Status.Restoring)
        {
            if (ImGui.SmallButton(UiText.T("卸载额外布景", "Unload Additional Scenery"))) additional.Choose(view, load: false);
        }

        string? status = view.State switch
        {
            MapAdditionalContentRuntime.Status.WaitingForMap => UiText.T("等待当前地图就绪。", "Waiting for the current map."),
            MapAdditionalContentRuntime.Status.NoReviewedContent => UiText.T("当前地图暂无可额外加载的布景。", "No additional scenery is available for this map."),
            MapAdditionalContentRuntime.Status.DisasterSceneryPending => UiText.T("灾后补载由上方 B 按钮启动。", "Use Stage B above to load the post-disaster preview."),
            MapAdditionalContentRuntime.Status.AlreadyPresent => UiText.T("目标布景已在当前场景中。", "The target scenery is already in the current scene."),
            MapAdditionalContentRuntime.Status.QaOnly => UiText.T("此地图的额外布景待实机验收。", "Additional scenery for this map awaits in-game verification."),
            MapAdditionalContentRuntime.Status.Unavailable => UiText.T("当前场景暂无法额外加载。", "Additional loading is unavailable in the current scene."),
            MapAdditionalContentRuntime.Status.Preparing => UiText.T("正在加载测试布景。", "Preparing test scenery."),
            MapAdditionalContentRuntime.Status.Activated => UiText.T("测试布景已启用，待画面核验。", "Test scenery is activated. Visual verification is pending."),
            MapAdditionalContentRuntime.Status.Restoring => UiText.T("额外布景尚未确认卸载。", "Additional scenery cleanup is unconfirmed."),
            MapAdditionalContentRuntime.Status.Failed => UiText.T("额外布景加载失败。", "Additional scenery failed to load."),
            _ => null
        };
        if (status != null) ImGui.TextWrapped(status);
    }
}

