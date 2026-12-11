#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private sealed record DefaultPathColor(Vector3 Value);
    private readonly ConditionalWeakTable<TimelineActorEntity, DefaultPathColor> actorPathColors = new();
    private readonly ConditionalWeakTable<SceneObjectEntry, DefaultPathColor> objectPathColors = new();
    private int nextActorPathColor;
    private int nextObjectPathColor;
    private bool showAllActorPaths;
    private bool showScenePaths;
    private bool showAllScenePaths;

    private static string ViewportPathsLabel => UiText.T("视口轨迹", "Viewport Paths");
    private static string ShowViewportPathsLabel => UiText.T("开启", "On");
    private static string HideViewportPathsLabel => UiText.T("关闭", "Off");

    internal static float ViewportPathVisibilityControlsWidth()
    {
        var style = ImGui.GetStyle();
        return ImGui.CalcTextSize(ViewportPathsLabel).X + ImGui.CalcTextSize(ShowViewportPathsLabel).X +
            ImGui.CalcTextSize(HideViewportPathsLabel).X + style.ItemSpacing.X * 2 +
            (ImGui.GetFrameHeight() + style.ItemInnerSpacing.X) * 2;
    }

    internal void DrawViewportPathVisibilityControls()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(ViewportPathsLabel);
        ImGui.SameLine();
        bool enabled = showCameraRoute && showRootPath && showAllActorPaths && showScenePaths && showAllScenePaths &&
            showCameraRouteHandles && showRootAxes && showSceneAxes;
        if (ImGui.Checkbox(ShowViewportPathsLabel + "##viewport_paths_on", ref enabled))
            SetAllViewportPaths(true);
        ImGui.SameLine();
        bool disabled = !showCameraRoute && !showRootPath && !showScenePaths;
        if (ImGui.Checkbox(HideViewportPathsLabel + "##viewport_paths_off", ref disabled))
            SetAllViewportPaths(false);
    }

    private void SetAllViewportPaths(bool visible)
    {
        showCameraRoute = showRootPath = showAllActorPaths = showScenePaths = showAllScenePaths = visible;
        showCameraRouteHandles = showRootAxes = showSceneAxes = visible;
        if (visible)
        {
            if (!moveCameraRouteNode && !rotateCameraRouteNode) moveCameraRouteNode = true;
            if (!moveRootSceneHandles && !rotateRootSceneHandles) moveRootSceneHandles = true;
            if (!moveObjectHandles && !rotateObjectHandles) moveObjectHandles = true;
            return;
        }
        CancelCameraRouteDrag();
        CancelRootSceneDrag();
    }

    private static Vector3 PaletteColor(int index)
    {
        float hue = (float)((index * .618033988749895 + .54) % 1.0) * 6f;
        float mid = 1f - .64f * MathF.Abs(hue % 2f - 1f);
        const float low = .36f;
        return (int)hue switch
        {
            0 => new(1f, mid, low), 1 => new(mid, 1f, low), 2 => new(low, 1f, mid),
            3 => new(low, mid, 1f), 4 => new(mid, low, 1f), _ => new(1f, low, mid)
        };
    }

    private Vector3 ActorPathColor(TimelineActorEntity actor, ActorTimeline timeline)
    {
        // Seed in workspace order before drawing, independent of the currently selected role.
        if (!actorPathColors.TryGetValue(actor, out _))
            foreach (var entry in controller.ActorWorkspaceEntries)
                if (!actorPathColors.TryGetValue(entry, out _)) actorPathColors.Add(entry, new(PaletteColor(nextActorPathColor++)));
        return timeline.TrajectoryColor ?? actorPathColors.GetValue(actor, _ => new(PaletteColor(nextActorPathColor++))).Value;
    }

    private Vector3 ObjectPathColor(SceneObjectEntry entry)
    {
        if (!objectPathColors.TryGetValue(entry, out _))
            foreach (var item in controller.SceneObjects)
                if (!objectPathColors.TryGetValue(item, out _)) objectPathColors.Add(item, new(PaletteColor(nextObjectPathColor++)));
        return entry.TrajectoryColor ?? objectPathColors.GetValue(entry, _ => new(PaletteColor(nextObjectPathColor++))).Value;
    }

    private void DrawActorPathOptions(ActorTimeline timeline)
    {
        ImGui.Checkbox(UiText.T("显示全部角色轨迹", "Show All Actor Paths"), ref showAllActorPaths);
        if (controller.SelectedActorWorkspaceEntry is not { } actor) return;
        var color = ActorPathColor(actor, timeline);
        if (ImGui.ColorEdit3(UiText.T("角色轨迹颜色", "Actor Path Color"), ref color, ImGuiColorEditFlags.NoInputs))
            controller.SetViewportRootColor(color);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("默认色", "Default Color") + "##root_path")) controller.SetViewportRootColor(null);
    }

    private void DrawScenePathOptions(SceneObjectEntry entry)
    {
        ImGui.Checkbox(UiText.T("视口物体轨迹", "Viewport Object Paths"), ref showScenePaths);
        ImGui.Checkbox(UiText.T("显示全部物体轨迹", "Show All Object Paths"), ref showAllScenePaths);
        var color = ObjectPathColor(entry);
        if (ImGui.ColorEdit3(UiText.T("物体轨迹颜色", "Object Path Color"), ref color, ImGuiColorEditFlags.NoInputs))
            entry.TrajectoryColor = TimelineIo.NormalizeTrajectoryColor(color);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("默认色", "Default Color") + "##scene_path")) entry.TrajectoryColor = null;
    }

    private sealed class PathSegments<T>
    {
        private List<T>.Enumerator version;
        private int cachedStride;
        private readonly List<(int Start, int End)> segments = new();
        private readonly List<int> nodes = new();

        internal IReadOnlyList<int> Nodes => nodes;

        internal IReadOnlyList<(int Start, int End)> Read(List<T> keys, int stride, Func<T, bool> separates)
        {
            if (cachedStride == stride)
            {
                try
                {
                    var probe = version;
                    probe.MoveNext();
                    return segments;
                }
                catch (InvalidOperationException) { } // The ordered key list was edited.
            }
            version = keys.GetEnumerator();
            cachedStride = stride;
            segments.Clear();
            nodes.Clear();
            if (keys.Count == 0) return segments;
            nodes.Add(0);
            int start = 0;
            for (int end = 1; end < keys.Count; end++)
            {
                if (separates(keys[end]))
                {
                    if (end - 1 > start)
                    {
                        segments.Add((start, end - 1));
                        nodes.Add(end - 1);
                    }
                    nodes.Add(end);
                    start = end;
                }
                else if (end - start >= stride || end == keys.Count - 1)
                {
                    segments.Add((start, end));
                    nodes.Add(end);
                    start = end;
                }
            }
            return segments;
        }
    }

    private readonly ConditionalWeakTable<List<ActorRootKeyframe>, PathSegments<ActorRootKeyframe>> rootPathSegments = new();
    private readonly ConditionalWeakTable<List<SceneObjectFrame>, PathSegments<SceneObjectFrame>> scenePathSegments = new();

    private bool SelectSceneTrajectoryNode(SceneObjectEntry entry, SceneObjectFrame key)
    {
        if (!controller.SelectViewportSceneKey(entry.Id, key.Id)) return false;
        state.Selection = entry.IsLight ? DirectorSelectionKind.SceneLight : DirectorSelectionKind.SceneObject;
        state.ActiveTimelineTrack = "scene-transform";
        state.SelectedActorId = null;
        state.ActorTrackOverview = false;
        state.ActorPickerVisible = false;
        string token = TimelineController.SceneKeyToken(entry.Id, state.ActiveTimelineTrack, key.Id);
        if (!state.SelectedTimelineKeys.Contains(token)) state.ClearTimelineKeySelection();
        state.SelectedTimelineKeys.Add(token);
        return true;
    }
}
