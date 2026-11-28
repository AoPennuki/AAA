#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private string? boneEditorRole;
    private ActorBinding? boneEditorBinding;
    private bool boneEditorInGPose;
    private ActorBoneId? editorBone;
    private string boneSearch = "";
    private int boneGroup;
    private bool useBoneIk = true;
    private Vector3? boneIkTarget;
    private IReadOnlyList<ActorBoneId> listedBones = [];
    private Vector3 bonePosition, boneRotation, boneScale = Vector3.One;
    private Quaternion boneQuaternion = Quaternion.Identity;
    private Quaternion? boneConstraintReference;
    private bool keyBonePosition = true, keyBoneRotation = true, keyBoneScale = true, cutBoneKey;
    private bool boneRotationUnlocked = true, bonePositionUnlocked = true, boneScaleUnlocked = true;
    private bool boneRead;
    private ActorBoneRigIdentity boneParameterRig;
    private string? loadedBoneKey;
    private string? boneParameterStatus;
    private bool positionUndo, rotationUndo, scaleUndo, numericIkUndo;
    private int boneHistoryRevision;
    private int boneHistoryRefreshFrame;

    private void PrepareBoneEditor(TimelineActorEntity actor)
    {
        bool inGPose = controller.IsBoneEditInGPose;
        if (boneEditorRole != actor.Id || boneEditorBinding != actor.Binding || boneEditorInGPose != inGPose)
        {
            CancelBoneGizmo();
            boneEditorRole = actor.Id;
            boneEditorBinding = actor.Binding;
            boneEditorInGPose = inGPose;
            editorBone = bodyEditorBone = faceEditorBone = null;
            boneConstraintReference = null;
            boneRotationUnlocked = bonePositionUnlocked = boneScaleUnlocked = true;
            keyBonePosition = keyBoneRotation = keyBoneScale = true;
            boneRead = false;
            boneIkTarget = null;
            loadedBoneKey = null;
            boneParameterStatus = null;
            numericIkChain = null;
            nextBoneListRefresh = nextFaceProfileRefresh = 0;
            fingerUndo = false;
            faceControlEdit = null;
            positionUndo = rotationUndo = scaleUndo = numericIkUndo = false;
            leftKneeUndo = rightKneeUndo = leftElbowUndo = rightElbowUndo = false;
            faceControlStatus = bodyStatus = null;
        }
    }

    private bool DrawBoneSceneToggle()
    {
        if (controller.IsBoneEditInGPose) return true;
        bool world = controller.AllowWorldBonePreview;
        if (ImGui.Checkbox(UiText.T("启用普通场景预览", "Enable Outside GPose", "通常フィールドでプレビュー"), ref world))
            controller.AllowWorldBonePreview = world;
        return world;
    }

    private void DrawActorBoneEditor(TimelineActorEntity actor, bool workspace = false)
    {
        if (!workspace && !UiLayout.Header(UiText.T("骨骼调整", "Bone Adjustment", "ボーン調整"), initialOpen: false)) return;
        ImGui.PushID("actor_bones");
        PrepareBoneEditor(actor);
        if (workspace ? !controller.IsBoneEditInGPose && !controller.AllowWorldBonePreview : !DrawBoneSceneToggle())
        {
            ImGui.PopID();
            return;
        }

        if (boneHistoryRevision != controller.BoneDraftHistoryRevision)
        {
            boneHistoryRevision = controller.BoneDraftHistoryRevision;
            boneHistoryRefreshFrame = ImGui.GetFrameCount() + 1;
            boneIkTarget = null;
        }
        else if (boneHistoryRefreshFrame > 0 && ImGui.GetFrameCount() >= boneHistoryRefreshFrame)
        {
            boneHistoryRefreshFrame = 0;
            if (editorBone is { } edited) ReadEditorBone(edited);
        }

        if (!workspace) DrawBoneFilters();
        if (controller.AdditiveBonePose != UiLayout.Current.AdditiveBonePose)
            controller.SetAdditiveBonePose(UiLayout.Current.AdditiveBonePose);
        bool additivePose = UiLayout.Current.AdditiveBonePose;
        if (ImGui.Checkbox(UiText.T("叠加原生动画", "Additive Native Animation", "ネイティブアニメーションに加算"), ref additivePose))
        {
            UiLayout.Current.AdditiveBonePose = additivePose;
            controller.SetAdditiveBonePose(additivePose);
            UiLayout.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("开启后，骨骼调整和关键帧会作为相对偏移叠加到每帧原生姿态。关闭时使用绝对姿态覆盖。",
                "When enabled, bone edits and keys are applied as offsets over each native animation frame. When disabled, they replace the pose.",
                "有効時はボーン編集とキーを各フレームのネイティブポーズに相対加算します。無効時は絶対ポーズで上書きします。"));
        DrawBoneOverlayOptions();
        if (workspace && boneWorkspaceMode == BoneWorkspaceMode.Move) DrawFullBodyTargets();
        if (state.SelectedBoneKey is { } selectedKey && selectedKey.RoleId == actor.Id && selectedKey.KeyId != loadedBoneKey)
        {
            var selectedTrack = controller.ActorAnimationTimeline.BoneTracks.FirstOrDefault(track =>
                track.Keyframes.Exists(key => key.Id == selectedKey.KeyId));
            var key = selectedTrack?.Keyframes.Find(key => key.Id == selectedKey.KeyId);
            if (key != null)
            {
                var keyBone = key.SourceRest.HasValue ? controller.ResolveSelectedKeyBone(selectedKey.Bone) : selectedKey.Bone;
                if (workspace)
                {
                    var keyMode = selectedTrack?.RenderedCapture == true ? BoneWorkspaceMode.Move :
                        ActorBoneLanes.For(keyBone) == ActorBoneLanes.Face ? BoneWorkspaceMode.Face : BoneWorkspaceMode.Rotate;
                    SetBoneWorkspaceMode(keyMode);
                    state.SelectedBoneKey = selectedKey;
                }
                if (editorBone != keyBone)
                {
                    boneConstraintReference = null;
                    boneRead = false;
                }
                editorBone = keyBone;
                LoadBoneKey(keyBone, key);
            }
        }

        if (!workspace)
        {
            string selection = editorBone is { } selected ? BoneLabel(selected) : UiText.T("选择骨骼", "Select Bone", "ボーンを選択");
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##bone_selector", selection))
            {
                if (ImGui.IsWindowAppearing()) listedBones = controller.ListActorBones();
                if (ImGui.BeginChild("##bone_search_results", new Vector2(0, 160)))
                {
                    if (listedBones.Count == 0)
                        ImGui.TextWrapped(UiText.T("当前模型的骨骼尚未就绪", "The current model's bones are unavailable"));
                    var filtered = listedBones.Where(BoneMatchesFilter);
                    if (listedBones.Count > 0 && !filtered.Any())
                        ImGui.TextWrapped(UiText.T("当前筛选没有匹配的骨骼", "No bones match the current filter"));
                    foreach (var item in filtered)
                    {
                        if (!ImGui.Selectable(BoneLabel(item), editorBone == item)) continue;
                        SelectEditorBone(item);
                        ImGui.CloseCurrentPopup();
                    }
                }
                ImGui.EndChild();
                ImGui.EndCombo();
            }

        }
        else if (editorBone is { } selectedBone)
        {
            ImGui.TextWrapped(BoneLabel(selectedBone));
            ImGui.Separator();
        }

        if (editorBone is { } bone)
        {
            if (workspace && boneWorkspaceMode == BoneWorkspaceMode.Move && !ActorBoneGroups.IsSkirtPanel(bone))
            {
                if (ActorFullBodyIk.TryEffector(bone, out var effector)) DrawFullBodyPosition(bone, effector);
                else ImGui.TextWrapped(UiText.T("请从主要关节中选择 IK 移动目标。", "Select a main joint as the IK target."));
                DrawBoneParameters(bone);
            }
            else DrawBoneParameters(bone);
            if (boneParameterStatus != null) ImGui.TextWrapped(boneParameterStatus);

            (ActorBoneId Bone, float Time)? deleted = null;
            bool firstTrack = true;
            foreach (var track in controller.SelectedBoneEditorTracks(bone))
            {
                if (firstTrack && !UiLayout.Header(UiText.T("当前骨骼关键帧", "Selected Bone Keys"), initialOpen: true)) break;
                if (!firstTrack) ImGui.PushID(track.Bone.Partial);
                foreach (var key in track.Keyframes)
                {
                    ImGui.PushID(key.Time.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                    float time = controller.ToDirectorActorAnimationTime(key.Time);
                    if (ImGui.SmallButton($"{time:0.000}s"))
                    {
                        controller.SeekActorBoneKey(key.Time);
                        state.SelectedBoneKey = (actor.Id, track.Bone, key.Id);
                        LoadBoneKey(bone, key);
                    }
                    ImGui.SameLine();
                    if (ImGui.SmallButton(UiText.T("删除", "Delete", "削除"))) deleted = (track.Bone, key.Time);
                    ImGui.PopID();
                }
                if (!firstTrack) ImGui.PopID();
                firstTrack = false;
            }
            if (deleted is { } at) controller.DeleteSelectedActorBoneKey(at.Bone, at.Time);
        }

        if (controller.BoneDriverStatus.Length > 0) ImGui.TextWrapped(controller.BoneDriverStatus);
        ImGui.PopID();
    }

    private void DrawBoneFilters(bool faceOnly = false)
    {
        if (!faceOnly)
        {
            string[] groups = UiText.Language switch
            {
                UiLanguage.En => ["Main Joints", "Torso", "Arms", "Legs", "Face", "Fingers", "Accessories", "All Bones"],
                UiLanguage.Jp => ["主要関節", "体幹", "腕", "脚", "顔", "指", "補助ボーン", "すべてのボーン"],
                _ => ["主要关节", "躯干", "手臂", "腿脚", "面部", "手指", "附属骨骼", "全部骨骼"],
            };
            ImGui.SetNextItemWidth(-1);
            ImGui.Combo("##bone_group", ref boneGroup, groups, groups.Length);
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##bone_search", faceOnly ? UiText.T("搜索面部骨骼", "Search Facial Bones", "顔のボーンを検索") :
            UiText.T("搜索当前分组的骨骼", "Search Bones in This Group", "現在のグループのボーンを検索"), ref boneSearch, 80);
    }

    private bool BoneMatchesFilter(ActorBoneId bone) =>
        ActorBoneGroups.Includes(InFaceWorkspace ? ActorBoneGroup.Face : (ActorBoneGroup)boneGroup, bone, "") &&
        (boneSearch.Length == 0 || bone.Name.Contains(boneSearch, StringComparison.OrdinalIgnoreCase) ||
            BoneNames.Get(bone.Name, state.BoneNameMode).Contains(boneSearch, StringComparison.OrdinalIgnoreCase));

    private void DrawBoneParameters(ActorBoneId bone)
    {
        string header = InFaceWorkspace ? UiText.T("面部参数", "Facial Parameters") : UiText.T("骨骼参数", "Bone Parameters", "ボーンパラメータ");
        if (!UiLayout.Header(header, initialOpen: true)) return;
        if (ImGui.Button(UiText.T("读取当前骨骼", "Read Current Bone"))) ReadEditorBone(bone);
        ImGui.SameLine();
        if (ImGui.Button(UiText.T("还原预览", "Reset Preview", "プレビューを解除")))
        {
            if (controller.ClearBoneDraft(bone, remember: true, out bool hadPreview))
            {
                boneParameterStatus = null;
                boneRead = false;
                boneIkTarget = null;
                boneHistoryRefreshFrame = ImGui.GetFrameCount() + 1;
            }
            else if (hadPreview) ReportFailedBoneEdit(bone);
        }
        if (!boneRead) return;
        if (!controller.TryReadSelectedBoneRig(bone, out var rig)) return;
        if (rig != boneParameterRig)
        {
            positionUndo = rotationUndo = scaleUndo = numericIkUndo = false;
            boneConstraintReference = null;
            boneIkTarget = null;
            numericIkChain = null;
            loadedBoneKey = null;
            ReadEditorBone(bone);
            return;
        }

        bool joint = IsPoseJoint(bone);
        bool allowJointTransforms = joint && !InFaceWorkspace && !ActorBoneGroups.IsSkirtPanel(bone);
        bool poseSlider = joint && !InFaceWorkspace && ActorBoneLanes.For(bone) == ActorBoneLanes.Body &&
            !ActorBoneGroups.Includes(ActorBoneGroup.Fingers, bone, "");
        if (joint)
        {
            ImGui.TextDisabled(ActorBoneGroups.IsSkirtPanel(bone)
                ? UiText.T("裙摆旋转 · 骨长锁定", "Skirt Rotation · Bone Length Locked")
                : UiText.T("局部骨骼变换", "Local Bone Transform"));
            ImGui.Checkbox(poseSlider
                ? UiText.T("解锁 IK 三轴精调", "Unlock IK XYZ Fine-Tuning", "IK XYZ微調整を解除")
                : UiText.T("解锁三轴旋转", "Unlock XYZ Rotation", "XYZ回転を解除"), ref boneRotationUnlocked);
            if (allowJointTransforms)
            {
                ImGui.Checkbox(UiText.T("解锁局部位移", "Unlock Local Translation"), ref bonePositionUnlocked);
                ImGui.SameLine();
                ImGui.Checkbox(UiText.T("解锁局部缩放", "Unlock Local Scale"), ref boneScaleUnlocked);
                if (!bonePositionUnlocked) keyBonePosition = false;
                if (!boneScaleUnlocked) keyBoneScale = false;
            }
            else keyBonePosition = keyBoneScale = false;
        }
        if (InFaceWorkspace) keyBoneScale = false;
        if (joint && controller.ReadSelectedPoseTransform(bone, rig) is { } visible)
        {
            // Native animation and the playhead can advance between mouse-down and the first accepted edit.
            if (!positionUndo && visible.Position is { } p) bonePosition = p;
            if (!rotationUndo && visible.Rotation is { } q)
            {
                boneQuaternion = q;
                boneRotation = BoneEulerDegrees(q, boneRotation);
            }
            if (!scaleUndo && visible.Scale is { } s) boneScale = s;
        }
        bool positionChanged = (!joint || bonePositionUnlocked) && DrawBoneChannel(UiText.T("局部位置 XYZ", "Local Position XYZ"),
            ref keyBonePosition, ref bonePosition, InFaceWorkspace ? .0005f : .005f, ref positionUndo);
        bool rotationChanged = DrawBoneChannel(
            poseSlider ? UiText.T("姿态旋转 XYZ（度）", "Pose Rotation XYZ (deg)", "ポーズ回転 XYZ（度）") :
                UiText.T("局部旋转 XYZ（度）", "Local Rotation XYZ (deg)"),
            ref keyBoneRotation, ref boneRotation, .2f, ref rotationUndo, poseSlider);
        if (rotationChanged)
        {
            const float radians = MathF.PI / 180f;
            boneQuaternion = ConstrainPoseRotation(bone, Quaternion.CreateFromYawPitchRoll(
                boneRotation.Y * radians, boneRotation.X * radians, boneRotation.Z * radians));
            if (joint && !boneRotationUnlocked) boneRotation = BoneEulerDegrees(boneQuaternion, boneRotation);
        }
        bool scaleChanged = (!joint || boneScaleUnlocked) && !InFaceWorkspace && DrawBoneChannel(UiText.T("局部缩放 XYZ", "Local Scale XYZ"),
            ref keyBoneScale, ref boneScale, .005f, ref scaleUndo);
        if (positionChanged || rotationChanged || scaleChanged)
        {
            boneScale = Vector3.Clamp(boneScale, new Vector3(.001f), new Vector3(100f));
            bool remember = positionChanged && !positionUndo || rotationChanged && !rotationUndo || scaleChanged && !scaleUndo;
            if (PreviewBoneParameters(bone, new(positionChanged ? bonePosition : null,
                rotationChanged ? boneQuaternion : null, scaleChanged ? boneScale : null), rig, remember))
            {
                if (rotationChanged) ShowEditedBoneRotation(bone, boneQuaternion, rig);
                positionUndo |= positionChanged;
                rotationUndo |= rotationChanged;
                scaleUndo |= scaleChanged;
                keyBonePosition |= positionChanged;
                keyBoneRotation |= rotationChanged;
                keyBoneScale |= scaleChanged;
                if (joint) controller.PausePlaybackForPoseEdit();
            }
        }

        if (!state.BoneWorkspace) DrawBoneIkParameters(bone);
        var interpolation = DrawBoneKeyOptions();
        bool fullPose = state.BoneWorkspace
            ? !InFaceWorkspace && !ActorBoneGroups.IsSkirtPanel(bone) &&
                (boneWorkspaceMode == BoneWorkspaceMode.Move || controller.SelectedBodyIkTargets != null)
            : useBoneIk && controller.ReadSelectedLimbEdit(bone)?.UsesBody == true;
        string keyLabel = InFaceWorkspace ? UiText.T("添加面部关键帧", "Add Facial Key") :
            fullPose ? UiText.T("记录身体套组", "Key Body Set") : UiText.T("添加骨骼关键帧", "Add Bone Key");
        if (!ImGui.Button(keyLabel)) return;
        bool retargetBoneKeys = controller.RetargetNewBoneKeys;
        bool added = fullPose ? controller.AddSelectedBonePoseKeys(interpolation) :
            controller.HasSelectedActorBoneChainDraft(bone)
            ? controller.AddBoneKeyFromDraft(retargetBoneKeys, interpolation)
            : controller.AddSelectedActorBoneKey(bone, ReadBoneEditorValue(), interpolation, retargetBoneKeys);
        if (added)
        {
            state.ActiveTimelineTrack = ActorBoneLanes.For(bone);
            boneParameterStatus = null;
        }
        else if (retargetBoneKeys)
        {
            boneParameterStatus = UiText.T("请确认要记录的通道已勾选。若模型缺少参考姿势，可关闭重定向后记录。",
                "Select channels to key. If the model has no rest pose, turn off retargeting to record.");
        }
    }

    private KeyframeInterpolationMode DrawBoneKeyOptions()
    {
        bool retargetBoneKeys = controller.RetargetNewBoneKeys;
        if (ImGui.Checkbox(UiText.T("跨体型重定向", "Retarget Across Body Types"), ref retargetBoneKeys))
            controller.RetargetNewBoneKeys = retargetBoneKeys;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("关键帧按目标角色骨长和参考姿势换算。", "Adapt keys to the destination bone length and rest pose."));
        ImGui.Checkbox(UiText.T("在此帧切换", "Cut at This Key", "このキーで切り替え"), ref cutBoneKey);
        return cutBoneKey ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth;
    }

    private bool InFaceWorkspace => state.BoneWorkspace && boneWorkspaceMode == BoneWorkspaceMode.Face;

    private static bool IsFineFaceBone(ActorBoneId bone) =>
        bone.Name is not ("j_kao" or "j_f_face") && ActorBoneGroups.Includes(ActorBoneGroup.Face, bone, "");

    private bool IsPoseJoint(ActorBoneId bone) =>
        state.BoneWorkspace && bone.Slot == ActorBoneSlot.Character && !(InFaceWorkspace && IsFineFaceBone(bone));

    private Quaternion ConstrainPoseRotation(ActorBoneId bone, Quaternion rotation)
    {
        if (!IsPoseJoint(bone) || boneRotationUnlocked) return Quaternion.Normalize(rotation);
        var limit = ActorJointLimits.For(bone);
        return limit.IsHinge ? Quaternion.Normalize(rotation) :
            limit.Constrain(PoseRotationReference(bone), Quaternion.Normalize(rotation));
    }

    private Quaternion PoseRotationReference(ActorBoneId bone) =>
        boneConstraintReference ??= controller.ReadSelectedActorBoneRest(bone)?.Rotation ?? boneQuaternion;

    private string BoneLabel(ActorBoneId bone) => BoneNames.Label(bone, state.BoneNameMode);

    private void SelectEditorBone(ActorBoneId bone)
    {
        if (state.BoneWorkspace && editorBone != bone) CancelBoneGizmo();
        if (editorBone != bone)
        {
            boneRead = false;
            boneConstraintReference = null;
            boneRotationUnlocked = true;
            bonePositionUnlocked = true;
            boneScaleUnlocked = true;
            keyBonePosition = keyBoneRotation = keyBoneScale = true;
            positionUndo = rotationUndo = scaleUndo = numericIkUndo = false;
        }
        controller.FocusBoneDraft(bone);
        boneIkTarget = null;
        numericIkChain = null;
        boneParameterStatus = null;
        editorBone = bone;
        state.SelectedBoneKey = null;
        loadedBoneKey = null;
        ReadEditorBone(bone);
    }

    private bool PreviewBoneParameters(ActorBoneId bone, ActorBoneAdjustment edit, ActorBoneRigIdentity? rig, bool remember)
    {
        if (controller.PreviewSelectedActorBone(bone, edit, mergeDraft: true, expectedRig: rig, remember: remember))
        {
            boneParameterStatus = null;
            return true;
        }
        return ReportFailedBoneEdit(bone);
    }

    private bool ReportFailedBoneEdit(ActorBoneId bone)
    {
        ReadEditorBone(bone);
        boneParameterStatus = UiText.T("此次调整未能应用，已保留上一次姿态。请检查固定点和当前骨骼。",
            "Edit could not be applied. The previous pose was kept. Check the pins and selected bone.",
            "調整を適用できなかったため直前のポーズを保持しました。固定点と選択ボーンを確認してください。");
        return false;
    }

    private void ShowEditedBoneRotation(ActorBoneId bone, Quaternion requested, ActorBoneRigIdentity? rig)
    {
        var displayed = requested;
        boneParameterStatus = null;
        if (rig is { } current && controller.SelectedBodyIkFkEditMode == BodyIkFkEditMode.KeepTargetsConstrained &&
            controller.SelectedBodyIkStatus == BodyIkStatus.Partial &&
            controller.ReadSelectedPoseRotation(bone, current) is { } visible &&
            !TimelineController.FkRotationsMatch(requested, visible))
        {
            displayed = visible;
            boneParameterStatus = UiText.T("固定点限制了本次旋转，已显示实际角度。",
                "The pins limited this rotation. The controls show the applied angle.",
                "固定点によって回転が制限されました。適用された角度を表示しています。");
        }
        if (boneRead && displayed == boneQuaternion) return;
        boneQuaternion = displayed;
        boneRotation = BoneEulerDegrees(displayed, boneRead ? boneRotation : null);
    }

    private void ReadEditorBone(ActorBoneId bone)
    {
        var previousRig = boneParameterRig;
        Vector3? previousAngles = boneRead ? boneRotation : null;
        boneRead = false;
        if (!controller.TryReadSelectedBoneRig(bone, out boneParameterRig)) return;
        ActorBoneAdjustment? transform = IsPoseJoint(bone) ? controller.ReadSelectedPoseTransform(bone, boneParameterRig) :
            controller.TryReadSelectedActorBone(bone, out var raw) ? raw : null;
        if (transform is not { } value) return;
        boneRead = true;
        bonePosition = value.Position ?? Vector3.Zero;
        boneQuaternion = value.Rotation ?? Quaternion.Identity;
        boneRotation = BoneEulerDegrees(boneQuaternion, previousRig == boneParameterRig ? previousAngles : null);
        boneScale = value.Scale ?? Vector3.One;
    }

    private void LoadBoneKey(ActorBoneId bone, ActorBoneKeyframe key)
    {
        loadedBoneKey = key.Id;
        controller.FocusBoneDraft(bone);
        boneIkTarget = null;
        ReadEditorBone(bone);
        var value = key.ValueFor(key.SourceRest.HasValue ? controller.ReadSelectedActorBoneRest(bone) : null);
        keyBonePosition = value.Position.HasValue;
        keyBoneRotation = value.Rotation.HasValue;
        keyBoneScale = value.Scale.HasValue;
        cutBoneKey = key.Interpolation == KeyframeInterpolationMode.Cut;
        if (IsPoseJoint(bone) && boneRead) return;
        if (value.Position is { } position) bonePosition = position;
        if (value.Rotation is { } rotation)
        {
            boneQuaternion = rotation;
            boneRotation = BoneEulerDegrees(rotation, boneRead ? boneRotation : null);
        }
        if (value.Scale is { } scale) boneScale = scale;
        boneRead = true;
    }

    private ActorBoneAdjustment ReadBoneEditorValue() =>
        new(keyBonePosition ? bonePosition : null, keyBoneRotation ? boneQuaternion : null,
            keyBoneScale ? Vector3.Clamp(boneScale, new Vector3(.001f), new Vector3(100)) : null);

    // System.Numerics composes yaw(Y), pitch(X), roll(Z). Both Euler branches describe the same rotation.
    private static Vector3 BoneEulerDegrees(Quaternion rotation, Vector3? previous)
    {
        double x = rotation.X, y = rotation.Y, z = rotation.Z, w = rotation.W;
        double norm = x * x + y * y + z * z + w * w;
        if (!double.IsFinite(norm) || norm < 1e-8) return previous ?? Vector3.Zero;
        const double degrees = 180 / Math.PI;
        double sinPitch = 2 * (w * x - y * z);
        double yawSin = 2 * (w * y + x * z), yawCos = norm - 2 * (x * x + y * y);
        double cosPitch = Math.Sqrt(yawSin * yawSin + yawCos * yawCos);
        if (cosPitch <= norm * 1e-6)
        {
            // At +90 the observable angle is yaw - roll. At -90 it is yaw + roll.
            float sign = sinPitch < 0 ? -1 : 1;
            float combined = (float)(2 * Math.Atan2(y, w) * degrees);
            if (previous is not { } last) return new(sign * 90, Near(combined, 0), 0);
            float change = MathF.IEEERemainder(combined - (last.Y - sign * last.Z), 360);
            return new(Near(sign * 90, last.X), last.Y + change / 2, last.Z - sign * change / 2);
        }
        var canonical = new Vector3((float)(Math.Atan2(sinPitch, cosPitch) * degrees),
            (float)(Math.Atan2(yawSin, yawCos) * degrees),
            (float)(Math.Atan2(2 * (w * z + x * y), norm - 2 * (x * x + z * z)) * degrees));
        if (previous is not { } reference) return canonical;
        var first = Nearest(canonical, reference);
        var second = Nearest(new(180 - canonical.X, canonical.Y + 180, canonical.Z + 180), reference);
        return Vector3.DistanceSquared(first, reference) <= Vector3.DistanceSquared(second, reference) ? first : second;

        static float Near(float angle, float anchor) => anchor + MathF.IEEERemainder(angle - anchor, 360);
        static Vector3 Nearest(Vector3 value, Vector3 anchor) =>
            new(Near(value.X, anchor.X), Near(value.Y, anchor.Y), Near(value.Z, anchor.Z));
    }

    private bool DrawBoneChannel(string label, ref bool enabled, ref Vector3 value, float step, ref bool undoCaptured,
        bool slider = false)
    {
        ImGui.PushID(boneParameterRig.GetHashCode());
        ImGui.PushID(label);
        ImGui.Checkbox(UiText.T("打帧", "Key"), ref enabled);
        ImGui.SameLine();
        ImGui.TextUnformatted(label);
        var io = ImGui.GetStyle();
        float fieldWidth = Math.Max(1, (ImGui.GetContentRegionAvail().X - io.ItemSpacing.X * 5 -
            ImGui.CalcTextSize("X").X * 3) / 3);
        bool changed = false;
        bool active = false;
        string[] axes = ["X", "Y", "Z"];
        Vector4[] colors = [new(.94f, .31f, .31f, 1), new(.35f, .78f, .4f, 1), new(.34f, .58f, .98f, 1)];
        for (int axis = 0; axis < 3; axis++)
        {
            if (axis != 0) ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(colors[axis], axes[axis]);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(fieldWidth);
            float component = GetAxis(value, axis);
            bool axisChanged = slider && !boneRotationUnlocked
                ? ImGui.SliderFloat("##axis" + axis, ref component, -180, 180, "%.1f°", ImGuiSliderFlags.AlwaysClamp)
                : ImGui.DragFloat("##axis" + axis, ref component, step, format: "%.3f");
            changed |= axisChanged;
            active |= ImGui.IsItemActive();
            if (ImGui.IsItemActivated()) undoCaptured = false;
            if (axisChanged) value = SetAxis(value, axis, component);
        }
        if (!active && !changed) undoCaptured = false;
        ImGui.PopID();
        ImGui.PopID();
        return changed;
    }

    private static float GetAxis(Vector3 value, int axis) => axis switch
    {
        0 => value.X,
        1 => value.Y,
        _ => value.Z,
    };

    private static Vector3 SetAxis(Vector3 value, int axis, float component) => axis switch
    {
        0 => new(component, value.Y, value.Z),
        1 => new(value.X, component, value.Z),
        _ => new(value.X, value.Y, component),
    };

}
