#nullable enable
using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private enum BoneWorkspaceMode { Move, Rotate, Face }

    private BoneWorkspaceMode boneWorkspaceMode;
    private ActorBoneId? bodyEditorBone, faceEditorBone;
    private static readonly BodyEffector[] bodyEffectors =
        [BodyEffector.LeftHand, BodyEffector.RightHand, BodyEffector.LeftFoot, BodyEffector.RightFoot];
    private bool leftElbowUndo, rightElbowUndo, leftKneeUndo, rightKneeUndo;
    private Action? confirmDeleteNativeBoneCache;
    private bool confirmReplaceRenderedTake;
    private double nextBoneListRefresh;
    private string? bodyStatus;

    internal void OpenBoneWorkspace(bool fromBodyTimeline = false)
    {
        showBoneOverlay = true;
        SetBoneWorkspaceMode(fromBodyTimeline ? BoneWorkspaceMode.Rotate : BoneWorkspaceMode.Move);
        nextBoneListRefresh = 0;
    }

    internal void DrawBoneWorkspace()
    {
        var actor = controller.SelectedActorWorkspaceEntry;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##bone_workspace_actor", actor?.DisplayName ?? UiText.T("选择角色", "Select Actor", "キャラクターを選択")))
        {
            foreach (var candidate in controller.ActorWorkspaceEntries)
                if (ImGui.Selectable(candidate.DisplayName + "##" + candidate.Id, actor?.Id == candidate.Id))
                    controller.SelectActorWorkspaceEntry(candidate.Id);
            ImGui.EndCombo();
        }
        if (ImGui.SmallButton(UiText.T("当前目标", "Current Target", "現在のターゲット")))
            controller.AddCurrentTargetWorkspaceEntry();
        if (controller.SelectedActorWorkspaceEntry is not { } selected)
        {
            DrawBoneWorkspaceModeButtons();
            if (boneWorkspaceMode == BoneWorkspaceMode.Rotate) DrawNativeBoneCacheControls();
            return;
        }
        PrepareBoneEditor(selected);
        if (!DrawBoneSceneToggle())
        {
            DrawBoneWorkspaceModeButtons();
            if (boneWorkspaceMode == BoneWorkspaceMode.Rotate) DrawNativeBoneCacheControls();
            return;
        }
        bool freeCamera = controller.IsCameraFreeCamEnabled;
        if (ImGui.Checkbox(UiText.T("自由相机", "Free Camera", "フリーカメラ"), ref freeCamera))
            window.TryUiAction(() => controller.SetCameraFreeCamEnabled(freeCamera));
        if (controller.IsCameraFreeCamEnabled) window.DrawFreeCameraCharacterLock();
        if (state.SelectedBoneKey is { } key && key.RoleId == selected.Id)
        {
            bool faceKey = ActorBoneLanes.For(key.Bone) == ActorBoneLanes.Face;
            if (faceKey != InFaceWorkspace)
            {
                SetBoneWorkspaceMode(faceKey ? BoneWorkspaceMode.Face : BoneWorkspaceMode.Rotate);
                state.SelectedBoneKey = key;
            }
        }

        if (ImGui.SmallButton(UiText.T("还原身体", "Reset Body", "身体をリセット")))
            ResetWorkspacePose(ActorBoneLanes.Body);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("清除当前角色的 IK 固定点和身体关节预览。", "Clear IK pins and body joint preview edits for this actor."));
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("还原面部", "Reset Face", "表情をリセット")))
            ResetWorkspacePose(ActorBoneLanes.Face);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("清除当前角色的表情滑块和面部骨骼预览。", "Clear facial slider and bone preview edits for this actor."));
        if (boneWorkspaceMode == BoneWorkspaceMode.Move)
        {
            ImGui.SameLine();
            bool recordDisabled = !controller.IsActorPoseRecording && !controller.CanRecordSelectedSolvedPose;
            if (recordDisabled) ImGui.BeginDisabled();
            if (ImGui.SmallButton(controller.IsActorPoseRecording
                    ? UiText.T("停止 IK/FK 关键帧录制", "Stop IK/FK Key Recording", "IK/FKキー記録停止")
                    : UiText.T("录制 IK/FK 关键帧", "Record IK/FK Keyframes", "IK/FKキーフレーム記録")))
            {
                if (controller.IsActorPoseRecording) controller.StopActorPoseRecord();
                else controller.StartSolvedPoseRecord();
            }
            if (recordDisabled) ImGui.EndDisabled();
            if (controller.IsActorPoseRecording && ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("按动画时间采样当前 IK/FK 求解后的骨骼姿态，可与动画 ID 同步录制。",
                    "Samples the solved IK/FK bone pose on the animation clock alongside native animation IDs."));
            if (controller.IsNativeBoneRecording)
                ImGui.TextDisabled(UiText.T("原始骨骼参数录制进行中，停止后才能录制 IK/FK 关键帧。",
                    "Stop raw bone parameter recording before recording solved IK/FK keys."));
        }

        ImGui.Separator();
        DrawBoneWorkspaceModeButtons();
        if (InFaceWorkspace)
        {
            if (ImGui.Checkbox(UiText.T("启用面部滑块", "Enable Facial Sliders", "表情スライダーを有効化"), ref faceSlidersEnabled))
            {
                CancelBoneGizmo();
                faceControlEdit = null;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("启用时隐藏画面上的面部骨骼点。", "Hide facial bone markers while using the sliders."));
            if (faceSlidersEnabled)
            {
                DrawFaceController();
                DrawBoneLaneArchiveButtons(selected, ActorBoneLanes.Face);
                return;
            }
        }
        DrawActorBoneEditor(selected, workspace: true);
        if (boneWorkspaceMode == BoneWorkspaceMode.Move) DrawHandPoseControls(selected);
        DrawBoneLaneArchiveButtons(selected, ActorBoneLanes.Body);
        // Final bone capture belongs to the Bone Parameters workspace, not IK Move.
        if (boneWorkspaceMode == BoneWorkspaceMode.Rotate)
        {
            bool appendBoneTake = controller.NativeBoneRecordAppendAfterExisting;
            ImGui.BeginDisabled(controller.IsNativeBoneRecording);
            if (ImGui.Checkbox(UiText.T("追加到已有 Take 末尾", "Append After Existing Takes", "既存Takeの後に追加"), ref appendBoneTake))
                controller.NativeBoneRecordAppendAfterExisting = appendBoneTake;
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("关闭时按当前导演播放头对齐，便于和根位移及动画 ID 同步。若与已有渲染 Take 重叠，导入会拒绝并保留素材。开启后将录制起点放到已有渲染 Take 末尾。",
                    "Off aligns the take with the current director playhead for root-motion and animation-ID sync. Overlapping rendered takes are rejected. On places it after existing rendered takes.",
                    "オフはディレクタープレイヘッドに合わせてルート移動とアニメーションIDに同期します。既存Takeと重なる場合はインポートを拒否します。オンは既存Takeの末尾に追加します。"));
            ImGui.BeginDisabled(!controller.CanRecordNativeBoneTrack && !controller.IsNativeBoneRecording);
            if (ImGui.Button(controller.IsNativeBoneRecording
                    ? UiText.T("停止骨骼参数录制", "Stop Bone Parameter Recording", "骨パラメータ記録停止")
                    : UiText.T("录制骨骼参数", "Record Bone Parameters", "骨パラメータを記録")))
            {
                if (controller.IsNativeBoneRecording) controller.StopNativeBoneRecordNonBlocking();
                else controller.StartNativeBoneRecord();
            }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("逐帧采集所有有效骨骼最终局部 P/R/S，包含动画 ID 与当前 IK/FK 修改后的结果；根位移不在此轨道。",
                    "Samples final local P/R/S per frame after animation IDs and current IK/FK edits. Root motion stays on its separate track."));
            if (controller.IsActorPoseRecording)
                ImGui.TextDisabled(UiText.T("IK/FK 关键帧录制进行中，停止后才能采集原始骨骼参数。",
                    "Stop solved IK/FK key recording before capturing raw bone parameters."));
            DrawNativeBoneCacheControls();
            DrawBoneLaneArchiveButtons(selected, ActorBoneLanes.Rendered);
            DrawRenderedTrackControls(selected);
        }
    }

    private void DrawNativeBoneCacheControls()
    {
        if (!string.IsNullOrEmpty(controller.NativeBoneRecordStatus)) ImGui.TextWrapped(controller.NativeBoneRecordStatus);
        if (!string.IsNullOrEmpty(controller.NativeBoneRecordCachePath)) ImGui.TextWrapped(controller.NativeBoneRecordCachePath);
        ImGui.BeginDisabled(controller.IsNativeBoneRecording || controller.IsNativeBoneRecordConversionRunning ||
            controller.IsNativeBoneRecordStopFinalizing || controller.IsNativeBoneRecordCacheDeletionRunning);
        if (ImGui.Button(UiText.T("载入骨骼缓存", "Load Bone Cache", "骨キャッシュを読み込む")))
            window.OpenLoadFile(UiText.T("载入原始骨骼参数缓存", "Load Raw Bone Parameter Cache", "元骨パラメータキャッシュを読み込む"),
                ".aablog", controller.NativeBoneRecordCacheDirectory,
                path => TryNativeBoneCaptureAction(() => controller.LoadNativeBoneRecordCache(path)));
        ImGui.EndDisabled();
        ImGui.BeginDisabled(!controller.CanConvertNativeBoneRecord);
        if (ImGui.Button(UiText.T("转换缓存为 .garender", "Convert Cache to .garender", "キャッシュを.garenderに変換")))
        {
            string suggested = Path.ChangeExtension(controller.NativeBoneRecordCachePath, ".garender");
            window.OpenSaveFile(UiText.T("保存渲染结果存档", "Save Rendered Result Archive", "レンダー結果を保存"),
                ".garender", suggested, path => TryNativeBoneCaptureAction(() => controller.StartNativeBoneRecordConversion(path)));
        }
        ImGui.EndDisabled();
        if (controller.IsNativeBoneRecordConversionRunning)
        {
            ImGui.TextDisabled($"{controller.NativeBoneRecordConversionStage} {controller.NativeBoneRecordConversionProgress}%");
            ImGui.ProgressBar(controller.NativeBoneRecordConversionProgress / 100f, new Vector2(-1, 0));
            if (ImGui.Button(UiText.T("取消转换", "Cancel Conversion", "変換をキャンセル")))
                controller.CancelNativeBoneRecordConversion();
        }
        var importState = controller.NativeBoneRecordImportState;
        bool importReady = importState is NativeBoneArchiveImportState.Verified or NativeBoneArchiveImportState.Recovered;
        ImGui.BeginDisabled(!importReady);
        if (ImGui.Button(importState switch
            {
                NativeBoneArchiveImportState.Verified => UiText.T("导入已验证存档", "Import Verified Archive", "検証済みアーカイブを読み込む"),
                NativeBoneArchiveImportState.Recovered => UiText.T("导入恢复存档", "Import Recovered Archive", "復元アーカイブを読み込む"),
                _ => UiText.T("导入渲染存档", "Import Rendered Archive", "レンダーアーカイブを読み込む"),
            }))
            TryNativeBoneCaptureAction(controller.ImportNativeBoneRecordArchive);
        ImGui.EndDisabled();
        if (!importReady)
        {
            ImGui.TextWrapped(importState switch
            {
                NativeBoneArchiveImportState.Recording => UiText.T("停止骨骼参数录制后可导入", "Stop recording bone parameters to import", "骨パラメータ記録の停止後に読み込めます"),
                NativeBoneArchiveImportState.FinishingCapture => UiText.T("等待骨骼缓存写入完成", "Wait for the bone cache to finish saving", "骨キャッシュの保存完了を待ってください"),
                NativeBoneArchiveImportState.Converting => UiText.T("转换与验证完成后可导入", "Import becomes available after conversion and verification", "変換と検証の完了後に読み込めます"),
                NativeBoneArchiveImportState.SelectActor => UiText.T("选择要导入的角色", "Select an actor to import into", "読み込み先のキャラクターを選択してください"),
                NativeBoneArchiveImportState.WrongActor => UiText.T("选择录制时的角色", "Select the actor used for recording", "記録時のキャラクターを選択してください"),
                NativeBoneArchiveImportState.PreviewDisabled => UiText.T("启用普通场景预览以校验角色骨架", "Enable outside-GPose preview to validate the skeleton", "通常フィールドでのプレビューを有効にして骨格を検証してください"),
                NativeBoneArchiveImportState.ArchiveChanged => UiText.T("输出存档已移动或更改，请重新转换", "The output archive was moved or changed. Convert the cache again", "出力アーカイブが移動または変更されました。もう一度変換してください"),
                _ => UiText.T("先将骨骼缓存转换为 .garender", "Convert the bone cache to .garender first", "先にキャッシュを.garenderに変換してください"),
            });
        }
        ImGui.BeginDisabled(!controller.CanDeleteNativeBoneRecordCache);
        if (ImGui.Button(controller.IsNativeBoneRecordCacheDeletionRunning
                ? UiText.T("正在删除缓存…", "Deleting Cache...", "キャッシュを削除中...")
                : UiText.T("删除原始缓存", "Delete Raw Cache", "元キャッシュを削除")))
        {
            if (controller.NativeBoneRecordCacheVerified)
                TryNativeBoneCaptureAction(() => controller.StartDeleteNativeBoneRecordCache());
            else
            {
                TryNativeBoneCaptureAction(() =>
                {
                    confirmDeleteNativeBoneCache = controller.PrepareNativeBoneCacheDiscard();
                    ImGui.OpenPopup("delete_unverified_bone_cache");
                });
            }
        }
        ImGui.EndDisabled();
        if (confirmDeleteNativeBoneCache is { } discard && ImGui.BeginPopupModal("delete_unverified_bone_cache", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped(UiText.T("该缓存还没有已验证的 .garender 存档。删除后将无法恢复这些原始采样。", 
                "This cache has no verified .garender archive. Deleting it permanently removes the original samples.",
                "このキャッシュには検証済み.garenderがありません。削除すると元のサンプルを復元できません。"));
            if (ImGui.Button(UiText.T("仍然删除", "Delete Anyway", "削除する")))
            {
                TryNativeBoneCaptureAction(discard);
                confirmDeleteNativeBoneCache = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル")))
            {
                confirmDeleteNativeBoneCache = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
    }

    private void DrawBoneLaneArchiveButtons(TimelineActorEntity actor, string lane)
    {
        string title = lane == ActorBoneLanes.Face
                ? UiText.T("面部存档", "Face Archive", "表情アーカイブ")
                : lane == ActorBoneLanes.Rendered
                    ? UiText.T("渲染结果 Take", "Rendered Result Take", "レンダー結果 Take")
                    : UiText.T("IK 姿态存档", "IK Pose Archive", "IKポーズアーカイブ");
        if (!UiLayout.Header(title, initialOpen: false)) return;
        string extension = lane == ActorBoneLanes.Face ? ".gaface" : lane == ActorBoneLanes.Rendered ? ".garender" : ".gaaik";
        string current = controller.DefaultBoneLaneProjectPath(actor.Id, lane);
        if (ImGui.SmallButton(UiText.T("保存", "Save", "保存")))
            window.OpenSaveFile(lane == ActorBoneLanes.Face ? UiText.T("保存面部存档", "Save Face Archive", "表情データを保存") :
                    lane == ActorBoneLanes.Rendered ? UiText.T("保存渲染结果 Take", "Save Rendered Take", "レンダー結果 Takeを保存") :
                    UiText.T("保存 IK 姿态存档", "Save IK Pose Archive", "IKポーズを保存"), extension, current,
                path => TryBoneLaneArchive(() => controller.SaveBoneLaneProject(actor.Id, path, lane)));
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("导入", "Import", "読み込む")))
            window.OpenLoadFile(lane == ActorBoneLanes.Face ? UiText.T("导入面部存档", "Import Face Archive", "表情データを読み込む") :
                    lane == ActorBoneLanes.Rendered ? UiText.T("导入渲染结果 Take", "Import Rendered Take", "レンダー結果 Takeを読み込む") :
                    UiText.T("导入 IK 姿态存档", "Import IK Pose Archive", "IKポーズを読み込む"), extension, current,
                path => TryBoneLaneArchive(() => controller.ImportBoneLaneProject(actor.Id, path, lane)));
        if (lane == ActorBoneLanes.Rendered)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.T("替换", "Replace", "置き換え")))
            {
                confirmReplaceRenderedTake = true;
                ImGui.OpenPopup("confirm_replace_rendered_take");
            }
            if (confirmReplaceRenderedTake && ImGui.BeginPopupModal("confirm_replace_rendered_take", ImGuiWindowFlags.AlwaysAutoResize))
            {
                ImGui.TextWrapped(UiText.T("替换会删除当前角色已有的全部渲染结果 Take。", "Replacing removes all rendered-result Takes on this actor."));
                if (ImGui.Button(UiText.T("选择文件并替换", "Choose File and Replace")))
                {
                    confirmReplaceRenderedTake = false;
                    ImGui.CloseCurrentPopup();
                    window.OpenLoadFile(UiText.T("替换渲染结果 Take", "Replace Rendered Result Take", "レンダー結果 Takeを置き換え"),
                        extension, current, path => TryBoneLaneArchive(() =>
                            controller.ImportBoneLaneProject(actor.Id, path, lane, replaceExisting: true)));
                }
                ImGui.SameLine();
                if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル")))
                {
                    confirmReplaceRenderedTake = false;
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }
        }
        if (!string.IsNullOrWhiteSpace(controller.ActorProjectStatus)) ImGui.TextWrapped(controller.ActorProjectStatus);
    }

    private void DrawRenderedTrackControls(TimelineActorEntity actor)
    {
        bool animationEnabled = controller.IsActorTrackEnabled(actor.Id, "anim") ||
            controller.IsActorTrackEnabled(actor.Id, "blend") || controller.IsActorTrackEnabled(actor.Id, "lip");
        if (ImGui.Button(animationEnabled
                ? UiText.T("停用动画/根位移", "Mute Animation / Root", "アニメーション・ルートを無効")
                : UiText.T("启用动画/根位移", "Enable Animation / Root", "アニメーション・ルートを有効")))
            controller.SetAnimationAndRootTracksEnabled(actor.Id, !animationEnabled);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("同时启用或停用动画 ID 与根位移轨道。", "Enable or mute animation IDs and actor root motion together."));
        ImGui.SameLine();
        bool editableBonesEnabled = controller.IsActorTrackEnabled(actor.Id, ActorBoneLanes.Body) ||
            controller.IsActorTrackEnabled(actor.Id, ActorBoneLanes.Face);
        if (ImGui.Button(editableBonesEnabled
                ? UiText.T("停用身体/面部轨道", "Mute Body/Face Tracks", "身体・顔トラックを無効")
                : UiText.T("启用身体/面部轨道", "Enable Body/Face Tracks", "身体・顔トラックを有効")))
            controller.SetEditableBoneTracksEnabled(actor.Id, !editableBonesEnabled);
    }

    private void TryBoneLaneArchive(Action action)
    {
        try { action(); }
        catch (Exception ex) { controller.SetActorProjectError("骨骼存档操作失败：" + ex.Message); }
    }

    private void TryNativeBoneCaptureAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { controller.SetNativeBoneRecordError("骨骼参数操作失败：" + ex.Message); }
    }

    private void ResetWorkspacePose(string lane)
    {
        CancelBoneGizmo();
        if (!controller.ResetBoneDraftLane(lane)) return;
        if (lane == ActorBoneLanes.Body)
        {
            boneIkTarget = null;
            numericIkChain = null;
            bodyStatus = null;
        }
        else
        {
            faceControlEdit = null;
            nextFaceProfileRefresh = 0;
        }
        if ((lane == ActorBoneLanes.Face) != InFaceWorkspace) return;
        boneRead = false;
        boneParameterStatus = null;
        boneHistoryRefreshFrame = ImGui.GetFrameCount() + 1;
    }

    internal void DrawBoneWorkspaceList()
    {
        if (controller.SelectedActorWorkspaceEntry is not { } actor ||
            !controller.IsBoneEditInGPose && !controller.AllowWorldBonePreview) return;

        PrepareBoneEditor(actor);
        if (InFaceWorkspace && faceSlidersEnabled) return;
        DrawBoneNameMode(UiText.T("原始", "Original", "元の名前"), BoneNameMode.Original);
        DrawBoneNameMode("CN", BoneNameMode.Chinese, continueRow: true);
        DrawBoneNameMode("EN", BoneNameMode.English, continueRow: true);
        DrawBoneNameMode("JP", BoneNameMode.Japanese, continueRow: true);
        DrawBoneFilters(faceOnly: boneWorkspaceMode == BoneWorkspaceMode.Face);

        RefreshWorkspaceBoneList();
        if (ImGui.BeginChild("##workspace_bones", Vector2.Zero))
        {
            int visible = 0;
            var pins = boneWorkspaceMode == BoneWorkspaceMode.Move ? controller.SelectedBodyIkTargets : null;
            foreach (var bone in listedBones)
            {
                if (!BoneMatchesFilter(bone)) continue;
                visible++;
                BodyEffector effector = default;
                bool hasIkTarget = boneWorkspaceMode == BoneWorkspaceMode.Move &&
                    ActorFullBodyIk.TryEffector(bone, out effector);
                float pinWidth = hasIkTarget
                    ? ImGui.CalcTextSize(UiText.T("解除", "Release", "解除")).X + ImGui.GetStyle().FramePadding.X * 2
                    : 0;
                float selectableWidth = hasIkTarget
                    ? Math.Max(1, ImGui.GetContentRegionAvail().X - pinWidth - ImGui.GetStyle().ItemSpacing.X)
                    : 0;
                if (ImGui.Selectable(BoneLabel(bone) + "##" + bone.Name + "_" + bone.Partial,
                    editorBone == bone, ImGuiSelectableFlags.None, new Vector2(selectableWidth, 0)))
                    SelectEditorBone(bone);
                if (state.BoneNameMode != BoneNameMode.Original && ImGui.IsItemHovered()) ImGui.SetTooltip(bone.Name);
                if (!hasIkTarget) continue;
                ImGui.SameLine();
                ImGui.PushID(bone.Name + "_" + bone.Partial);
                bool pinned = controller.IsBodyTargetExplicitlyPinned(effector);
                if (pinned) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
                string action = pinned
                    ? UiText.T("解除", "Release", "解除")
                    : UiText.T("固定", "Pin", "固定");
                if (ImGui.SmallButton(action + "##ik_pin")) ToggleBodyTargetPin(effector);
                if (pinned) ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(pinned
                        ? UiText.T("解除此关节的 IK 固定", "Release this joint's IK pin", "この関節のIK固定を解除")
                        : UiText.T("固定此关节的 IK 目标", "Pin this joint as an IK target", "この関節をIKターゲットに固定"));
                ImGui.PopID();
            }
            if (visible == 0) ImGui.TextWrapped(listedBones.Count == 0
                ? UiText.T("当前模型的骨骼尚未就绪", "The current model's bones are unavailable", "現在のモデルのボーンを取得できません")
                : UiText.T("当前筛选没有匹配的骨骼", "No bones match the current filter", "条件に一致するボーンがありません"));
        }
        ImGui.EndChild();
    }

    private static string BoneWorkspaceModeLabel(BoneWorkspaceMode mode) => mode switch
    {
        BoneWorkspaceMode.Move => UiText.T("IK 移动", "IK Move", "IK移動"),
        BoneWorkspaceMode.Rotate => UiText.T("骨骼参数", "Bone Parameters", "ボーンパラメータ"),
        _ => UiText.T("控制器", "Controller", "コントローラー"),
    };

    private static float BoneModeButtonWidth() =>
        Math.Max(UiLayout.ButtonLabelWidth(BoneWorkspaceModeLabel(BoneWorkspaceMode.Move)),
            Math.Max(UiLayout.ButtonLabelWidth(BoneWorkspaceModeLabel(BoneWorkspaceMode.Face)),
                UiLayout.ButtonLabelWidth(BoneWorkspaceModeLabel(BoneWorkspaceMode.Rotate))));

    private void DrawBoneWorkspaceModeButtons()
    {
        float available = ImGui.GetContentRegionAvail().X;
        float third = MathF.Floor((available - ImGui.GetStyle().ItemSpacing.X * 2) / 3);
        bool equalWidths = third >= BoneModeButtonWidth();
        DrawButton(BoneWorkspaceMode.Move);
        DrawButton(BoneWorkspaceMode.Rotate);
        DrawButton(BoneWorkspaceMode.Face);

        void DrawButton(BoneWorkspaceMode mode)
        {
            string label = BoneWorkspaceModeLabel(mode);
            float width = equalWidths ? third : Math.Min(available, UiLayout.ButtonLabelWidth(label));
            if (mode != BoneWorkspaceMode.Move) UiLayout.SameLineIfButtonFits(width);
            bool active = boneWorkspaceMode == mode;
            if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
            if (ImGui.Button(label, new Vector2(Math.Max(1, width), 0)))
                SetBoneWorkspaceMode(mode);
            if (active) ImGui.PopStyleColor();
        }
    }

    internal void DrawBoneWorkspaceModeOverlay(Vector2 origin, Vector2 size)
    {
        if (controller.SelectedActorWorkspaceEntry == null ||
            (!controller.IsBoneEditInGPose && !controller.AllowWorldBonePreview)) return;
        var style = ImGui.GetStyle();
        float resetWidth = ImGui.CalcTextSize(UiText.T("还原", "Reset", "リセット")).X + style.FramePadding.X * 2;
        float width = resetWidth + BoneModeButtonWidth() * 3 + style.ItemSpacing.X * 3 + style.WindowPadding.X * 2 + 3;
        float height = ImGui.GetFrameHeight() + style.WindowPadding.Y * 2;
        if (size.X < width + 8 || size.Y < height + 8) return;
        ImGui.SetNextWindowPos(origin + new Vector2(MathF.Round((size.X - width) / 2), size.Y - height - 8));
        ImGui.SetNextWindowSize(new Vector2(width, height));
        ImGui.SetNextWindowBgAlpha(.75f);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav;
        if (ImGui.Begin("##aaa_bone_workspace_modes", flags))
        {
            if (ImGui.Button(UiText.T("还原", "Reset", "リセット")))
                ResetWorkspacePose(InFaceWorkspace ? ActorBoneLanes.Face : ActorBoneLanes.Body);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(InFaceWorkspace
                    ? UiText.T("还原当前角色的面部姿态", "Restore this actor's face pose", "このキャラクターの顔ポーズを復元")
                    : UiText.T("还原当前角色的身体姿态", "Restore this actor's body pose", "このキャラクターの体ポーズを復元"));
            ImGui.SameLine();
            DrawBoneWorkspaceModeButtons();
        }
        ImGui.End();
    }

    private void SetBoneWorkspaceMode(BoneWorkspaceMode mode)
    {
        if (boneWorkspaceMode == mode) return;
        CancelBoneGizmo();
        bool wasFace = boneWorkspaceMode == BoneWorkspaceMode.Face;
        bool isFace = mode == BoneWorkspaceMode.Face;
        if (wasFace) faceEditorBone = editorBone;
        else bodyEditorBone = editorBone;
        boneWorkspaceMode = mode;
        state.ActiveTimelineTrack = isFace ? ActorBoneLanes.Face : ActorBoneLanes.Body;
        if (wasFace == isFace) return;
        faceControlEdit = null;
        nextFaceProfileRefresh = 0;
        boneSearch = "";
        editorBone = null;
        boneRead = false;
        boneConstraintReference = null;
        boneParameterStatus = null;
        loadedBoneKey = null;
        state.SelectedBoneKey = null;
        if ((isFace ? faceEditorBone : bodyEditorBone) is { } bone) SelectEditorBone(bone);
    }

    private void DrawBoneNameMode(string label, BoneNameMode mode, bool continueRow = false)
    {
        if (continueRow) UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth(label));
        bool active = state.BoneNameMode == mode;
        if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
        if (ImGui.SmallButton(label)) state.BoneNameMode = mode;
        if (active) ImGui.PopStyleColor();
    }

    private void DrawFullBodyTargets()
    {
        if (!UiLayout.Header("Full Body IK", initialOpen: true)) return;
        float savedThreshold = UiLayout.Current.BodyIkFollowThreshold;
        if (MathF.Abs(controller.BodyIkFollowThreshold - savedThreshold) > .0001f &&
            !controller.SetBodyIkFollowThreshold(savedThreshold))
            UiLayout.Current.BodyIkFollowThreshold = controller.BodyIkFollowThreshold;
        float threshold = controller.BodyIkFollowThreshold * 100;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##ik_follow_threshold", ref threshold, 30, 90,
            UiText.T("手脚联动阈值 %.0f%%", "Limb Follow Threshold %.0f%%", "手足の連動しきい値 %.0f%%")))
        {
            if (controller.SetBodyIkFollowThreshold(threshold / 100))
                UiLayout.Current.BodyIkFollowThreshold = controller.BodyIkFollowThreshold;
        }
        if (ImGui.IsItemDeactivatedAfterEdit()) UiLayout.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("肢体使用一定比例的关节活动范围后，才逐级带动肩部、躯干和骨盆。",
                "The shoulder, torso and pelvis follow progressively as the limb uses its available joint range."));
        int constraintMode = (int)controller.SelectedBodyIkConstraintMode;
        string[] constraintModes =
        [
            UiText.T("默认关节限制", "Default Joint Limits", "標準関節制限"),
            UiText.T("放宽关节限制", "Relaxed Joint Limits", "関節制限を緩和"),
            UiText.T("高自由度", "High Freedom", "高自由度"),
        ];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##ik_constraint_mode", ref constraintMode, constraintModes, constraintModes.Length) &&
            !controller.SetBodyIkConstraintMode((BodyIkConstraintMode)constraintMode))
            SetBodyStatus(false);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("只调整 IK 求解关节限制，不改变骨骼长度或 FK 编辑限制。",
                "Changes IK solver limits only. Bone lengths and FK edit limits remain separate.",
                "IKの関節制限のみ変更します。骨長とFK編集制限は別です。"));
        int fkEditMode = (int)controller.SelectedBodyIkFkEditMode;
        string[] fkEditModes =
        [
            UiText.T("FK 精调时释放冲突固定点", "Release Affected IK Pins for FK", "FK微調整時に対象の固定を解除"),
            UiText.T("保留固定点并受约束精调", "Keep IK Pins During FK Refinement", "固定を維持してFK微調整"),
        ];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##ik_fk_edit_mode", ref fkEditMode, fkEditModes, fkEditModes.Length))
            controller.SetBodyIkFkEditMode((BodyIkFkEditMode)fkEditMode);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("自由精调只释放包含当前骨骼的固定链；受约束精调保留固定点，并在求解成功后提交姿态。",
                "Free refinement releases only pins whose chains contain this bone. Constrained refinement keeps pins and commits only after a successful solve.",
                "自由な微調整ではこのボーンを含む固定チェーンのみ解除します。制約付き微調整では固定を維持し、解決成功後にポーズを反映します。"));
        if (ImGui.SmallButton(UiText.T("固定双脚", "Pin Feet", "両足を固定")))
            SetBodyStatus(controller.PinBothFeet());
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("单独固定双脚。选择其他关节不会自动创建固定点。", "Pin both feet explicitly. Selecting another joint does not create pins."));
        ImGui.SameLine();
        ImGui.BeginDisabled(controller.SelectedBodyIkTargets == null);
        if (ImGui.SmallButton(UiText.T("解除全部", "Release All", "すべての固定を解除")))
            SetBodyStatus(controller.ReleaseAllBodyTargets());
        ImGui.EndDisabled();
        var rig = controller.ReadSelectedBodyRig();
        if (rig != null)
        {
            if ((uint)rig.BodyRoot < (uint)rig.Joints.Length)
                DrawRootRotationButton(rig.Joints[rig.BodyRoot].Bone);
            DrawTargetButton(rig, new("n_hara"), UiText.T("骨盆", "Pelvis", "骨盤"));
            ImGui.SameLine();
            DrawTargetButton(rig, new("j_kosi"), UiText.T("腰", "Waist", "腰"));
            DrawTargetButton(rig, new("j_sebo_b"), UiText.T("胸", "Chest", "胸"));
            ImGui.SameLine();
            DrawTargetButton(rig, new("j_kubi"), UiText.T("颈", "Neck", "首"));
            ImGui.SameLine();
            DrawTargetButton(rig, new("j_kao"), UiText.T("头", "Head", "頭"));
            ImGui.SameLine();
            DrawTargetButton(rig, new("j_asi_a_l"), UiText.T("左髋", "Left Hip", "左股関節"));
            ImGui.SameLine();
            DrawTargetButton(rig, new("j_asi_a_r"), UiText.T("右髋", "Right Hip", "右股関節"));
        }
        foreach (var effector in bodyEffectors)
        {
            ImGui.PushID(effector.BoneName);
            if (rig != null) DrawTargetButton(rig, effector, EffectorLabel(effector));
            else ImGui.TextDisabled(EffectorLabel(effector));
            ImGui.SameLine();
            bool pinned = controller.IsBodyTargetExplicitlyPinned(effector);
            if (ImGui.SmallButton(pinned ? UiText.T("解除", "Release", "解除") : UiText.T("固定", "Pin", "固定")))
                ToggleBodyTargetPin(effector);
            ImGui.PopID();
        }
        var pins = controller.SelectedBodyIkTargets;
        if (pins != null && pins.Count > 0 &&
            UiLayout.Header(UiText.T("关节弯曲方向", "Joint Bend Direction", "関節の曲がる向き"), initialOpen: false))
        {
            if (pins.ContainsKey(BodyEffector.LeftHand))
                DrawElbowBend(BodyEffector.LeftHand, UiText.T("左肘", "Left Elbow", "左肘"), ref leftElbowUndo);
            if (pins.ContainsKey(BodyEffector.RightHand))
                DrawElbowBend(BodyEffector.RightHand, UiText.T("右肘", "Right Elbow", "右肘"), ref rightElbowUndo);
            if (pins.ContainsKey(BodyEffector.LeftFoot))
                DrawKneeBend(BodyEffector.LeftFoot, UiText.T("左膝", "Left Knee", "左膝"), ref leftKneeUndo);
            if (pins.ContainsKey(BodyEffector.RightFoot))
                DrawKneeBend(BodyEffector.RightFoot, UiText.T("右膝", "Right Knee", "右膝"), ref rightKneeUndo);
        }
        if (bodyStatus != null) ImGui.TextWrapped(bodyStatus);
        if (BodySolveMessage(controller.SelectedBodyIkStatus, controller.SelectedBodyIkError) is { } message) ImGui.TextWrapped(message);
    }

    private static string? BodySolveMessage(BodyIkStatus solveStatus, float error)
    {
        if (solveStatus != BodyIkStatus.Solved || error > .015f)
        {
            string status = solveStatus switch
            {
                BodyIkStatus.TargetLimited => UiText.T("目标已限制到可达范围", "Target limited to reachable range", "ターゲットを可動範囲内に制限しました"),
                BodyIkStatus.TargetConflict => UiText.T("目标与其他固定点冲突", "Target conflicts with other pins", "ターゲットが他の固定点と競合しています"),
                BodyIkStatus.Partial => UiText.T("姿态仅部分求解", "Pose solved partially", "ポーズは部分的に解決されました"),
                _ => UiText.T("IK 求解未完成", "IK solve did not complete", "IKの解決が完了しませんでした"),
            };
            return status + $" ({error:0.000})";
        }
        return null;
    }

    private void DrawRootRotationButton(ActorBoneId bone)
    {
        if (editorBone != bone && !controller.TryReadSelectedBoneRig(bone, out _))
        {
            ImGui.TextDisabled(UiText.T("根骨旋转", "Root Rotation", "ルートボーンの回転"));
            return;
        }
        bool selected = editorBone == bone;
        if (selected) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
        if (ImGui.SmallButton(UiText.T("根骨旋转", "Root Rotation", "ルートボーンの回転"))) SelectEditorBone(bone);
        if (selected) ImGui.PopStyleColor();
    }

    private void DrawTargetButton(BodyIkRig rig, BodyEffector goal, string label, BodyEffector? fallback = null)
    {
        if (!rig.Effectors.TryGetValue(goal, out int index) &&
            (fallback is not { } alternative || !rig.Effectors.TryGetValue(alternative, out index)))
        {
            ImGui.TextDisabled(label);
            return;
        }
        var bone = rig.Joints[index].Bone;
        if (editorBone != bone && !controller.TryReadSelectedBoneRig(bone, out _))
        {
            ImGui.TextDisabled(label);
            return;
        }
        bool selected = editorBone == bone;
        if (selected) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.26f, .47f, .58f, 1));
        if (ImGui.SmallButton(label)) SelectBodyTarget(bone);
        if (selected) ImGui.PopStyleColor();
    }

    private void SelectBodyTarget(ActorBoneId bone) => SelectEditorBone(bone);

    private void DrawKneeBend(BodyEffector foot, string label, ref bool undo)
    {
        if (controller.SelectedBodyIkTargets?.ContainsKey(foot) != true) return;
        ImGui.PushID(foot.BoneName);
        ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(-1);
        float degrees = controller.ReadKneeBend(foot);
        bool changed = ImGui.SliderFloat("##knee_bend", ref degrees, -60, 60, "%.0f°", ImGuiSliderFlags.AlwaysClamp);
        if (ImGui.IsItemActivated()) undo = false;
        if (changed && controller.SetKneeBend(foot, degrees, remember: !undo))
        {
            undo = true;
            bodyStatus = null;
        }
        if (!ImGui.IsItemActive()) undo = false;
        ImGui.PopID();
    }

    private void DrawElbowBend(BodyEffector hand, string label, ref bool undo)
    {
        if (controller.SelectedBodyIkTargets?.ContainsKey(hand) != true) return;
        ImGui.PushID(hand.BoneName);
        ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(-1);
        float degrees = controller.ReadElbowBend(hand);
        bool changed = ImGui.SliderFloat("##elbow_bend", ref degrees, -180, 180, "%.0f°", ImGuiSliderFlags.AlwaysClamp);
        if (ImGui.IsItemActivated()) undo = false;
        if (changed && controller.SetElbowBend(hand, degrees, remember: !undo))
        {
            undo = true;
            bodyStatus = null;
        }
        if (!ImGui.IsItemActive()) undo = false;
        ImGui.PopID();
    }

    private static string EffectorLabel(BodyEffector effector) => effector.BoneName switch
    {
        "j_te_l" => UiText.T("左手", "Left Hand", "左手"),
        "j_te_r" => UiText.T("右手", "Right Hand", "右手"),
        "j_asi_d_l" => UiText.T("左脚", "Left Foot", "左足"),
        _ => UiText.T("右脚", "Right Foot", "右足"),
    };

    private void SetBodyStatus(bool success) => bodyStatus = success ? null :
        UiText.T("当前模型的目标暂时不可用", "Targets are unavailable on this model");

    private void DrawFullBodyPosition(ActorBoneId bone, BodyEffector effector)
    {
        if (!controller.TryReadSelectedBoneRig(bone, out var rig) || !controller.ReadSelectedBodyTarget(bone, effector, out var position))
        {
            ImGui.TextDisabled(UiText.T("当前模型的 IK 目标暂不可用", "IK target unavailable on this model"));
            return;
        }

        ImGui.TextUnformatted(UiText.T("IK 移动目标 · 角色 XYZ", "IK Move Target · Actor XYZ", "IK移動先・キャラクター XYZ"));
        ImGui.PushID(rig.GetHashCode());
        ImGui.SetNextItemWidth(-1);
        bool changed = ImGui.DragFloat3("##full_body_target_xyz", ref position, .01f);
        if (ImGui.IsItemActivated())
        {
            numericIkRig = rig;
            numericIkUndo = false;
        }
        if (changed && numericIkRig == rig)
        {
            bool applied = controller.PreviewBodyGizmoEdit(bone, position, null, rig, remember: !numericIkUndo);
            numericIkUndo |= applied;
            SetBodyStatus(applied);
        }
        if (!ImGui.IsItemActive()) numericIkUndo = false;
        if (ImGui.IsItemDeactivatedAfterEdit()) controller.ReportBodyIkDrag(bone);
        ImGui.PopID();
        if (effector.IsLimb) return;
        bool pinned = controller.IsBodyTargetExplicitlyPinned(effector);
        if (ImGui.SmallButton(pinned ? UiText.T("解除当前固定点", "Release This Pin", "この固定を解除") : UiText.T("固定当前关节", "Pin This Joint", "この関節を固定")))
            ToggleBodyTargetPin(effector);
    }

    private void ToggleBodyTargetPin(BodyEffector effector)
    {
        bool pinned = controller.IsBodyTargetExplicitlyPinned(effector);
        SetBodyStatus(pinned ? controller.ReleaseBodyTarget(effector) : controller.PinBodyTarget(effector));
    }
}
