#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private const int BoneGizmoId = 0x41414142;
    private readonly List<ActorBoneMarker> boneMarkers = new();
    // Bone Pose and Actor inspector are independent editing workspaces.
    // Pose mode defaults to enabled; the Actor inspector defaults to hidden
    // unless the user explicitly enables "Select Bones in View" there.
    private bool showBoneOverlay;
    private bool actorBoneOverlayEnabled;
    private int boneOverlayFrame = -1;
    private int boneOperation = 1;
    private bool boneGizmoTranslate = true;
    private bool boneGizmoRotate = true;
    private ImGuizmoOperation GizmoOperation => boneOperation switch
    {
        0 => ImGuizmoOperation.Translate,
        2 => ImGuizmoOperation.Scale,
        _ => ImGuizmoOperation.Rotate,
    };
    private Matrix4x4? draggedBoneMatrix;
    private (Vector2 Mouse, int Axes)? hoveredTranslation;
    private ViewportIkDrag? viewportIkDrag;
    private (Vector2 Mouse, Vector3 Origin, Matrix4x4 Clip, Vector2 Size)? viewportTranslationStart;
    private Vector3? lastViewportIkRequest;
    private Vector4 bonePreviewClip;
    private int ikViewportTraceFrames;
    private int ikViewportTraceSamples;
    private readonly record struct BoneDragOffset(Vector3 Position, Quaternion Rotation, Vector3 ScaleRatio);
    private BoneDragOffset? dragOffset;
    private bool gizmoIkEdited;
    private ActorBoneGizmoFrame? draggedBoneFrame;
    private ActorBoneIkChain? numericIkChain;
    private ActorBoneRigIdentity? numericIkRig, boneIkTargetRig;
    private float boneIkTargetTime;
    private ActorBoneId? draggedBone;
    private string? draggedBoneRole;

    private void DrawBoneOverlayOptions()
    {
        bool enabled = OverlayEnabledForWorkspace(state.BoneWorkspace, showBoneOverlay, actorBoneOverlayEnabled);
        if (ImGui.Checkbox(UiText.T("画面选骨", "Select Bones in View", "画面上でボーンを選択"), ref enabled))
        {
            if (state.BoneWorkspace) showBoneOverlay = enabled;
            else actorBoneOverlayEnabled = enabled;
            if (!enabled) CancelBoneGizmo();
        }
        if (!enabled) return;
        boneOverlayFrame = ImGui.GetFrameCount();

        if (state.BoneWorkspace)
        {
            if (ImGui.Checkbox(UiText.T("移动", "Move", "移動") + "##bone_gizmo_translate", ref boneGizmoTranslate))
                CancelBoneGizmo();
            ImGui.SameLine();
            if (ImGui.Checkbox(UiText.T("旋转", "Rotate", "回転") + "##bone_gizmo_rotate", ref boneGizmoRotate))
                CancelBoneGizmo();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("可同时开启移动和旋转手柄。", "Move and rotate handles can be enabled together.",
                    "移動と回転のハンドルを同時に有効にできます。"));
            return;
        }
        ImGui.SetNextItemWidth(-1);
        string[] operations = UiText.Language == UiLanguage.En ? ["Move", "Rotate", "Scale"] : ["移动", "旋转", "缩放"];
        ImGui.Combo("##bone_gizmo_operation", ref boneOperation, operations, operations.Length);
    }

    // FreeCam is not a bone editor: it must never bypass this workspace's
    // own visibility flag or the frame in which its controls were actually drawn.
    internal static bool OverlayEnabledForWorkspace(bool boneWorkspace, bool poseEnabled, bool actorEnabled) =>
        boneWorkspace ? poseEnabled : actorEnabled;

    internal static bool ShouldPresentBoneOverlay(bool enabled, int optionsFrame, int currentFrame,
        DirectorSelectionKind selection) =>
        enabled && selection == DirectorSelectionKind.Actor && optionsFrame == currentFrame;

    internal unsafe bool DrawBoneOverlay(Vector2 clipOrigin, Vector2 clipSize)
    {
        if ((InFaceWorkspace && faceSlidersEnabled) ||
            !ShouldPresentBoneOverlay(
                OverlayEnabledForWorkspace(state.BoneWorkspace, showBoneOverlay, actorBoneOverlayEnabled),
                boneOverlayFrame, ImGui.GetFrameCount(), state.Selection) ||
            boneEditorRole != controller.SelectedActorWorkspaceEntry?.Id ||
            !controller.ReadSelectedActorBoneOverlay(editorBone, boneMarkers, out var frame))
        {
            CancelBoneGizmo();
            return false;
        }

        var manager = CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if (camera == null || camera->CameraBase.SceneCamera.RenderCamera == null)
        {
            CancelBoneGizmo();
            return false;
        }

        var scene = &camera->CameraBase.SceneCamera;
        var render = scene->RenderCamera;
        var view = (Matrix4x4)scene->ViewMatrix;
        view.M44 = 1;
        var projection = (Matrix4x4)render->ProjectionMatrix;
        float depthRange = render->FarPlane - render->NearPlane;
        if (!float.IsFinite(depthRange) || depthRange <= 0)
        {
            CancelBoneGizmo();
            return false;
        }
        // Match Brio's projection for ImGuizmo's clip-space depth convention.
        projection.M33 = -(render->FarPlane + render->NearPlane) / depthRange;
        projection.M43 = -(2 * render->FarPlane * render->NearPlane) / depthRange;

        var viewport = ImGui.GetMainViewport();
        Vector2 clipMax = clipOrigin + clipSize;
        bonePreviewClip = new(clipOrigin.X, clipOrigin.Y, clipMax.X, clipMax.Y);
        Vector2 mouse = ImGui.GetMousePos();
        // This transparent full-screen ImGui studio is itself a "hovered window".
        // The game's own pointer collision node is also unrelated to an AAA bone
        // marker. Neither may veto an eligible world-space bone click.
        bool interactive = !window.OwnsFreeCameraDrag &&
            !ImGui.IsMouseDown(ImGuiMouseButton.Right) && InBonePreview(mouse, clipOrigin, clipMax) &&
            !window.HasOpenFilePicker && !ImGui.GetIO().WantTextInput &&
            !DirectorInput.IsGameTextInputActive() &&
            !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

        var draw = ImGui.GetBackgroundDrawList(viewport);
        draw.PushClipRect(clipOrigin, clipMax, true);
        try
        {
            ActorBoneId? hovered = null;
            Vector2? nativePivot = null;
            float radius = 4f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            float bestDistance = (radius * 2) * (radius * 2);
            float nearestDepth = float.MaxValue;
            uint selectedColor = ImGui.GetColorU32(new Vector4(.2f, .76f, 1, 1));
            uint normalColor = ImGui.GetColorU32(new Vector4(.89f, .95f, 1, .7f));
            foreach (var marker in boneMarkers)
            {
                bool selected = marker.Bone == editorBone;
                if (!selected && !BoneMatchesFilter(marker.Bone)) continue;
                float depth = -Vector3.Transform(marker.WorldPosition, view).Z;
                if (!(depth > 0) || !scene->WorldToScreen(marker.WorldPosition, out var nativeScreen)) continue;
                Vector2 screen = viewport.Pos + (Vector2)nativeScreen;
                if (selected) nativePivot = screen;
                if (!InBonePreview(screen, clipOrigin, clipMax)) continue;

                if (selected) draw.AddCircleFilled(screen, radius + 1, selectedColor, 12);
                else draw.AddCircle(screen, radius, normalColor, 10, 1.2f);
                float distance = Vector2.DistanceSquared(mouse, screen);
                if (!interactive || distance > bestDistance || (distance == bestDistance && depth >= nearestDepth)) continue;
                bestDistance = distance;
                nearestDepth = depth;
                hovered = marker.Bone;
            }

            bool onHandle = false;
            if (frame is { } selectedFrame && editorBone is { } bone &&
                (nativePivot.HasValue || draggedBoneMatrix.HasValue ||
                 TryProjectBone(Vector3.Transform(selectedFrame.Local.Position ?? Vector3.Zero, selectedFrame.ParentToWorld),
                     view * projection, viewport.Pos, viewport.Size, out _, out _)))
            {
                if (!draggedBoneMatrix.HasValue && nativePivot is { } pivot)
                {
                    var world = Vector3.Transform(selectedFrame.Local.Position ?? Vector3.Zero, selectedFrame.ParentToWorld);
                    AlignBoneProjection(ref projection, view, world, pivot, viewport.Pos, viewport.Size);
                }
                onHandle = DragBoneGizmo(draw, viewport, view, projection, selectedFrame, bone, interactive);
            }
            else
                CancelBoneGizmo();
            if (!onHandle && hovered is { } target)
            {
                ImGui.SetNextFrameWantCaptureMouse(true);
                ImGui.SetTooltip(BoneLabel(target));
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && target != editorBone)
                    SelectEditorBone(target);
            }
            return onHandle || hovered.HasValue;
        }
        finally { draw.PopClipRect(); }
    }

    private bool DragBoneGizmo(ImDrawListPtr draw, ImGuiViewportPtr viewport, Matrix4x4 view, Matrix4x4 projection,
        ActorBoneGizmoFrame frame, ActorBoneId bone, bool interactive)
    {
        bool mouseDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool wasDragging = draggedBoneMatrix.HasValue;
        if (wasDragging && (draggedBoneRole != boneEditorRole || draggedBone != bone || !mouseDown))
            CancelBoneGizmo();
        if (draggedBoneFrame is { } anchored && anchored.Rig != frame.Rig)
        {
            CancelBoneGizmo();
            return false;
        }

        // Switching the properties inspector to Camera must not turn the
        // already-selected IK Move tool into an unrelated FK parameter gizmo.
        // Tool selection belongs to the pose workspace only. FreeCam and
        // Camera inspector cannot silently switch the actor's tool to IK Move.
        bool bodyTool = state.BoneWorkspace;
        var operation = bodyTool ? WorkspaceGizmoOperation() : GizmoOperation;
        bool hasTranslate = (operation & ImGuizmoOperation.Translate) != 0;
        bool hasRotate = (operation & ImGuizmoOperation.Rotate) != 0;
        bool fullBody = bodyTool && boneWorkspaceMode == BoneWorkspaceMode.Move && hasTranslate &&
            !ActorBoneGroups.IsSkirtPanel(bone);
        if (fullBody && !ActorFullBodyIk.TryEffector(bone, out _))
        {
            CancelBoneGizmo();
            return false;
        }
        if (operation == (ImGuizmoOperation)0) return false;
        bool solveIk = !bodyTool && useBoneIk && hasTranslate && !hasRotate && frame.Chain.HasValue;
        if (!fullBody && dragOffset.HasValue && draggedBoneFrame is { } start) frame = start;
        var actorToWorld = frame.ActorToWorld ?? Matrix4x4.Identity;
        Matrix4x4 worldToActor = default;
        if (fullBody && !Matrix4x4.Invert(actorToWorld, out worldToActor))
        {
            CancelBoneGizmo();
            return false;
        }
        var local = frame.Local;
        var position = local.Position ?? Vector3.Zero;
        var rotation = local.Rotation ?? Quaternion.Identity;
        var scale = operation == ImGuizmoOperation.Scale ? local.Scale ?? Vector3.One : Vector3.One;
        var parentToActor = fullBody ? frame.ParentToWorld * worldToActor : Matrix4x4.Identity;
        var parentRotation = Quaternion.Identity;
        if (fullBody && Matrix4x4.Decompose(parentToActor, out _, out var decomposedParent, out _))
            parentRotation = Quaternion.Normalize(decomposedParent);
        var actorRotation = Quaternion.Normalize(parentRotation * rotation);
        var livePosition = fullBody ? Vector3.Transform(position, parentToActor) : position;
        var matrix = draggedBoneMatrix ?? (fullBody
            ? Matrix4x4.CreateFromQuaternion(actorRotation) *
                Matrix4x4.CreateTranslation(livePosition)
            : Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position));

        var pivot = Vector3.Transform(matrix.Translation, fullBody ? actorToWorld : frame.ParentToWorld);
        var combined = view * projection;
        // An active IK handle can cross the camera plane while the
        // reachable joint stays visible. Leave mouse ownership with the drag.
        if ((!fullBody || !draggedBoneMatrix.HasValue) &&
            !TryProjectBone(pivot, combined, viewport.Pos, viewport.Size, out _, out _))
        {
            CancelBoneGizmo();
            return false;
        }
        view = (fullBody ? actorToWorld : frame.ParentToWorld) * view;
        var beforeDrag = matrix;
        var mouse = ImGui.GetMousePos();
        var actorToClip = view * projection;
        bool changed = ManipulateViewportGizmo(BoneGizmoId, draw, viewport, ref view, ref projection, operation,
            fullBody ? ImGuizmoMode.World : ImGuizmoMode.Local, interactive || draggedBoneMatrix.HasValue, ref matrix);
        bool usingHandle = ImGuizmo.IsUsing();
        bool overHandle = interactive && ImGuizmo.IsOver();
        if (fullBody && !draggedBoneMatrix.HasValue)
        {
            if (interactive && mouseDown && usingHandle)
            {
                viewportTranslationStart = (mouse, beforeDrag.Translation, actorToClip, viewport.Size);
                if (hoveredTranslation is { } hover && Vector2.DistanceSquared(mouse, hover.Mouse) <= 4)
                    viewportIkDrag = ViewportIkDrag.TryStart(beforeDrag.Translation, hover.Axes, mouse, actorToClip, viewport.Size);
            }
            hoveredTranslation = interactive && !usingHandle && ImGuizmo.IsOver(ImGuizmoOperation.Translate)
                ? (mouse, ReadViewportTranslationAxes(mouse, actorToClip, beforeDrag.Translation, viewport)) : null;
        }
        if (viewportIkDrag == null && viewportTranslationStart is { } startTranslation &&
            Matrix4x4.Decompose(matrix, out _, out var movedRotation, out var movedPosition) &&
            Matrix4x4.Decompose(beforeDrag, out _, out var priorRotation, out _) &&
            MathF.Abs(Quaternion.Dot(movedRotation, priorRotation)) >= .9999999f)
        {
            // A click can land on a handle without a preceding hover frame.
            var delta = movedPosition - startTranslation.Origin;
            int axes = (MathF.Abs(delta.X) > 1e-5f ? 1 : 0) | (MathF.Abs(delta.Y) > 1e-5f ? 2 : 0) |
                (MathF.Abs(delta.Z) > 1e-5f ? 4 : 0);
            if (axes != 0)
                viewportIkDrag = ViewportIkDrag.TryStart(startTranslation.Origin, axes == 7 ? 0 : axes,
                    startTranslation.Mouse, startTranslation.Clip, startTranslation.Size);
        }
        if (viewportIkDrag is { } translation)
        {
            // ImGuizmo draws and picks the handle. The pressed mouse button owns
            // the translation until release, even when native hover/using drops.
            matrix = beforeDrag;
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left) &&
                translation.TryRead(mouse, out var destination) && destination != lastViewportIkRequest)
            {
                matrix.Translation = destination;
                changed = true;
            }
            else changed = false;
        }

        Vector3? attemptedPosition = null;
        bool? solveAccepted = null;
        // The native gizmo can repeat the previous drag delta without reporting
        // a fresh change. Compare the matrix as well while this handle is held.
        if (ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2f) &&
            (changed || (usingHandle && matrix != beforeDrag)) &&
            Matrix4x4.Decompose(matrix, out var editedScale, out var editedRotation, out var editedPosition))
        {
            Matrix4x4.Decompose(beforeDrag, out var previousScale, out var previousRotation, out var previousPosition);
            bool positionChanged = hasTranslate && Vector3.DistanceSquared(editedPosition, previousPosition) > 1e-10f;
            bool rotationChanged = hasRotate && MathF.Abs(Quaternion.Dot(Quaternion.Normalize(editedRotation),
                Quaternion.Normalize(previousRotation))) < .9999999f;
            bool scaleChanged = operation == ImGuizmoOperation.Scale && Vector3.DistanceSquared(editedScale, previousScale) > 1e-10f;
            if (!positionChanged && !rotationChanged && !scaleChanged) goto FinishGizmoDrag;
            // ImGuizmo measures from mouse-down. The character may keep animating until the first accepted delta.
            var offset = dragOffset ?? new BoneDragOffset(livePosition - (viewportIkDrag?.Origin ?? previousPosition),
                fullBody ? Quaternion.Inverse(previousRotation) * actorRotation : rotation * Quaternion.Inverse(previousRotation),
                scaleChanged ? new Vector3(ScaleRatio(scale.X, previousScale.X), ScaleRatio(scale.Y, previousScale.Y),
                    ScaleRatio(scale.Z, previousScale.Z)) : Vector3.One);
            editedPosition += offset.Position;
            editedRotation = Quaternion.Normalize(fullBody ? editedRotation * offset.Rotation : offset.Rotation * editedRotation);
            editedScale *= offset.ScaleRatio;
            if (!boneRead) ReadEditorBone(bone);
            bool accepted;
            Quaternion? turn = rotationChanged ? ConstrainPoseRotation(bone, fullBody
                ? Quaternion.Normalize(Quaternion.Inverse(parentRotation) * editedRotation) : editedRotation) : null;
            if (fullBody)
            {
                if (positionChanged)
                {
                    attemptedPosition = editedPosition;
                    if (viewportIkDrag.HasValue) lastViewportIkRequest = matrix.Translation;
                }
                accepted = controller.PreviewBodyGizmoEdit(bone, positionChanged ? editedPosition : null, turn, frame.Rig, !dragOffset.HasValue);
                solveAccepted = accepted;
                gizmoIkEdited |= accepted && positionChanged;
                SetBodyStatus(accepted);
            }
            else if (solveIk && positionChanged && frame.Chain is { } chain)
            {
                var target = Vector3.Transform(editedPosition, frame.ParentToWorld);
                accepted = TryApplyBoneIk(bone, chain, target, frame.Rig, !dragOffset.HasValue);
            }
            else
            {
                var edit = new ActorBoneAdjustment(positionChanged ? editedPosition : null, turn,
                    scaleChanged ? Vector3.Clamp(editedScale, new Vector3(.001f), new Vector3(100)) : null);
                accepted = PreviewBoneParameters(bone, edit, frame.Rig, !dragOffset.HasValue);
                if (accepted && edit.Position is { } newPosition)
                {
                    bonePosition = newPosition;
                    keyBonePosition = true;
                }
                if (accepted && edit.Scale is { } newScale)
                {
                    boneScale = newScale;
                    keyBoneScale = true;
                }
            }
            if (accepted)
            {
                if (turn is { } newRotation)
                {
                    ShowEditedBoneRotation(bone, newRotation, frame.Rig);
                    keyBoneRotation = true;
                }
                if (!dragOffset.HasValue)
                {
                    dragOffset = offset;
                    draggedBoneFrame = frame;
                    controller.PausePlaybackForPoseEdit();
                }
                state.SelectedBoneKey = null;
                loadedBoneKey = null;
                boneRead = true;
            }
            else if (!fullBody) matrix = beforeDrag;
        }
        FinishGizmoDrag:

        // Native hit-testing establishes the gesture. For a captured translation,
        // keep its press anchor while the button is held, including before axis inference.
        bool ownsPointer = mouseDown && (usingHandle || fullBody && viewportTranslationStart.HasValue);
        if (fullBody && window.TraceBoneIkDrag && (ownsPointer || wasDragging))
        {
            if (!wasDragging)
            {
                ikViewportTraceFrames = 0;
                ikViewportTraceSamples = 0;
            }
            int traceFrame = ikViewportTraceFrames++;
            if (!mouseDown || (ikViewportTraceSamples < 240 && (traceFrame < 90 || traceFrame % 15 == 0)))
            {
                ikViewportTraceSamples++;
                controller.ReportViewportIkFrame(bone, mouse, viewport.Pos, viewport.Size, bonePreviewClip, interactive,
                    mouseDown, usingHandle, ownsPointer, viewportIkDrag.HasValue, traceFrame, matrix.Translation,
                    attemptedPosition, solveAccepted);
            }
        }
        if (ownsPointer)
        {
            draggedBoneFrame ??= frame;
            draggedBoneMatrix = matrix;
            draggedBoneRole = boneEditorRole;
            draggedBone = bone;
        }
        else if (draggedBoneMatrix.HasValue)
        {
            ClearGizmoDrag();
        }
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(0);
        if (ownsPointer || overHandle) ImGui.SetNextFrameWantCaptureMouse(true);
        return ownsPointer || overHandle;
    }

    private static int ReadViewportTranslationAxes(Vector2 mouse, Matrix4x4 actorToClip,
        Vector3 actorPivot, ImGuiViewportPtr viewport)
    {
        if (TryProjectBone(actorPivot, actorToClip, viewport.Pos, viewport.Size, out var center, out _) &&
            MathF.Abs(mouse.X - center.X) <= 8 && MathF.Abs(mouse.Y - center.Y) <= 8)
            return 0;
        // Query the same hit geometry with each operation mask before the
        // mouse starts dragging. 0 denotes the camera-plane center handle.
        int single = 0;
        for (int i = 0; i < 3; i++)
            if (ImGuizmo.IsOver((ImGuizmoOperation)(1 << i))) single |= 1 << i;
        if ((single & 6) == 0 && ImGuizmo.IsOver((ImGuizmoOperation)6)) return 6;
        if ((single & 5) == 0 && ImGuizmo.IsOver((ImGuizmoOperation)5)) return 5;
        if ((single & 3) == 0 && ImGuizmo.IsOver((ImGuizmoOperation)3)) return 3;
        return single & -single;
    }

    private readonly record struct ViewportIkDrag(Vector3 Origin, Vector2 Mouse, Vector3 X, Vector3 Y,
        Vector2 ProjectedX, Vector2 ProjectedY, Vector2 Depth)
    {
        internal static ViewportIkDrag? TryStart(Vector3 origin, int axes, Vector2 mouse, Matrix4x4 clip, Vector2 size)
        {
            var point = Vector4.Transform(new Vector4(origin, 1), clip);
            if (!(point.W > .0001f) || !(size.X > 0 && size.Y > 0)) return null;
            var normalX = new Vector3(clip.M11, clip.M21, clip.M31);
            var normalY = new Vector3(clip.M12, clip.M22, clip.M32);
            var depth = new Vector3(clip.M14, clip.M24, clip.M34);
            // A camera-plane handle moves at the depth at which it was grabbed.
            var x = axes == 0 ? Vector3.Cross(normalY, depth) : UnitAxis(axes & -axes);
            var y = axes == 0 ? Vector3.Cross(depth, x) : UnitAxis(axes & (axes - 1));
            if (x.LengthSquared() < 1e-12f || (axes == 0 && y.LengthSquared() < 1e-12f)) return null;
            x = Vector3.Normalize(x);
            if (y != Vector3.Zero) y = Vector3.Normalize(y);
            var px = Project(x);
            var py = Project(y);
            if (!float.IsFinite(px.LengthSquared()) || !float.IsFinite(py.LengthSquared()) || px.LengthSquared() < 1e-6f)
                return null;
            if (y != Vector3.Zero && MathF.Abs(Determinant(px, py)) < 1e-4f) return null;
            return new(origin, mouse, x, y, px, py,
                new(Vector3.Dot(x, depth) / point.W, Vector3.Dot(y, depth) / point.W));

            Vector2 Project(Vector3 direction)
            {
                float dw = Vector3.Dot(direction, depth) / point.W;
                return new Vector2(Vector3.Dot(direction, normalX) / point.W - point.X / point.W * dw,
                    Vector3.Dot(direction, normalY) / point.W - point.Y / point.W * dw) * size * new Vector2(.5f, -.5f);
            }
        }

        internal bool TryRead(Vector2 mouse, out Vector3 position)
        {
            position = default;
            if (!float.IsFinite(mouse.X) || !float.IsFinite(mouse.Y) ||
                mouse.X == -float.MaxValue || mouse.Y == -float.MaxValue) return false;
            var delta = mouse - Mouse;
            var amount = Y == Vector3.Zero
                ? new Vector2(Vector2.Dot(delta, ProjectedX) / ProjectedX.LengthSquared(), 0)
                : new Vector2(Determinant(delta, ProjectedY), Determinant(ProjectedX, delta)) /
                    Determinant(ProjectedX, ProjectedY);
            // Continue in the drag direction beyond the plane's vanishing line.
            // Keep the projection continuous and avoid inverting the request there.
            float perspective = MathF.Max(.25f, 1 - Vector2.Dot(amount, Depth));
            position = Origin + (X * amount.X + Y * amount.Y) / perspective;
            return ActorFullBodyIk.IsFinite(position);
        }

        private static Vector3 UnitAxis(int axis) => axis switch
        {
            1 => Vector3.UnitX,
            2 => Vector3.UnitY,
            4 => Vector3.UnitZ,
            _ => Vector3.Zero,
        };

        private static float Determinant(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    }

    private static float ScaleRatio(float current, float previous) => MathF.Abs(previous) > 1e-7f ? current / previous : 1;

    private ImGuizmoOperation WorkspaceGizmoOperation()
    {
        var operation = (ImGuizmoOperation)0;
        if (boneGizmoTranslate) operation |= ImGuizmoOperation.Translate;
        if (boneGizmoRotate) operation |= ImGuizmoOperation.Rotate;
        return operation;
    }

    internal void CancelBoneGizmo()
    {
        if (!draggedBoneMatrix.HasValue) return;
        ImGuizmo.SetID(BoneGizmoId);
        ImGuizmo.Enable(false);
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(0);
        ClearGizmoDrag();
    }

    private void ClearGizmoDrag()
    {
        if (gizmoIkEdited && draggedBone is { } bone) controller.ReportBodyIkDrag(bone);
        gizmoIkEdited = false;
        dragOffset = null;
        viewportIkDrag = null;
        viewportTranslationStart = null;
        hoveredTranslation = null;
        lastViewportIkRequest = null;
        draggedBoneMatrix = null;
        draggedBoneFrame = null;
        draggedBoneRole = null;
        draggedBone = null;
    }

    private void DrawBoneIkParameters(ActorBoneId bone)
    {
        if (ActorBoneIk.UpperDepth(bone) == 0) return;
        if (ImGui.Checkbox(UiText.T("手脚联动 IK", "Limb IK"), ref useBoneIk))
        {
            CancelBoneGizmo();
            boneIkTarget = null;
            numericIkChain = null;
            if (useBoneIk) boneOperation = 0;
        }
        if (!useBoneIk) return;
        if (!controller.ReadSelectedActorBoneOverlay(bone, null, out var info) || info is not { Chain: { } chain } frame)
        {
            ImGui.TextDisabled(UiText.T("当前模型没有可用的肢体链", "No applicable limb chain on this model"));
            return;
        }

        if (ImGui.SmallButton(UiText.T("读取手脚位置", "Read Limb Position")) ||
            boneIkTargetRig != frame.Rig || Math.Abs(boneIkTargetTime - controller.DirectorCurrentTime) > .0005f) boneIkTarget = null;
        Vector3 target = boneIkTarget ?? Vector3.Transform(frame.Local.Position ?? Vector3.Zero, frame.ParentToWorld);
        ImGui.PushID(frame.Rig.GetHashCode());
        ImGui.SetNextItemWidth(-1);
        bool changed = ImGui.DragFloat3(UiText.T("##IK目标", "##IKTarget"), ref target, .01f);
        if (ImGui.IsItemActivated())
        {
            numericIkChain = chain;
            numericIkRig = frame.Rig;
            numericIkUndo = false;
        }
        if (changed && numericIkRig == frame.Rig) numericIkUndo |= TryApplyBoneIk(bone, numericIkChain ?? chain, target, numericIkRig, !numericIkUndo);
        if (!ImGui.IsItemActive()) numericIkUndo = false;
        if (ImGui.IsItemDeactivated()) numericIkChain = null;
        ImGui.PopID();
        ImGui.TextDisabled(UiText.T("IK 目标 · 世界 XYZ", "IK Target · World XYZ"));
    }

    private bool TryApplyBoneIk(ActorBoneId bone, ActorBoneIkChain chain, Vector3 target, ActorBoneRigIdentity? rig, bool remember)
    {
        if (!controller.PreviewLimbIkTarget(bone, chain, target, rig, remember)) return ReportFailedBoneEdit(bone);
        boneParameterStatus = controller.ReadSelectedLimbEdit(bone) is { } edit ? BodySolveMessage(edit.Status, edit.Error) : null;
        boneIkTarget = target;
        boneIkTargetRig = rig;
        boneIkTargetTime = controller.DirectorCurrentTime;
        if (rig is { } current && controller.ReadSelectedPoseRotation(bone, current) is { } rotation)
        {
            boneQuaternion = rotation;
            boneRotation = BoneEulerDegrees(rotation, boneRead ? boneRotation : null);
            keyBoneRotation = true;
        }
        return true;
    }

    internal static void AlignBoneProjection(ref Matrix4x4 projection, Matrix4x4 view, Vector3 world,
        Vector2 nativeScreen, Vector2 origin, Vector2 viewportSize)
    {
        if (viewportSize.X <= 0 || viewportSize.Y <= 0 ||
            !float.IsFinite(nativeScreen.X) || !float.IsFinite(nativeScreen.Y) ||
            !TryProjectBone(world, view * projection, origin, viewportSize, out var rendered, out _)) return;
        Vector2 shift = (nativeScreen - rendered) / viewportSize * new Vector2(2, -2);
        projection.M11 += shift.X * projection.M14;
        projection.M21 += shift.X * projection.M24;
        projection.M31 += shift.X * projection.M34;
        projection.M41 += shift.X * projection.M44;
        projection.M12 += shift.Y * projection.M14;
        projection.M22 += shift.Y * projection.M24;
        projection.M32 += shift.Y * projection.M34;
        projection.M42 += shift.Y * projection.M44;
    }

    private static bool InBonePreview(Vector2 p, Vector2 min, Vector2 max) =>
        p.X >= min.X && p.Y >= min.Y && p.X < max.X && p.Y < max.Y;

    internal static bool TryProjectBone(Vector3 position, Matrix4x4 viewProjection, Vector2 origin, Vector2 size,
        out Vector2 screen, out float depth)
    {
        var clip = Vector4.Transform(new Vector4(position, 1), viewProjection);
        screen = default;
        depth = clip.W;
        if (!float.IsFinite(depth) || depth <= .0001f || !float.IsFinite(clip.X) ||
            !float.IsFinite(clip.Y) || !float.IsFinite(clip.Z) || Math.Abs(clip.Z) > depth) return false;

        screen = origin + new Vector2((clip.X / depth + 1) * .5f * size.X, (1 - clip.Y / depth) * .5f * size.Y);
        return float.IsFinite(screen.X) && float.IsFinite(screen.Y);
    }
    private static bool ManipulateViewportGizmo(int id, ImDrawListPtr draw, ImGuiViewportPtr viewport,
        ref Matrix4x4 view, ref Matrix4x4 projection, ImGuizmoOperation operation, ImGuizmoMode mode,
        bool interactive, ref Matrix4x4 matrix)
    {
        ImGuizmo.BeginFrame();
        ImGuizmo.SetID(id);
        ImGuizmo.SetRect(viewport.Pos.X, viewport.Pos.Y, viewport.Size.X, viewport.Size.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.SetGizmoSizeClipSpace(.075f);
        ImGuizmo.SetDrawlist(draw);
        ImGuizmo.Enable(interactive);
        return ImGuizmo.Manipulate(ref view, ref projection, operation, mode, ref matrix);
    }
}
