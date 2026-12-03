#nullable enable
using Dalamud.Bindings.ImGui;
#if AAA_EMBED_HMAPSYNC
using Aaa.MapStageRebuild;
using HMSync.Services;
#endif

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private void DrawPrimaryMapStage()
    {
#if AAA_EMBED_HMAPSYNC
        if (window.NativeMapStages is not { } stages) return;
        stages.ObservePanel();
        var view = stages.Current;
        ImGui.TextUnformatted(view.Name ?? window.MapStage?.Current.Name ?? UiText.T("当前地图", "Current map"));

        bool unavailable = view.Resource == null || view.State is MapNativeStageQa.Status.NoPhases or
            MapNativeStageQa.Status.AbiUnavailable or MapNativeStageQa.Status.CatalogUnavailable or
            MapNativeStageQa.Status.NativeValidationPending or MapNativeStageQa.Status.Checking or MapNativeStageQa.Status.Restoring;
        ImGui.BeginDisabled(unavailable);
        if (ImGui.SmallButton(UiText.T("跟随游戏##nativeMap", "Follow Game##nativeMap")))
            stages.Select(view, null);
        ImGui.EndDisabled();

        ImGui.BeginDisabled(unavailable);
        for (int index = 0; index < view.Options.Length; index++)
        {
            if (index > 0 && index % 8 != 0) ImGui.SameLine();
            uint filter = view.Options[index];
            if (ImGui.Selectable($"{StageLetter(index)}##nativeMap{index}", view.Active == filter, size: new(24, 0)))
                stages.Select(view, filter);
        }
        ImGui.EndDisabled();

        string? status = view.State switch
        {
            MapNativeStageQa.Status.Waiting => UiText.T("正在读取当前地图的原版布局。", "Reading the active original layout."),
            MapNativeStageQa.Status.CatalogUnavailable => UiText.T("未能读取当前布局的原版阶段数据。", "The authored phase data could not be read."),
            MapNativeStageQa.Status.NoPhases => UiText.T("当前布局未识别到其他原版阶段。", "No other authored phase was identified for this layout."),
            MapNativeStageQa.Status.NativeValidationPending => UiText.T("此版本尚未开放原版阶段切换。", "This build does not enable native phase changes."),
            MapNativeStageQa.Status.Checking => UiText.T("正在加载原版阶段并核对布景。", "Loading the original phase and checking scenery."),
            MapNativeStageQa.Status.Restoring when view.Diagnostic == ZoneLoadService.PhaseResult.Restored =>
                UiText.T("正在重新核对原版布景。", "Checking the original scenery again."),
            MapNativeStageQa.Status.Restoring => UiText.T("正在恢复进入地图时的原版布景。", "Restoring the original game scene."),
            MapNativeStageQa.Status.Observed => UiText.T("已核对原生阶段图层。", "Native phase layers verified."),
            MapNativeStageQa.Status.Recovered => UiText.T("目标阶段未能核实，已恢复入图时的布景。", "The requested phase could not be verified. The original scenery was restored."),
            MapNativeStageQa.Status.Failed => view.Diagnostic switch
            {
                ZoneLoadService.PhaseResult.Busy => UiText.T("请先停止场景播放、录制或房间镜像，再重试。", "Stop playback, recording or mirroring, then retry."),
                ZoneLoadService.PhaseResult.ActorUnavailable => UiText.T("请等待角色模型就绪并下坐骑，再重试。", "Wait for the player to be ready and dismount, then retry."),
                ZoneLoadService.PhaseResult.ActorMoved => UiText.T("角色位置未能恢复，须重新核对场景。", "The player's original position could not be verified."),
                ZoneLoadService.PhaseResult.SceneNotReady => UiText.T("当前原生布局仍在变化，请稍后重试。", "The active layout is changing. Retry when it has settled."),
                ZoneLoadService.PhaseResult.ScopeChanged => UiText.T("当前地图或布景已改变，请重新选择。", "The active map or scenery changed. Select again."),
                ZoneLoadService.PhaseResult.PrefetchConflict => UiText.T("游戏正在预载另一个阶段，请等加载结束后重试。", "The game is preloading a different phase. Retry after it settles."),
                ZoneLoadService.PhaseResult.ObjectTableChanged => UiText.T("场景对象正在创建或移除，请稍后重试。", "Scene objects are spawning or being removed. Retry shortly."),
                ZoneLoadService.PhaseResult.DrawTeardownInterrupted => UiText.T("场景对象未能就绪，正在恢复原有显示。", "The scene objects could not be prepared. Restoring their prior drawing state."),
                ZoneLoadService.PhaseResult.CreateSceneMissing => UiText.T("游戏未确认本次原版场景创建。", "The game did not confirm creation of the requested scene."),
                ZoneLoadService.PhaseResult.TimedOut => UiText.T("等待原版阶段就绪超时。", "Timed out waiting for the requested phase."),
                ZoneLoadService.PhaseResult.Restored => UiText.T("游戏报告已恢复，布景核对超时。可再次点击「跟随游戏」。",
                    "The game reported a restore, but the scenery check timed out. Select Follow Game to retry."),
                _ => UiText.T("实际布景与预期阶段尚未吻合。", "The scenery did not match the requested original phase.")
            },
            MapNativeStageQa.Status.AbiUnavailable => UiText.T("当前客户端未通过原生布局接口校验。",
                "The current client's native layout interfaces could not be verified."),
            _ => null
        };
        if (status != null) ImGui.TextWrapped(status);
#else
        ImGui.TextUnformatted(window.MapStage?.Current.Name ?? UiText.T("当前地图", "Current map"));
        ImGui.TextDisabled(UiText.T("此构建没有内置 HMapSync 原生阶段入口。", "This build has no embedded HMapSync phase loader."));
#endif
    }

#if AAA_EMBED_HMAPSYNC
    private static string StageLetter(int index)
    {
        string label = string.Empty;
        do
        {
            label = (char)('A' + index % 26) + label;
            index = index / 26 - 1;
        }
        while (index >= 0);
        return label;
    }
#endif
}
