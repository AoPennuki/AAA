#nullable enable
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using NativeVector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private (TimelineController.LocalMirrorSelection Target, string? Viewer, bool Gaze, Vector2 Mouse, int Frame)? localMirrorPress;

    private unsafe bool DrawLocalMirrorSelection(Vector2 origin, Vector2 size, bool allowPicking)
    {
        var io = ImGui.GetIO();
        var mouse = ImGui.GetMousePos();
        int frame = ImGui.GetFrameCount();
        bool gaze = io.KeyShift;
        var viewer = controller.SelectedActorWorkspaceEntry?.Id;
        if (!allowPicking || gaze && !UiLayout.Current.ClickModelToGaze ||
            controller.IsMouseOverNativeRoomActor || window.HasOpenFilePicker || io.AppFocusLost || io.WantTextInput ||
            ImGui.IsAnyItemActive() || io.KeyAlt || io.KeyCtrl || gaze && viewer == null ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle) ||
            ImGui.IsKeyPressed(ImGuiKey.Escape) || !InBonePreview(mouse, origin, origin + size) ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
        {
            localMirrorPress = null;
            return false;
        }

        if (localMirrorPress is { } press)
        {
            if (press.Frame < frame - 1 || press.Gaze != gaze || press.Gaze && press.Viewer != viewer ||
                Vector2.DistanceSquared(press.Mouse, mouse) > io.MouseDragThreshold * io.MouseDragThreshold)
            {
                localMirrorPress = null;
                return false;
            }
            if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            {
                localMirrorPress = null;
                int index = PickLocalMirror(mouse, gaze ? viewer : null) == press.Target
                    ? controller.ResolveLocalMirrorSelection(press.Target) : -1;
                if (index >= 0 && press.Gaze)
                    controller.FollowLocalMirrorTarget(press.Target);
                else if (index >= 0)
                {
                    controller.SelectActorWorkspaceEntry(press.Target.ActorId);
                    state.Selection = DirectorSelectionKind.Actor;
                    state.SelectedActorId = press.Target.ActorId;
                    state.ActorTrackOverview = false;
                    state.LastActorSelectionIndex = index;
                }
            }
            else if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
                localMirrorPress = (press.Target, press.Viewer, press.Gaze, press.Mouse, frame);
            else
                localMirrorPress = null;
            ImGui.SetNextFrameWantCaptureMouse(true);
            return true;
        }

        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left) ||
            !controller.ActorWorkspaceEntries.Any(actor => actor.LocalMirrorSelectionOnly)) return false;
        if (PickLocalMirror(mouse, gaze ? viewer : null) is not { } hit) return false;
        localMirrorPress = (hit, viewer, gaze, mouse, frame);
        ImGui.SetNextFrameWantCaptureMouse(true);
        return true;
    }

    private unsafe TimelineController.LocalMirrorSelection? PickLocalMirror(Vector2 mouse, string? viewer)
    {
        if (SceneCamera.Addresses.ScreenPointToRay.Value == 0 || Framework.Addresses.Instance.Value == 0 ||
            BGCollisionModule.Addresses.RaycastMaterialFilter.Value == 0) return null;
        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        var framework = Framework.Instance();
        var collision = framework == null ? null : framework->BGCollisionModule;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null ||
            collision == null || collision->ShuttingDown || collision->SceneManager == null) return null;
        var scene = &camera->CameraBase.SceneCamera;
        var ray = scene->ScreenPointToRay(mouse - ImGui.GetMainViewport().Pos);
        Vector3 origin = ray.Origin, direction = ray.Direction;
        float length = direction.LengthSquared();
        if (!float.IsFinite(length) || length < .00001f ||
            !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z)) return null;
        direction = Vector3.Normalize(direction);
        ray.Direction = direction;

        TimelineController.LocalMirrorSelection? selected = null;
        float nearest = float.PositiveInfinity;
        foreach (var actor in controller.ActorWorkspaceEntries)
        {
            if (!actor.LocalMirrorSelectionOnly || TimelineController.LocalMirrorSelection.Read(actor) is not { } target ||
                !TryHitModel(actor, ray, out float distance) || distance >= nearest) continue;
            selected = actor.Id == viewer ? null : target;
            nearest = distance;
        }
        if (selected == null) return null;

        foreach (var actor in controller.ActorWorkspaceEntries)
            if (!actor.LocalMirrorSelectionOnly &&
                TryHitModel(actor, ray, out float distance) && distance < nearest)
                return null;
        float occlusionDistance = nearest - .01f;
        return occlusionDistance > 0 && BGCollisionModule.RaycastMaterialFilter(origin, direction, out _, occlusionDistance)
            ? null : selected;
    }

    private unsafe bool TryHitModel(TimelineActorEntity actor, Ray ray, out float distance)
    {
        distance = 0;
        if (!controller.TryReadModelBounds(actor, out var address, out _, out _, out _)) return false;
        var native = (GameObject*)address;
        var draw = native->DrawObject;
        if (draw == null || draw->LoadState != 3 || native->VirtualTable == null || native->VirtualTable->IntersectsRay == null)
            return false;
        NativeVector3 point = default;
        bool modelChecked = false;
        if (!native->IntersectsRay(&ray, &point, &modelChecked) || !modelChecked) return false;
        distance = Vector3.Dot((Vector3)point - (Vector3)ray.Origin, ray.Direction);
        return float.IsFinite(distance) && distance > 0;
    }
}
