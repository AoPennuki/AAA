#nullable enable
using System;
using System.Numerics;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private bool showCameraRoute;

    internal unsafe bool DrawCameraRoute(Vector2 origin, Vector2 size, bool pointerAvailable)
    {
        var keys = controller.CameraTimeline.Keyframes;
        if (controller.IsCameraRecording || !showCameraRoute || state.BoneWorkspace ||
            keys.Count == 0 || !controller.IsCameraTrackEnabled("camera"))
        {
            CancelCameraRouteDrag();
            return false;
        }
        bool cameraSelected = state.Selection == DirectorSelectionKind.Camera;
        if (!cameraSelected) CancelCameraRouteDrag();
        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null)
        {
            CancelCameraRouteDrag();
            return false;
        }

        var scene = &camera->CameraBase.SceneCamera;
        var view = (Matrix4x4)scene->ViewMatrix;
        var viewport = ImGui.GetMainViewport();
        var draw = ImGui.GetBackgroundDrawList(viewport);
        Vector2 max = origin + size;
        Vector2 mouse = ImGui.GetMousePos();
        bool interactive = pointerAvailable && !OwnsCameraRouteDrag && !window.OwnsFreeCameraDrag &&
            !ImGui.IsMouseDown(ImGuiMouseButton.Right) && !ImGui.IsAnyItemActive() &&
            !window.HasOpenFilePicker && !ImGui.GetIO().AppFocusLost && !ImGui.GetIO().WantTextInput && !DirectorInput.IsGameTextInputActive() &&
            !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        uint route = ImGui.GetColorU32(controller.CameraTimeline.RouteColor);
        uint cutColor = ImGui.GetColorU32(new Vector4(1, .65f, .3f, 1));
        float radius = 4 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var hoveredNodes = new List<(int Index, float Distance)>();
        float hitRadiusSquared = radius * radius * 4;
        bool directNodePress = false;
        bool pressed = interactive && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        string? selectedKey = controller.CameraState.SelectedKeyframeId;
        var follow = new TimelineController.CameraFollowSampleCache();
        draw.PushClipRect(origin, max, true);
        try
        {
            int subdivisions = Math.Clamp(2048 / keys.Count, 1, 16);
            Vector2? previous = null;
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                bool cut = key.Kind == CameraKeyframeKind.Cut || key.Interpolation == KeyframeInterpolationMode.Cut;
                if (i > 0 && !cut && key.Time > keys[i - 1].Time)
                {
                    float start = keys[i - 1].Time;
                    for (int step = 1; step < subdivisions; step++)
                    {
                        var point = Project(start + (key.Time - start) * step / subdivisions);
                        if (previous is { } from && point is { } to) draw.AddLine(from, to, route, 1.5f);
                        previous = point;
                    }
                }
                else previous = null;

                var node = Project(key.Time, key);
                if (node is { } target)
                {
                    if (previous is { } from)
                    {
                        draw.AddLine(from, target, route, 1.5f);
                        Vector2 direction = target - from;
                        if (direction.LengthSquared() > 64)
                        {
                            direction = Vector2.Normalize(direction);
                            Vector2 side = new(-direction.Y, direction.X);
                            Vector2 tip = (from + target) * .5f;
                            draw.AddTriangleFilled(tip, tip - direction * 5 + side * 3, tip - direction * 5 - side * 3, route);
                        }
                    }
                    uint marker = cut ? cutColor : route;
                    if (state.SelectedTimelineKeys.Contains("camera:" + key.Id)) draw.AddCircleFilled(target, radius + 1, marker);
                    else draw.AddCircle(target, radius, marker);
                    float distance = Vector2.DistanceSquared(mouse, target);
                    if (interactive && InBonePreview(target, origin, max) && InBonePreview(mouse, origin, max) && distance < hitRadiusSquared)
                    {
                        hoveredNodes.Add((i, distance));
                        if (pressed && key.Id != selectedKey && distance <= radius * radius) directNodePress = true;
                    }
                }
                previous = node;
            }
        }
        finally { draw.PopClipRect(); }

        bool alt = IsTrajectoryAltDown();
        bool selectionModifier = IsTrajectorySelectionModifier();
        bool shapeArmed = showCameraRouteHandles && moveCameraRouteNode &&
            IsTrajectoryShapeArmed(selectedKey == null ? null : "camera:" + selectedKey);
        bool nodeFirst = hoveredNodes.Count != 0 &&
            PreferTrajectoryNodePress(selectionModifier, alt, shapeArmed, directNodePress);
        bool gizmoOwnsPointer = cameraSelected && DrawCameraRouteGizmo(origin, size, pointerAvailable && !nodeFirst, follow);
        if (hoveredNodes.Count == 0 || gizmoOwnsPointer) return gizmoOwnsPointer;
        hoveredNodes.Sort(static (left, right) =>
        {
            int byDistance = left.Distance.CompareTo(right.Distance);
            return byDistance != 0 ? byDistance : left.Index.CompareTo(right.Index);
        });
        int current = hoveredNodes.FindIndex(hit => keys[hit.Index].Id == controller.CameraState.SelectedKeyframeId);
        int pivot = alt ? hoveredNodes.FindIndex(hit => trajectoryShapePivot == "camera:" + keys[hit.Index].Id) : -1;
        int position = TrajectoryNodeHitIndex(hoveredNodes.Count, current, pivot, selectionModifier || alt);
        int hovered = hoveredNodes[position].Index;
        float directorTime = controller.ToDirectorCameraTime(keys[hovered].Time);
        string hint = $"{UiText.T("相机关键帧", "Camera Key")} {directorTime:0.000}s";
        if (hoveredNodes.Count > 1)
            hint += $" ({position + 1}/{hoveredNodes.Count}) " + UiText.T("点击轮换", "Click to cycle");
        ImGui.SetTooltip(hint);
        ImGui.SetNextFrameWantCaptureMouse(true);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            SelectTrajectoryKey(keys, hovered, key => "camera:" + key.Id, TimelineController.CanJoinCameraTrajectoryKeys);
            state.Selection = DirectorSelectionKind.Camera;
            state.ActiveTimelineTrack = "camera";
            state.LastTimelineSelectionTrack = "camera";
            state.LastTimelineSelectionIndex = hovered;
            state.SelectedCameraKeyIndex = hovered;
            controller.SelectCameraKeyframe(hovered, preview: false);
        }
        return true;

        Vector2? Project(float time, CameraKeyframe? node = null)
        {
            Vector3 point = controller.SampleCameraRoutePosition(time, node, follow);
            if (!(-Vector3.Transform(point, view).Z > 0) ||
                !scene->WorldToScreen(point, out var screen)) return null;
            return viewport.Pos + (Vector2)screen;
        }
    }
}

