#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private string? trajectoryRangeAnchor;
    private string? trajectoryShapePivot;
    private string? trajectoryResampleMessage;
    private double trajectoryResampleUntil;

    private static bool IsTrajectoryAltDown() =>
        ImGui.GetIO().KeyAlt || ImGui.IsKeyDown(ImGuiKey.LeftAlt) || ImGui.IsKeyDown(ImGuiKey.RightAlt) ||
        DirectorInput.IsNativeKeyDown(18);

    private static bool IsTrajectorySelectionModifier() => DirectorInput.IsShiftDown() || DirectorInput.IsCtrlDown();

    internal static int TrajectoryNodeHitIndex(int count, int current, int pivot, bool extend)
    {
        if (count == 0) return -1;
        if (pivot >= 0) return pivot;
        return !extend && current >= 0 ? (current + 1) % count : 0;
    }

    internal static bool PreferTrajectoryNodePress(bool extend, bool alt, bool shapeArmed, bool directlyOnOtherNode) =>
        extend || !shapeArmed && (alt || directlyOnOtherNode);

    private bool IsTrajectoryShapeArmed(string? token) => token != null &&
        trajectoryShapePivot == token && state.SelectedTimelineKeys.Contains(token);

    private (List<T> Keys, T? Following)? ReadTrajectoryRange<T>(IReadOnlyList<T> keys, Func<T, string> token, string pivot,
        Func<T, T, bool> canJoin) where T : class, ITimedKeyframe
    {
        if (!IsTrajectoryShapeArmed(pivot)) return null;
        for (int i = 1; i < keys.Count - 1; i++)
        {
            if (token(keys[i]) != pivot) continue;
            int start = i, end = i;
            while (start > 0 && Selected(keys[start - 1]) && canJoin(keys[start - 1], keys[start])) start--;
            while (end + 1 < keys.Count && Selected(keys[end + 1]) && canJoin(keys[end], keys[end + 1])) end++;
            if (start == i || end == i) return null;
            var range = new List<T>(end - start + 1);
            for (int index = start; index <= end; index++) range.Add(keys[index]);
            return (range, end + 1 < keys.Count ? keys[end + 1] : null);
        }
        return null;

        bool Selected(T key) => state.SelectedTimelineKeys.Contains(token(key));
    }

    private void SelectTrajectoryKey<T>(IReadOnlyList<T> keys, int index, Func<T, string> token,
        Func<T, T, bool> canJoin) where T : ITimedKeyframe
    {
        string selected = token(keys[index]);
        bool ctrl = DirectorInput.IsCtrlDown();
        bool shift = DirectorInput.IsShiftDown();
        if (!shift && IsTrajectoryAltDown() && state.SelectedTimelineKeys.Contains(selected))
        {
            bool hasBefore = index > 0 && IsSelected(keys[index - 1]) && canJoin(keys[index - 1], keys[index]);
            bool hasAfter = index + 1 < keys.Count && IsSelected(keys[index + 1]) && canJoin(keys[index], keys[index + 1]);
            trajectoryShapePivot = hasBefore && hasAfter ? selected : null;
            if (trajectoryShapePivot == null)
                ImGui.SetTooltip(UiText.T("请选择同一连续区间内的中间节点。", "Choose an interior key in one continuous range."));
            return;
        }
        trajectoryShapePivot = null;

        string? anchor = trajectoryRangeAnchor;
        int start = -1;
        if (shift && anchor != null && state.SelectedTimelineKeys.Contains(anchor))
            for (int i = 0; i < keys.Count; i++)
                if (token(keys[i]) == anchor) { start = i; break; }

        if (!ctrl)
        {
            state.ClearTimelineKeySelection();
            controller.ClearTimelineKeySelection();
        }
        if (start >= 0)
        {
            for (int i = Math.Min(start, index); i <= Math.Max(start, index); i++)
                if (!TimelineController.IsPlaybackHold(keys[i].Id))
                    state.SelectedTimelineKeys.Add(token(keys[i]));
            return;
        }
        if (!state.SelectedTimelineKeys.Add(selected) && ctrl) state.SelectedTimelineKeys.Remove(selected);
        trajectoryRangeAnchor = selected;

        bool IsSelected(T key) => !TimelineController.IsPlaybackHold(key.Id) && state.SelectedTimelineKeys.Contains(token(key));
    }

    private void DrawTrajectoryCurveTool<T>(IReadOnlyList<T> keys, Func<T, string> token, bool editable,
        Func<IReadOnlySet<string>, bool, bool> apply, Func<IReadOnlySet<string>, int, IReadOnlyList<T>> resample)
        where T : ITimedKeyframe
    {
        var ids = editable && state.SelectedTimelineKeys.Count > 0
            ? keys.Where(key => state.SelectedTimelineKeys.Contains(token(key))).Select(key => key.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        ImGui.BeginDisabled(ids.Count == 0);
        if (ImGui.SmallButton(UiText.T("平滑曲线", "Smooth Curve", "滑らかな曲線"))) apply(ids, true);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("直线", "Linear", "直線"))) apply(ids, false);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.T("Shift 点击两端选择区间。Alt 选中中间关键帧，再沿移动轴拖动。同一连续区间的两端固定。",
                "Shift-click both ends, then Alt-select an interior key and drag a move axis. The continuous range ends stay fixed."));

        ImGui.BeginDisabled(ids.Count < 2);
        if (ImGui.SmallButton(UiText.T("补点 30 fps", "Add Keys 30 fps", "補間キー 30 fps"))) AddKeys(30);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("补点 60 fps", "Add Keys 60 fps", "補間キー 60 fps"))) AddKeys(60);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.T("采样选区内的现有运动并生成可编辑节点。硬切保留。",
                "Sample the existing motion into editable keys. Hard cuts are kept."));
        if (trajectoryResampleMessage != null && ImGui.GetTime() < trajectoryResampleUntil)
            ImGui.TextWrapped(trajectoryResampleMessage);

        void AddKeys(int framesPerSecond)
        {
            var added = resample(ids, framesPerSecond);
            foreach (var key in added) state.SelectedTimelineKeys.Add(token(key));
            trajectoryShapePivot = null;
            trajectoryResampleMessage = added.Count > 0
                ? UiText.T($"已补 {added.Count} 个轨迹节点", $"Added {added.Count} trajectory keys", $"軌跡キーを {added.Count} 個追加")
                : UiText.T("本次没有补点。请检查所选节点、轨道状态和区间长度。",
                    "No keys were added. Check the selection, track state, and range length.");
            trajectoryResampleUntil = ImGui.GetTime() + 5;
        }
    }
}
