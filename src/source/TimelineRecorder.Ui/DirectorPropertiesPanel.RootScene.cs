#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using TimelineRecorder.Timeline;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private bool showRootAxes = true;
    private bool showSceneAxes = true;
    private bool showRootPath;
    private int rootEditFps = 60;
    private bool moveRootSceneHandles;
    private bool rotateRootSceneHandles;
    private bool moveObjectHandles = true;
    private bool rotateObjectHandles = true;
    private string? rootOffsetDragActor;
    private RootSceneDrag? rootSceneDrag;
    private sealed record TransformGizmoDrag(string Target, bool Scene, float Time, Matrix4x4 Request,
        Matrix4x4 Accepted, Vector3 Start, string? KeyId = null, bool Edited = false,
        (List<ActorRootKeyframe> Keys, ActorRootKeyframe? Following)? Range = null, string? FurnitureGroup = null, string? Part = null,
        HashSet<string>? SceneKeys = null);
    private TransformGizmoDrag? transformGizmoDrag;

    internal delegate bool ViewportProjector(Vector3 world, out Vector2 screen);

    private sealed class RootSceneDrag
    {
        internal required string Target { get; init; }
        internal required bool Scene { get; init; }
        internal required Vector2 Mouse { get; init; }
        internal required Vector3 Position { get; init; }
        internal required Quaternion Rotation { get; init; }
        internal required Vector3 Axis { get; init; }
        internal required Vector2 ScreenAxis { get; init; }
        internal required Vector3 SecondAxis { get; init; }
        internal required Vector2 SecondScreenAxis { get; init; }
        internal required float ScreenDeterminant { get; init; }
        internal float Time { get; init; }
        internal string? KeyId { get; set; }
        internal bool Edited { get; set; }
        internal Vector2? AcceptedMouse { get; set; }
        internal HashSet<string>? SceneKeys { get; init; }
        internal Vector3 AcceptedSceneDelta { get; set; }
    }

    internal bool OwnsRootSceneDrag => rootSceneDrag != null || transformGizmoDrag != null;

    internal void CancelRootSceneDrag()
    {
        rootSceneDrag = null;
        if (transformGizmoDrag == null) return;
        transformGizmoDrag = null;
        ImGuizmo.Enable(false);
    }

    private void SelectRootSceneTimelineKey(string role, string id)
    {
        state.ClearTimelineKeySelection();
        state.SelectedTimelineKeys.Add(TimelineKeyReference.Actor(role, "root", id));
        state.SelectedActorRootKeyIndex = controller.ActorTimeline.Keyframes.FindIndex(key => key.Id == id);
        state.ActiveTimelineTrack = "root";
    }

    internal static bool MayStartRootSceneDrag(bool leftPressed, bool rightHeld, bool cameraOwnsPointer, bool eligibleHit) =>
        leftPressed && !rightHeld && !cameraOwnsPointer && eligibleHit;

    internal static bool KeepRootSceneDrag(bool leftHeld, bool interrupted, bool targetMatches) =>
        leftHeld && !interrupted && targetMatches;

    private void BeginViewportPositionDrag(string target, bool scene, float time, string? keyId, Vector3 position,
        Quaternion rotation, Matrix4x4 view, Vector2 mouse, ViewportProjector project)
    {
        if (!Matrix4x4.Invert(view, out var cameraToWorld)) return;
        var right = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, cameraToWorld));
        var up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, cameraToWorld));
        if (!project(position, out var center) || !project(position + right, out var rightPoint) ||
            !project(position + up, out var upPoint)) return;
        var screenRight = rightPoint - center;
        var screenUp = upPoint - center;
        float determinant = screenRight.X * screenUp.Y - screenRight.Y * screenUp.X;
        if (!float.IsFinite(determinant) || MathF.Abs(determinant) <= 1e-5f) return;
        rootSceneDrag = new RootSceneDrag
        {
            Target = target, Scene = scene, Time = time, KeyId = keyId,
            Mouse = mouse, Position = position, Rotation = rotation,
            Axis = right, ScreenAxis = screenRight, SecondAxis = up, SecondScreenAxis = screenUp,
            ScreenDeterminant = determinant,
            SceneKeys = scene ? GetBoxedSceneTransformKeys(target, keyId) : null
        };
    }

    internal void UpdateViewportPositionDrag(Vector2 mouse)
    {
        if (rootSceneDrag is not { } drag || drag.AcceptedMouse == mouse) return;
        if (drag.Scene && (drag.Time != controller.DirectorCurrentTime || !controller.CanEditViewportSceneObject(drag.Target)))
        {
            CancelRootSceneDrag();
            return;
        }
        var delta = mouse - drag.Mouse;
        if (!drag.Edited && delta.LengthSquared() < 4f) return;
        // Invert the two projected basis vectors together so an oblique view
        // cannot mix independent mouse directions.
        float alongFirst = (delta.X * drag.SecondScreenAxis.Y - delta.Y * drag.SecondScreenAxis.X) / drag.ScreenDeterminant;
        float alongSecond = (drag.ScreenAxis.X * delta.Y - drag.ScreenAxis.Y * delta.X) / drag.ScreenDeterminant;
        var position = drag.Position + drag.Axis * alongFirst + drag.SecondAxis * alongSecond;
        if (!drag.Edited && position == drag.Position) return;
        string? key = drag.KeyId;
        var sceneDelta = position - drag.Position;
        bool accepted = drag.SceneKeys is { } sceneKeys
            ? controller.OffsetSceneObjectTracks(drag.Target, sceneKeys, sceneDelta - drag.AcceptedSceneDelta, beginEdit: !drag.Edited)
            : drag.Scene ? controller.TryEditViewportSceneObject(drag.Target, position, drag.Rotation, !drag.Edited)
                : controller.TryEditViewportRoot(drag.Time, key, position, drag.Rotation, !drag.Edited, out key);
        if (!accepted) return;
        if (!drag.Scene && key != null && (!drag.Edited || drag.KeyId != key))
            SelectRootSceneTimelineKey(drag.Target, key);
        drag.KeyId = key;
        drag.Edited = true;
        drag.AcceptedMouse = mouse;
        drag.AcceptedSceneDelta = sceneDelta;
    }

    private HashSet<string>? GetBoxedSceneTransformKeys(string entryId, string? keyId)
    {
        if (keyId == null || state.SelectedTimelineKeys.Count < 2 ||
            !state.SelectedTimelineKeys.Contains(TimelineController.SceneKeyToken(entryId, "scene-transform", keyId)))
            return null;
        var selected = state.SelectedTimelineKeys.Where(key => key.StartsWith("scene-transform:", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        return selected.Count > 1 ? selected : null;
    }

    internal bool PressSceneTrajectoryNode(SceneObjectEntry entry, SceneObjectFrame key, bool armDrag,
        Matrix4x4 view, Vector2 mouse, ViewportProjector project)
    {
        if (!SelectSceneTrajectoryNode(entry, key)) return false;
        if (armDrag && controller.CanEditViewportSceneObject(entry.Id))
            BeginViewportPositionDrag(entry.Id, true, key.Time, key.Id, key.Value.Position, key.Value.Rotation, view, mouse, project);
        return true;
    }

    private void StepRootFrame(int direction)
    {
        if (!controller.StepViewportRootFrame(rootEditFps, direction)) return;
        CancelRootSceneDrag();
        trajectoryShapePivot = trajectoryRangeAnchor = null;
        if (controller.ActorState.SelectedKeyframeId is { } key && controller.SelectedActorWorkspaceEntry is { } actor)
        {
            SelectRootSceneTimelineKey(actor.Id, key);
            return;
        }
        state.ClearTimelineKeySelection();
        state.ActiveTimelineTrack = "root";
    }

    private void DrawRootSceneHandleMode(bool sceneObject = false)
    {
        ref bool move = ref (sceneObject ? ref moveObjectHandles : ref moveRootSceneHandles);
        ref bool rotate = ref (sceneObject ? ref rotateObjectHandles : ref rotateRootSceneHandles);
        ImGui.Checkbox(UiText.T("移动", "Move") + "##root_scene_move", ref move);
        ImGui.SameLine();
        ImGui.Checkbox(UiText.T("旋转", "Rotate") + "##root_scene_rotate", ref rotate);
    }

    private void DrawRootSceneOptions()
    {
        ImGui.Checkbox(UiText.T("视口变换套件", "Viewport Transform Handles"), ref showRootAxes);
        if (showRootAxes) DrawRootSceneHandleMode();
        ImGui.Checkbox(UiText.T("显示角色根轨迹", "Show Actor Root Paths"), ref showRootPath);
        ImGui.BeginDisabled(!controller.CanEditViewportRoot || controller.ActorTimeline.Keyframes.Count == 0);
        ImGui.RadioButton("30 fps##root_edit", ref rootEditFps, 30);
        ImGui.SameLine();
        ImGui.RadioButton("60 fps##root_edit", ref rootEditFps, 60);
        if (ImGui.SmallButton(UiText.T("上一编辑帧", "Previous Edit Frame"))) StepRootFrame(-1);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("下一编辑帧", "Next Edit Frame"))) StepRootFrame(1);
        ImGui.EndDisabled();
        var timeline = controller.ActorTimeline;
        DrawActorPathOptions(timeline);
        if (showRootPath && controller.SelectedActorWorkspaceEntry is { } actor)
            DrawTrajectoryCurveTool(timeline.Keyframes, key => TimelineKeyReference.Actor(actor.Id, "root", key.Id), controller.CanEditViewportRoot,
                controller.SetViewportRootCurve, controller.ResampleViewportRoot);
        DrawRootPositionCurves(timeline);
        var offset = timeline.AuthoredPositionOffset;
        string? actorId = controller.SelectedActorWorkspaceEntry?.Id;
        ImGui.BeginDisabled(!controller.CanEditViewportRoot);
        if (ImGui.DragFloat3(UiText.T("整轨世界偏移", "Root Track World Offset"), ref offset, .01f, 0f, 0f, "%.3f") &&
            controller.SetRootPathShape(offset, beginEdit: rootOffsetDragActor != actorId))
            rootOffsetDragActor = actorId;
        if (!ImGui.IsItemActive()) rootOffsetDragActor = null;
        ImGui.EndDisabled();
        int index = timeline.Keyframes.FindIndex(key => key.Id == controller.ActorState.SelectedKeyframeId);
        if (index <= 0) return;
        if (timeline.Keyframes[index].Interpolation == KeyframeInterpolationMode.Cut)
        {
            ImGui.TextDisabled(UiText.T("选中的根位移键为硬切换断点",
                "Selected Root Key Is a Hard Cut"));
            if (ImGui.SmallButton(UiText.T("连接断点（平滑）",
                    "Connect Root Key Smoothly")))
                controller.ConnectRootCutKey(timeline.Keyframes[index].Id);
            return;
        }
        var key = timeline.Keyframes[index];
        var bend = key.IncomingBend;
        if (ImGui.InputFloat2(UiText.T("入段侧向 / 高度", "Incoming Bend Side / Height"), ref bend, 0f, 0f, "%.3f", ImGuiInputTextFlags.EnterReturnsTrue))
            controller.SetRootPathShape(timeline.AuthoredPositionOffset, key.Id, bend);
    }

    internal unsafe bool DrawRootSceneOverlay(Vector2 clipOrigin, Vector2 clipSize, bool boneOwnsPointer)
    {
        bool actorSelected = state.Selection == DirectorSelectionKind.Actor && !state.BoneWorkspace &&
            controller.SelectedActorWorkspaceEntry != null;
        bool drawPath = !state.BoneWorkspace && showRootPath && (actorSelected || showAllActorPaths) &&
            !controller.IsActorRecording && !controller.IsActorWorkspaceRecording;
        bool drawRootAxes = actorSelected && !state.BoneWorkspace && !(boneOverlayFrame == ImGui.GetFrameCount() && editorBone.HasValue) && showRootAxes;
        bool drawSceneAxes = state.IsSceneSelection && showSceneAxes;
        bool drawObjectPaths = !state.BoneWorkspace && showScenePaths && (state.IsSceneSelection || showAllScenePaths);
        string? selectedPart = controller.SelectedScenePart?.Id;
        string? furnitureGroup = state.EditFurnitureGroup && selectedPart == null ? controller.SelectedSceneObject?.FurnitureGroupId : null;
        bool interrupted = window.HasOpenFilePicker || ImGui.GetIO().AppFocusLost || ImGui.GetIO().WantTextInput || DirectorInput.IsGameTextInputActive() ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) ||
            ImGui.IsKeyPressed(ImGuiKey.Escape);
        if (rootSceneDrag is { } active &&
            (interrupted || !ImGui.IsMouseDown(ImGuiMouseButton.Left) || window.OwnsFreeCameraDrag ||
             (active.Scene ? !drawSceneAxes || furnitureGroup != null || !controller.CanEditViewportSceneObject(active.Target) ||
                active.Time != controller.DirectorCurrentTime :
                !actorSelected || state.BoneWorkspace || !controller.CanEditViewportRoot ||
                active.Target != controller.SelectedActorWorkspaceEntry?.Id)))
            CancelRootSceneDrag();
        if (transformGizmoDrag is { } transform)
        {
            bool matches = transform.Scene
                ? drawSceneAxes && transform.Target == controller.SelectedSceneObjectId &&
                    transform.Time == controller.DirectorCurrentTime && transform.FurnitureGroup == furnitureGroup && transform.Part == selectedPart &&
                    (furnitureGroup == null ? controller.CanEditViewportSceneObject(transform.Target) :
                        controller.CanEditViewportFurnitureGroup(furnitureGroup))
                : drawRootAxes && transform.Target == controller.SelectedActorWorkspaceEntry?.Id && controller.CanEditViewportRoot;
            if (!KeepRootSceneDrag(ImGui.IsMouseDown(ImGuiMouseButton.Left), interrupted || window.OwnsFreeCameraDrag, matches))
                CancelRootSceneDrag();
        }
        if (!drawPath && !drawObjectPaths && !drawRootAxes && !drawSceneAxes) return false;

        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null)
        {
            CancelRootSceneDrag();
            return false;
        }
        var scene = &camera->CameraBase.SceneCamera;
        var viewport = ImGui.GetMainViewport();
        Vector2 viewportOrigin = viewport.Pos;
        var view = (Matrix4x4)scene->ViewMatrix;

        bool Project(Vector3 world, out Vector2 screen)
        {
            screen = default;
            if (!(Vector3.Transform(world, view).Z < 0) || !scene->WorldToScreen(world, out var native)) return false;
            screen = viewportOrigin + (Vector2)native;
            return float.IsFinite(screen.X) && float.IsFinite(screen.Y);
        }

        var draw = ImGui.GetBackgroundDrawList(viewport);
        void Line(Vector3 a, Vector3 b, uint color, float width)
        {
            if (Project(a, out var first) && Project(b, out var second)) draw.AddLine(first, second, color, width);
        }

        Vector2 mouse = ImGui.GetMousePos();
        // The studio is a transparent full-screen ImGui host. Global
        // hovered-window and game UI collision-node checks made world handles
        // impossible to pick even when the cursor was on the visible square.
        bool hitAllowed = !boneOwnsPointer && !interrupted && !state.BoneWorkspace && !OwnsRootSceneDrag &&
            !window.OwnsFreeCameraDrag && !ImGui.IsMouseDown(ImGuiMouseButton.Right) &&
            InBonePreview(mouse, clipOrigin, clipOrigin + clipSize) && !ImGui.IsAnyItemActive();
        bool pressed = MayStartRootSceneDrag(ImGui.IsMouseClicked(ImGuiMouseButton.Left),
            ImGui.IsMouseDown(ImGuiMouseButton.Right), window.OwnsFreeCameraDrag, hitAllowed);

        UpdateViewportPositionDrag(mouse);

        bool Axes(string target, bool sceneObject, Vector3 pivot, Quaternion rotation, float time, string? selectedKeyId = null,
            string? group = null, string? part = null)
        {
            Vector3 projectionAnchor = transformGizmoDrag?.Start ?? pivot;
            if (!ActorRootKeyframe.IsValidRotation(rotation) || !Project(projectionAnchor, out var screen)) return false;
            if (boneOwnsPointer || rootSceneDrag != null) return false;
            ImGuizmoOperation operation = (ImGuizmoOperation)0;
            if (sceneObject ? moveObjectHandles : moveRootSceneHandles) operation |= ImGuizmoOperation.Translate;
            var newRange = transformGizmoDrag == null && !sceneObject && selectedKeyId != null && moveRootSceneHandles
                ? ReadTrajectoryRange(controller.ActorTimeline.Keyframes, item => TimelineKeyReference.Actor(target, "root", item.Id),
                    TimelineKeyReference.Actor(target, "root", selectedKeyId), TimelineController.CanJoinRootTrajectoryKeys)
                : null;
            bool shape = transformGizmoDrag?.Range != null || newRange != null;
            var sceneKeys = transformGizmoDrag?.SceneKeys;
            if (transformGizmoDrag == null && sceneObject && moveObjectHandles && group == null && part == null)
                sceneKeys = GetBoxedSceneTransformKeys(target, controller.SelectedSceneTransformKeyId);
            if ((sceneObject ? rotateObjectHandles : rotateRootSceneHandles) && !shape && sceneKeys == null)
                operation |= ImGuizmoOperation.Rotate;
            if (operation == (ImGuizmoOperation)0) return false;

            var render = scene->RenderCamera;
            var gizmoView = view;
            gizmoView.M44 = 1;
            var projection = (Matrix4x4)render->ProjectionMatrix;
            float depthRange = render->FarPlane - render->NearPlane;
            if (!float.IsFinite(depthRange) || depthRange <= 0) return false;
            projection.M33 = -(render->FarPlane + render->NearPlane) / depthRange;
            projection.M43 = -(2 * render->FarPlane * render->NearPlane) / depthRange;
            AlignBoneProjection(ref projection, gizmoView, projectionAnchor, screen, viewport.Pos, viewport.Size);

            var live = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) * Matrix4x4.CreateTranslation(pivot);
            var matrix = transformGizmoDrag?.Request ?? live;
            bool interactive = transformGizmoDrag != null || hitAllowed &&
                !IsTrajectorySelectionModifier() && (sceneObject || !IsTrajectoryAltDown() || shape) &&
                (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || pressed);
            bool changed = ManipulateViewportGizmo(0x41414152, draw, viewport, ref gizmoView, ref projection,
                operation, ImGuizmoMode.Local, interactive, ref matrix);

            if (transformGizmoDrag == null && pressed && ImGuizmo.IsUsing())
            {
                if (shape) trajectoryShapePivot = null;
                transformGizmoDrag = new(target, sceneObject, time, live, live, pivot, selectedKeyId, Range: newRange,
                    FurnitureGroup: group, Part: part, SceneKeys: sceneKeys);
            }
            if (transformGizmoDrag is not { } drag) return interactive && ImGuizmo.IsOver();
            if (changed) drag = drag with { Request = matrix };
            if (drag.Request != drag.Accepted &&
                Matrix4x4.Decompose(drag.Request, out _, out Quaternion requestedRotation, out Vector3 requestedPosition))
            {
                string? key = drag.KeyId;
                bool accepted = drag.FurnitureGroup is { } groupId
                    ? controller.TryEditViewportFurnitureGroup(groupId, requestedPosition, requestedRotation, drag.Accepted, !drag.Edited)
                    : drag.Part is { } partId ? controller.TryEditViewportScenePart(target, partId, requestedPosition, requestedRotation, !drag.Edited)
                    : drag.SceneKeys is { } selectedSceneKeys
                        ? controller.OffsetSceneObjectTracks(target, selectedSceneKeys, requestedPosition - drag.Accepted.Translation, beginEdit: !drag.Edited)
                    : sceneObject ? controller.TryEditViewportSceneObject(target, requestedPosition, requestedRotation, !drag.Edited)
                    : drag.Range is { } range && key != null
                        ? controller.TryShapeViewportRoot(range.Keys, key, requestedPosition - drag.Start, !drag.Edited, range.Following)
                        : controller.TryEditViewportRoot(drag.Time, key, requestedPosition, requestedRotation, !drag.Edited, out key);
                if (accepted)
                {
                    if (!sceneObject && key != null && !drag.Edited && drag.Range == null) SelectRootSceneTimelineKey(target, key);
                    drag = drag with { Accepted = drag.Request, KeyId = key, Edited = true };
                }
            }
            transformGizmoDrag = drag;
            return true;
        }

        draw.PushClipRect(clipOrigin, clipOrigin + clipSize, true);
        try
        {
            var timeline = controller.ActorTimeline;
            var keys = timeline.Keyframes;
            bool transformDrawn = false;
            bool DrawTransform()
            {
                if (transformDrawn) return false;
                transformDrawn = true;
                if (drawRootAxes && controller.CanEditViewportRoot &&
                    controller.SelectedActorWorkspaceEntry is { } actor)
                {
                    string? selectedId = controller.ActorState.SelectedKeyframeId;
                    var selected = drawPath && selectedId != null ? keys.Find(key => key.Id == selectedId) : null;
                    if (selected != null && !TimelineRecorder.Recording.TimelineController.IsPlaybackHold(selected.Id))
                        return Axes(actor.Id, false, selected.Position + timeline.AuthoredPositionOffset,
                            selected.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, selected.Rotation),
                            selected.Time, selected.Id);
                    if (controller.TryReadViewportRoot(out var root))
                        return Axes(actor.Id, false, root.Position,
                            root.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, root.Rotation), controller.ViewportRootTime);
                }
                if (drawSceneAxes && controller.SelectedSceneObject is { } sceneEntry)
                {
                    if (selectedPart != null)
                        return controller.TryGetViewportScenePart(sceneEntry.Id, selectedPart, out var placement) &&
                            Axes(sceneEntry.Id, true, placement.World.Position, placement.World.Rotation, controller.DirectorCurrentTime, part: selectedPart);
                    if (furnitureGroup != null && controller.CanEditViewportFurnitureGroup(furnitureGroup))
                        return Axes(sceneEntry.Id, true, controller.FurnitureGroupCenter(furnitureGroup), Quaternion.Identity,
                            controller.DirectorCurrentTime, group: furnitureGroup);
                    if (furnitureGroup != null || !controller.CanEditViewportSceneObject(sceneEntry.Id)) return false;
                    string? selectedKeyId = controller.SelectedSceneTransformKeyId;
                    if (selectedKeyId != null && sceneEntry.Keys.Find(key => key.Id == selectedKeyId) is { } sceneKey)
                        return Axes(sceneEntry.Id, true, sceneKey.Value.Position, sceneKey.Value.Rotation, sceneKey.Time);
                    if (controller.TryReadViewportSceneObject(out var item))
                        return Axes(sceneEntry.Id, true, item.Value.Position, item.Value.Rotation, controller.DirectorCurrentTime);
                }
                return false;
            }
            float markerRadius = 4f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            float hitRadius = 9f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            Vector2? hovered = null;
            bool sceneNodeHovered = false;
            bool selectionModifier = IsTrajectorySelectionModifier();

            Vector2? DrawNode(Vector3 world, uint color, bool selected)
            {
                if (!Project(world, out var point)) return null;
                Vector2 half = new(selected ? markerRadius * 1.3f : markerRadius);
                draw.AddRectFilled(point - half, point + half, selected ? 0xffffffff : color, 2f);
                return point;
            }

            void Highlight()
            {
                if (hovered is not { } hit) return;
                Vector2 border = new(hitRadius);
                draw.AddRect(hit - border, hit + border, 0xffffffff, 2f, ImDrawFlags.None, 2f);
            }

            static uint Packed(Vector3 color) => ImGui.GetColorU32(new Vector4(color, 1f));
            static int Step(int count, int budget) => Math.Max(1, (count - 1) / budget + 1);

            if (drawObjectPaths)
            {
                List<(SceneObjectEntry Entry, SceneObjectFrame Key, Vector2 Point, float Distance)>? hits = null;
                int budget = Math.Max(16, 2048 / Math.Max(1, controller.SceneObjects.Count));
                string? selectedObjectId = controller.SelectedSceneObjectId;
                string? selectedObjectKeyId = controller.SelectedSceneTransformKeyId;
                foreach (var entry in controller.SceneObjects)
                {
                    if (entry.Kind == SceneObjectKind.ActorVfx || entry.Keys.Count == 0 ||
                        !showAllScenePaths && entry.Id != controller.SelectedSceneObjectId) continue;
                    uint color = Packed(ObjectPathColor(entry));
                    int stride = Step(entry.Keys.Count, budget);
                    var cache = scenePathSegments.GetValue(entry.Keys, static _ => new());
                    foreach (var (start, end) in cache.Read(entry.Keys, stride, static key => key.Interpolation == KeyframeInterpolationMode.Cut))
                        Line(entry.Keys[start].Value.Position, entry.Keys[end].Value.Position, color, 2f);
                    bool selectedDrawn = false;
                    bool canSelect = hitAllowed && !entry.DisabledTracks.Contains("scene-transform");
                    void DrawKey(SceneObjectFrame key)
                    {
                        bool selected = entry.Id == selectedObjectId && key.Id == selectedObjectKeyId;
                        selectedDrawn |= selected;
                        if (DrawNode(key.Value.Position, color, selected) is not { } point || !canSelect ||
                            !InBonePreview(point, clipOrigin, clipOrigin + clipSize)) return;
                        float distance = Vector2.DistanceSquared(point, mouse);
                        if (distance < hitRadius * hitRadius) (hits ??= []).Add((entry, key, point, distance));
                    }
                    foreach (int index in cache.Nodes) DrawKey(entry.Keys[index]);
                    if (!selectedDrawn && entry.Id == selectedObjectId && selectedObjectKeyId != null &&
                        entry.Keys.Find(key => key.Id == selectedObjectKeyId) is { } selectedKey)
                        DrawKey(selectedKey);
                }
                if (hits != null)
                {
                    var ordered = hits.OrderBy(hit => hit.Distance).ToArray();
                    int current = Array.FindIndex(ordered, hit => hit.Entry.Id == selectedObjectId && hit.Key.Id == selectedObjectKeyId);
                    int index = TrajectoryNodeHitIndex(ordered.Length, current, pivot: -1, extend: false);
                    var hit = ordered[index];
                    bool directNode = pressed && hit.Distance <= markerRadius * markerRadius && index != current;
                    sceneNodeHovered = true;
                    if (directNode || selectionModifier || !DrawTransform())
                    {
                        hovered = hit.Point;
                        string hint = $"{hit.Entry.Name} · {hit.Key.Time:0.000}s";
                        if (ordered.Length > 1)
                            hint += $" ({index + 1}/{ordered.Length}) " + UiText.T("点击轮换", "Click to cycle");
                        ImGui.SetTooltip(hint);
                        ImGui.SetNextFrameWantCaptureMouse(true);
                        Highlight();
                        if (pressed && !OwnsRootSceneDrag && PressSceneTrajectoryNode(hit.Entry, hit.Key,
                            drawSceneAxes && moveObjectHandles && !selectionModifier &&
                            (!state.EditFurnitureGroup || hit.Entry.FurnitureGroupId == null), view, mouse, Project)) return true;
                    }
                }
            }
            bool Finish(bool occupied)
            {
                bool eligible = drawSceneAxes && !interrupted && !boneOwnsPointer && !selectionModifier &&
                    !ImGui.IsMouseDown(ImGuiMouseButton.Right) && InBonePreview(mouse, clipOrigin, clipOrigin + clipSize);
                PickAssemblyPart(scene, viewportOrigin, mouse, pressed, eligible, occupied);
                return occupied;
            }
            if (!drawPath) return Finish(DrawTransform() || OwnsRootSceneDrag || sceneNodeHovered);

            var selectedOwner = controller.SelectedActorWorkspaceEntry;
            List<(TimelineActorEntity Actor, ActorRootKeyframe Key, Vector2 Point, float Distance)>? rootHits = null;
            int rootBudget = showAllActorPaths ? Math.Max(16, 4096 / Math.Max(1, controller.ActorWorkspaceEntries.Count)) : 4096;
            foreach (var actor in controller.ActorWorkspaceEntries)
            {
                bool selectedActor = actor.Id == selectedOwner?.Id;
                if (!selectedActor && !showAllActorPaths) continue;
                var route = selectedActor ? timeline : actor.RootTimeline;
                var routeKeys = route.Keyframes;
                if (routeKeys.Count == 0) continue;

                var offset = route.AuthoredPositionOffset;
                uint color = Packed(ActorPathColor(actor, route));
                int stride = Step(routeKeys.Count, rootBudget);
                bool canSelect = hitAllowed && !sceneNodeHovered && controller.CanSelectViewportRootKey(actor);
                var cache = rootPathSegments.GetValue(routeKeys, static _ => new());
                foreach (var (start, end) in cache.Read(routeKeys, stride, static key => key.Interpolation == KeyframeInterpolationMode.Cut))
                {
                    var a = routeKeys[start];
                    var b = routeKeys[end];
                    if (selectedActor && (offset != Vector3.Zero || b.IncomingBend != Vector2.Zero))
                        Line(a.Position, b.Position, 0x90ffffff, 1f);
                    if (end == start + 1 && (b.IncomingBend != Vector2.Zero || b.Interpolation == KeyframeInterpolationMode.Curve))
                    {
                        Vector3 previous = a.Position + offset;
                        for (int step = 1; step <= 8; step++)
                        {
                            var point = TimelineMath.RootRouteIntervalPosition(routeKeys, end, step / 8f) + offset;
                            Line(previous, point, color, 2f);
                            previous = point;
                        }
                    }
                    else Line(a.Position + offset, b.Position + offset, color, 2f);
                }
                string? selectedId = selectedActor ? controller.ActorState.SelectedKeyframeId : null;
                bool selectedDrawn = false;
                void DrawKey(ActorRootKeyframe key)
                {
                    if (TimelineController.IsPlaybackHold(key.Id)) return;
                    bool selected = state.SelectedTimelineKeys.Contains(TimelineKeyReference.Actor(actor.Id, "root", key.Id)) ||
                        key.Id == selectedId;
                    selectedDrawn |= key.Id == selectedId;
                    if (DrawNode(key.Position + offset, color, selected) is not { } point || !canSelect ||
                        !InBonePreview(point, clipOrigin, clipOrigin + clipSize)) return;
                    float distance = Vector2.DistanceSquared(point, mouse);
                    if (distance < hitRadius * hitRadius) (rootHits ??= []).Add((actor, key, point, distance));
                }
                foreach (int index in cache.Nodes) DrawKey(routeKeys[index]);
                if (!selectedDrawn && selectedId != null && routeKeys.Find(key => key.Id == selectedId) is { } selectedKey)
                    DrawKey(selectedKey);
            }
            var selectedRoot = controller.ActorState.SelectedKeyframeId;
            bool alt = IsTrajectoryAltDown();
            TimelineActorEntity? hoveredOwner = null;
            ActorRootKeyframe? hoveredKey = null;
            if (rootHits != null)
            {
                var orderedHits = rootHits.OrderBy(item => item.Distance).ToArray();
                int current = Array.FindIndex(orderedHits, item => item.Actor.Id == selectedOwner?.Id && item.Key.Id == selectedRoot);
                int pivotIndex = alt ? Array.FindIndex(orderedHits, item =>
                    IsTrajectoryShapeArmed(TimelineKeyReference.Actor(item.Actor.Id, "root", item.Key.Id))) : -1;
                int hitIndex = TrajectoryNodeHitIndex(orderedHits.Length, current, pivotIndex, selectionModifier || alt);
                var hit = orderedHits[hitIndex];
                hoveredOwner = hit.Actor;
                hoveredKey = hit.Key;
                hovered = hit.Point;
                string hint = $"{hit.Actor.DisplayName} · {controller.ToDirectorActorRootTime(hit.Key.Time):0.000}s";
                if (orderedHits.Length > 1)
                    hint += $" ({hitIndex + 1}/{orderedHits.Length}) " + UiText.T("点击轮换", "Click to cycle");
                ImGui.SetTooltip(hint);
                ImGui.SetNextFrameWantCaptureMouse(true);
                Highlight();
            }

            float playheadTime = controller.ViewportRootTime;
            var playhead = actorSelected && keys.Count != 0 ? TimelineMath.Sample(timeline, playheadTime) : null;
            Vector2 marker = default;
            bool playheadVisible = playhead != null && Project(playhead.Position, out marker);
            if (playheadVisible) draw.AddCircle(marker, 9f, 0xffffffff, 16, 2f);

            bool currentFrameHit = playheadVisible && !sceneNodeHovered && hoveredKey == null &&
                Vector2.DistanceSquared(marker, mouse) <= hitRadius * hitRadius;
            bool otherNode = hoveredKey != null &&
                (hoveredKey.Id != selectedRoot || hoveredOwner?.Id != selectedOwner?.Id);
            // A direct press on a different visible key selects that key, even
            // when the current gizmo's hit area overlaps it.
            bool directNodePress = otherNode && pressed;
            bool shapeArmed = drawRootAxes && moveRootSceneHandles && selectedOwner != null && selectedRoot != null &&
                IsTrajectoryShapeArmed(TimelineKeyReference.Actor(selectedOwner.Id, "root", selectedRoot));
            bool selectingNode = hoveredKey != null &&
                PreferTrajectoryNodePress(selectionModifier, alt, shapeArmed, directNodePress);
            bool gizmoTried = OwnsRootSceneDrag || !selectingNode;
            if (gizmoTried && DrawTransform()) return true;
            if (pressed && !OwnsRootSceneDrag && (hoveredOwner ?? selectedOwner) is { } owner &&
                (hoveredKey != null || currentFrameHit))
            {
                float time = currentFrameHit ? playheadTime : hoveredKey!.Time;
                string? keyId = currentFrameHit ? null : hoveredKey!.Id;
                var frame = currentFrameHit ? playhead! : hoveredKey!;
                var position = currentFrameHit ? frame.Position : frame.Position +
                    (owner.Id == selectedOwner?.Id ? timeline : owner.RootTimeline).AuthoredPositionOffset;
                if (keyId != null)
                {
                    if (!controller.SelectViewportRootKey(owner.Id, keyId)) return false;
                    state.Selection = DirectorSelectionKind.Actor;
                    state.SelectedActorId = owner.Id;
                    var selectedKeys = controller.ActorTimeline.Keyframes;
                    int index = selectedKeys.FindIndex(key => key.Id == keyId);
                    if (index < 0) return false;
                    SelectTrajectoryKey(selectedKeys, index, key => TimelineKeyReference.Actor(owner.Id, "root", key.Id),
                        TimelineController.CanJoinRootTrajectoryKeys);
                    controller.SelectActorKeyframe(index, preview: false);
                    state.SelectedActorRootKeyIndex = index;
                    state.ActiveTimelineTrack = "root";
                    if (IsTrajectorySelectionModifier() || IsTrajectoryAltDown() || !moveRootSceneHandles) return true;
                }
                if (controller.CanEditViewportRoot)
                    BeginViewportPositionDrag(owner.Id, false, time, keyId, position,
                        frame.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame.Rotation), view, mouse, Project);
                return true;
            }
            return Finish(!gizmoTried && DrawTransform() || OwnsRootSceneDrag || hoveredKey != null || sceneNodeHovered);
        }
        finally { draw.PopClipRect(); }
    }

}
