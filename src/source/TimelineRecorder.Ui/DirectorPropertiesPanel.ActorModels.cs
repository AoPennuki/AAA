#nullable enable
using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private (string Viewer, string Target, Vector2 Mouse, int Frame)? gazePress;

    internal unsafe bool DrawActorModels(Vector2 origin, Vector2 size, bool allowPicking)
    {
        if (DrawLocalMirrorSelection(origin, size, allowPicking))
        {
            gazePress = null;
            return true;
        }
        var source = controller.SelectedActorWorkspaceEntry;
        var mouse = ImGui.GetMousePos();
        var frame = ImGui.GetFrameCount();
        var io = ImGui.GetIO();
        bool picking = allowPicking && source != null && UiLayout.Current.ClickModelToGaze && !controller.IsMouseOverNativeRoomActor &&
            !window.HasOpenFilePicker &&
            !io.AppFocusLost && !io.WantTextInput && !ImGui.IsAnyItemActive() &&
            !io.KeyAlt && !io.KeyCtrl && !io.KeyShift && !ImGui.IsMouseDown(ImGuiMouseButton.Right) &&
            !ImGui.IsMouseDown(ImGuiMouseButton.Middle) && !ImGui.IsKeyPressed(ImGuiKey.Escape) &&
            InBonePreview(mouse, origin, origin + size) &&
            !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        if (gazePress is { } previous && (!picking || previous.Viewer != source?.Id ||
            previous.Frame < frame - 1 || Vector2.DistanceSquared(previous.Mouse, mouse) >
            io.MouseDragThreshold * io.MouseDragThreshold)) gazePress = null;
        bool pick = picking && (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || gazePress.HasValue);
        if (!pick) return false;

        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null) { gazePress = null; return false; }
        var scene = &camera->CameraBase.SceneCamera;
        var view = (Matrix4x4)scene->ViewMatrix;
        var viewport = ImGui.GetMainViewport();
        var nativeHit = controller.MouseOverModel;
        string? candidate = null;
        float nearest = float.PositiveInfinity;
        foreach (var actor in controller.ActorWorkspaceEntries)
        {
            if (actor == source || !controller.OwnsMirrorVirtualActor(actor) || controller.OwnsNativeRoomEntity(actor.Binding) ||
                !controller.TryReadModelBounds(actor, out var address, out var foot, out var height, out var radius)) continue;
            if (address == nativeHit)
            {
                candidate = actor.Id;
                break;
            }
            float depth = -Vector3.Transform(foot, view).Z;
            if (!(depth > 0) || !scene->WorldToScreen(foot + Vector3.UnitY * height, out var nativeTop)) continue;
            Vector2 top = viewport.Pos + (Vector2)nativeTop;
            if (depth >= nearest || !scene->WorldToScreen(foot, out var nativeFoot)) continue;
            var bottom = viewport.Pos + (Vector2)nativeFoot;
            if (!HitsProjectedModel(top, bottom, radius, height, mouse)) continue;
            candidate = actor.Id;
            nearest = depth;
        }
        if (pick && candidate != null && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            gazePress = (source!.Id, candidate, mouse, frame);
        if (gazePress is not { } press) return false;
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            gazePress = null;
            // The world's hover target may change between press and release. The
            // captured model remains the click target unless the press was dragged.
            controller.FollowGeneratedModel(press.Viewer, press.Target);
        }
        else if (ImGui.IsMouseDown(ImGuiMouseButton.Left)) gazePress = (press.Viewer, press.Target, press.Mouse, frame);
        else { gazePress = null; return false; }
        return true;
    }

    // Some client-created actors have no native mouseover target. Use the projected body only on that path.
    internal static bool HitsProjectedModel(Vector2 top, Vector2 bottom, float radius, float height, Vector2 mouse)
    {
        var axis = bottom - top;
        float length = axis.LengthSquared();
        if (!(height > 0 && length >= 1)) return false;
        float t = Vector2.Dot(mouse - top, axis) / length;
        if (t < 0 || t > 1) return false;
        float width = MathF.Max(3, MathF.Sqrt(length) * Math.Clamp(radius / height, .12f, .4f));
        return Vector2.DistanceSquared(mouse, top + t * axis) <= width * width;
    }
}
