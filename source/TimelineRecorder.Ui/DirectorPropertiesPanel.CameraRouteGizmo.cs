#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private const int CameraRouteGizmoId = 0x41414143;
    private int cameraRouteEditFps = 60;
    private bool showCameraRouteHandles = true;
    private bool moveCameraRouteNode = true;
    private bool rotateCameraRouteNode = true;
    private CameraKeyframe? cameraGizmoInitial;
    private Matrix4x4 cameraGizmoStart;
    private Matrix4x4 cameraGizmoMatrix;
    private bool cameraGizmoEdited;
    private bool cameraGizmoAtCursor;
    private (List<CameraKeyframe> Keys, CameraKeyframe? Following)? cameraTrajectoryRange;

    internal bool OwnsCameraRouteDrag => cameraGizmoInitial != null;

    internal void CancelCameraRouteDrag()
    {
        if (cameraGizmoInitial == null) return;
        ImGuizmo.SetID(CameraRouteGizmoId);
        ImGuizmo.Enable(false);
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(0);
        cameraGizmoInitial = null;
        cameraGizmoEdited = false;
        cameraGizmoAtCursor = false;
        cameraTrajectoryRange = null;
    }

    private void DrawCameraRouteFrameControls()
    {
        ImGui.BeginDisabled(!controller.CanEditViewportCameraKey || controller.CameraTimeline.Keyframes.Count == 0);
        ImGui.RadioButton("30 fps##camera_route_edit", ref cameraRouteEditFps, 30);
        ImGui.SameLine();
        ImGui.RadioButton("60 fps##camera_route_edit", ref cameraRouteEditFps, 60);
        if (ImGui.SmallButton(UiText.T("上一编辑帧##camera_route", "Previous Edit Frame##camera_route")))
            Step(-1);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("下一编辑帧##camera_route", "Next Edit Frame##camera_route")))
            Step(1);
        ImGui.EndDisabled();

        void Step(int direction)
        {
            if (!controller.StepViewportCameraFrame(cameraRouteEditFps, direction)) return;
            trajectoryShapePivot = trajectoryRangeAnchor = null;
            CancelCameraRouteDrag();
            state.ClearTimelineKeySelection();
            state.ActiveTimelineTrack = "camera";
            if (controller.CameraState.SelectedKeyframeId is not { } key) return;
            state.SelectedTimelineKeys.Add("camera:" + key);
            state.SelectedCameraKeyIndex = controller.CameraTimeline.Keyframes.FindIndex(candidate => candidate.Id == key);
        }
    }

    private unsafe bool DrawCameraRouteGizmo(Vector2 origin, Vector2 size, bool pointerAvailable,
        TimelineController.CameraFollowSampleCache follow)
    {
        bool authored = false;
        var key = state.Selection == DirectorSelectionKind.Camera && !state.BoneWorkspace
            ? controller.ReadViewportCameraKey(out authored)
            : null;
        if (cameraGizmoInitial is { } dragging && cameraGizmoAtCursor && !authored && key?.Time == dragging.Time)
            key = dragging;
        bool interrupted = window.HasOpenFilePicker || ImGui.GetIO().AppFocusLost || ImGui.GetIO().WantTextInput ||
            DirectorInput.IsGameTextInputActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) ||
            ImGui.IsKeyPressed(ImGuiKey.Escape) || window.OwnsFreeCameraDrag || ImGui.IsMouseDown(ImGuiMouseButton.Right);
        if (!showCameraRouteHandles || key == null || !controller.CanEditViewportCameraKey ||
            (!moveCameraRouteNode && !rotateCameraRouteNode) ||
            interrupted || cameraGizmoInitial != null && (cameraGizmoInitial.Id != key.Id ||
                cameraGizmoInitial.Time != key.Time || !ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            CancelCameraRouteDrag();
            return false;
        }

        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null)
        {
            CancelCameraRouteDrag();
            return false;
        }
        var native = &camera->CameraBase.SceneCamera;
        var render = native->RenderCamera;
        float depth = render->FarPlane - render->NearPlane;
        if (!(depth > 0) || !float.IsFinite(depth))
        {
            CancelCameraRouteDrag();
            return false;
        }
        if (!TimelineRecorder.Game.CameraReadMath.TryReadCameraAxes(key, out _, out var up, out var back)) return false;
        var position = controller.SampleCameraRoutePosition(key.Time, authored ? key : null, follow);
        var matrix = cameraGizmoInitial != null ? cameraGizmoMatrix : Matrix4x4.CreateWorld(position, -back, up);
        var view = (Matrix4x4)native->ViewMatrix;
        view.M44 = 1;
        var projection = (Matrix4x4)render->ProjectionMatrix;
        projection.M33 = -(render->FarPlane + render->NearPlane) / depth;
        projection.M43 = -(2 * render->FarPlane * render->NearPlane) / depth;
        var viewport = ImGui.GetMainViewport();
        Vector3 anchor = cameraGizmoInitial != null ? cameraGizmoStart.Translation : position;
        if (!native->WorldToScreen(anchor, out var nativeScreen)) return false;
        Vector2 screen = viewport.Pos + (Vector2)nativeScreen;
        if (cameraGizmoInitial == null && !InBonePreview(screen, origin, origin + size)) return false;
        AlignBoneProjection(ref projection, view, anchor, screen, viewport.Pos, viewport.Size);

        var newRange = cameraGizmoInitial == null && moveCameraRouteNode && authored
            ? ReadTrajectoryRange(controller.CameraTimeline.Keyframes, item => "camera:" + item.Id, "camera:" + key.Id,
                TimelineController.CanJoinCameraTrajectoryKeys)
            : null;
        bool shape = cameraTrajectoryRange != null || newRange != null;
        bool interactive = pointerAvailable && !ImGui.IsAnyItemActive() && !IsTrajectorySelectionModifier() &&
            (!IsTrajectoryAltDown() || shape) &&
            InBonePreview(ImGui.GetMousePos(), origin, origin + size);
        var draw = ImGui.GetBackgroundDrawList(viewport);
        draw.PushClipRect(origin, origin + size, true);
        bool over;
        bool usingHandle;
        bool changed;
        var before = matrix;
        try
        {
            ImGuizmo.BeginFrame();
            ImGuizmo.SetID(CameraRouteGizmoId);
            ImGuizmo.SetRect(viewport.Pos.X, viewport.Pos.Y, viewport.Size.X, viewport.Size.Y);
            ImGuizmo.SetOrthographic(false);
            ImGuizmo.SetGizmoSizeClipSpace(.075f);
            ImGuizmo.SetDrawlist(draw);
            ImGuizmo.Enable(interactive || OwnsCameraRouteDrag);
            var operation = moveCameraRouteNode ? ImGuizmoOperation.Translate : 0;
            if (rotateCameraRouteNode && !shape) operation |= ImGuizmoOperation.Rotate;
            changed = ImGuizmo.Manipulate(ref view, ref projection, operation, ImGuizmoMode.Local, ref matrix);
            usingHandle = ImGuizmo.IsUsing();
            over = interactive && ImGuizmo.IsOver();
        }
        finally
        {
            ImGuizmo.Enable(true);
            ImGuizmo.SetID(0);
            draw.PopClipRect();
        }

        if (cameraGizmoInitial == null && interactive && usingHandle && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            cameraGizmoInitial = key;
            cameraGizmoAtCursor = !authored;
            cameraGizmoStart = before;
            cameraGizmoMatrix = before;
            if (shape)
            {
                cameraTrajectoryRange = newRange;
                trajectoryShapePivot = null;
            }
        }
        if (cameraGizmoInitial is { } initial && changed &&
            Matrix4x4.Decompose(matrix, out _, out var rotation, out var moved) &&
            Matrix4x4.Decompose(cameraGizmoStart, out _, out var originalRotation, out var original))
        {
            var delta = rotation * Quaternion.Inverse(originalRotation);
            bool changedKey = cameraTrajectoryRange is { } range
                ? controller.TryShapeViewportCamera(range.Keys, initial, moved - original, !cameraGizmoEdited, range.Following)
                : controller.TryEditViewportCameraKey(initial, moved - original, delta, !cameraGizmoEdited,
                    insertAtCursor: cameraGizmoAtCursor);
            string token = "camera:" + initial.Id;
            if (changedKey && !cameraGizmoEdited && cameraTrajectoryRange == null &&
                !state.SelectedTimelineKeys.Contains(token))
            {
                state.ClearTimelineKeySelection();
                state.SelectedTimelineKeys.Add(token);
                state.ActiveTimelineTrack = state.LastTimelineSelectionTrack = "camera";
                state.SelectedCameraKeyIndex = state.LastTimelineSelectionIndex =
                    controller.CameraTimeline.Keyframes.FindIndex(candidate => candidate.Id == initial.Id);
            }
            cameraGizmoEdited |= changedKey;
            cameraGizmoMatrix = matrix;
        }
        if (over || OwnsCameraRouteDrag) ImGui.SetNextFrameWantCaptureMouse(true);
        return over || OwnsCameraRouteDrag;
    }
}

