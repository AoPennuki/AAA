#nullable enable
using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private (string Entry, string? Key, float Time)? sceneEditGesture;
    private string? furnitureGroupDrag;
    private Vector3 sceneTrackOffset;

    private void DrawSceneObjectProperties()
    {
        if (controller.SelectedSceneObject is not { } entry) return;
        if (controller.SelectedScenePart is { } selectedPart)
        {
            DrawScenePartProperties(entry, selectedPart);
            return;
        }

        ImGui.PushID(entry.Id);
        if (entry.Kind != SceneObjectKind.ActorVfx)
        {
            ImGui.Checkbox(UiText.T("视口变换套件", "Viewport Transform Handles"), ref showSceneAxes);
            if (showSceneAxes) DrawRootSceneHandleMode(sceneObject: true);
            if (!entry.IsAssembly) DrawScenePathOptions(entry);
        }
        ImGui.TextUnformatted(DirectorSceneObjectTools.SceneObjectLabel(entry.Kind));
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("重置全部##reset_all", "Reset All##reset_all", "すべてリセット##reset_all")))
        {
            controller.ResetSceneObjectParameters(entry.Id, "all");
            ImGui.PopID();
            return;
        }
        string name = entry.Name;
        bool canRename = controller.CanRenameSceneObject(entry);
        ImGui.BeginDisabled(!canRename);
        if (ImGui.InputText(UiText.T("名称", "Name", "名前"), ref name, 128, ImGuiInputTextFlags.EnterReturnsTrue))
            controller.RenameSceneObject(entry, name);
        ImGui.EndDisabled();
        if (!canRename && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.T("当前房间由摆放者改名。退房后可编辑本地副本。", "The builder can rename this placement in this room. You can rename your local copy after leaving.", "このルームでは配置者が名前を変更できます。退出後はローカルの名前を変更できます。"));
        if (entry.Path.Length > 0) ImGui.TextWrapped(entry.Path);
        DrawEtheirysMaterialPause(entry);
        if (controller.CanUseAsSkyLayer(entry))
        {
            bool skyLayer = entry.UseAsSkyLayer;
            if (ImGui.Checkbox(UiText.T("作为自定义天空层", "Use as Custom Sky Layer", "カスタムの空のレイヤーに使用"), ref skyLayer))
                controller.SetSceneSkyLayer(entry, skyLayer);
        }
        if (entry.FurnitureGroupId is { } furnitureGroup)
        {
            if (showSceneAxes) ImGui.Checkbox(UiText.T("视口编辑整组", "Edit Group in Viewport"), ref state.EditFurnitureGroup);
            var groupCenter = controller.FurnitureGroupCenter(furnitureGroup);
            ImGui.BeginDisabled(controller.IsDirectorPlaying);
            if (ImGui.DragFloat3(UiText.T("整组家具位置", "Furniture group position"), ref groupCenter, .01f, 0f, 0f, "%.3f") &&
                controller.MoveFurnitureGroup(furnitureGroup, groupCenter, beginEdit: furnitureGroupDrag != furnitureGroup))
                furnitureGroupDrag = furnitureGroup;
            if (!ImGui.IsItemActive()) furnitureGroupDrag = null;
            ImGui.EndDisabled();
        }

        if (entry.Kind == SceneObjectKind.StaticVfx && controller.SuggestedVfxPlacement(entry.Path) == SceneObjectKind.ActorVfx)
        {
            ImGui.TextWrapped(UiText.T("此资源使用角色锚点。", "This effect uses an actor attachment.", "このエフェクトはキャラクターに接続します。"));
            if (ImGui.Button(UiText.T("切换为角色 VFX 并预览", "Use Actor VFX and preview", "キャラクターVFXに切り替えてプレビュー")))
                controller.PreviewSceneVfxOnActor(entry);
        }
        if (!entry.IsAssembly)
        {
            if (ImGui.Button(UiText.T("预览", "Preview", "プレビュー"))) controller.PreviewSceneObject(entry.Id, restart: true);
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("读取当前", "Read Current", "現在値を取得"))) controller.ReadSceneObject(entry.Id);
        }
        if (entry.Kind == SceneObjectKind.StaticVfx)
        {
            bool loop = entry.LoopStaticVfx;
            if (ImGui.Checkbox(UiText.T("循环重播", "Loop effect"), ref loop)) controller.SetStaticVfxLoop(entry, loop);
        }
        if (controller.SceneVfxStatus(entry) is { } effectStatus) ImGui.TextWrapped(effectStatus);
        if (entry.IsVfx && controller.ReadSceneVfxState(entry.Id) is { } native &&
            UiLayout.Header(UiText.T("原生 VFX 诊断", "Native VFX diagnostics"), initialOpen: false))
        {
            ImGui.TextWrapped($"Object 0x{native.ObjectAddress:X} · Resource 0x{native.ResourceAddress:X} · Load {native.LoadState?.ToString() ?? "–"}");
            ImGui.TextWrapped($"Flags 0x{native.ResourceFlags:X} · Job 0x{native.Job:X} · Scene 0x{native.SceneFlags:X}");
            ImGui.TextWrapped($"Alpha {native.Alpha?.ToString("0.###") ?? "–"} · Speed {native.Speed:0.###} · Starts {native.StartRequests}");
            if (entry.Kind == SceneObjectKind.ActorVfx)
                ImGui.TextWrapped($"Caster 0x{native.Caster:X} · Target 0x{native.Target:X}");
        }
        if (entry.Kind == SceneObjectKind.ActorVfx)
        {
            ImGui.TextDisabled(UiText.T("绑定锚点目前随角色和特效资源决定。", "The actor and effect asset determine the attachment anchor."));
            DrawSceneActorBinding(entry, caster: true);
            DrawSceneActorBinding(entry, caster: false);
        }

        if (entry.Kind != SceneObjectKind.ActorVfx && !controller.IsRoomSceneReplica(entry))
        {
            ImGui.BeginDisabled(controller.IsDirectorPlaying || controller.IsSceneVfxRecording);
            ImGui.InputFloat3(UiText.T("整体偏移 XYZ", "Whole Track Offset XYZ", "トラック全体のオフセット XYZ"),
                ref sceneTrackOffset);
            if (ImGui.SmallButton(UiText.T("应用偏移", "Apply Offset", "オフセットを適用")) &&
                controller.OffsetSceneObjectTracks(entry.Id, state.SelectedTimelineKeys, sceneTrackOffset))
                sceneTrackOffset = Vector3.Zero;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.T("平移框选物体的初始位置和全部变换关键帧。无框选时平移当前物体。",
                    "Translate the initial placement and all transform keys of the selected objects, or the current object.",
                    "選択したオブジェクトの初期位置と全キーフレームを移動します。選択がない場合は現在のオブジェクトに適用します。"));
            ImGui.EndDisabled();
        }

        if (controller.SelectedSceneTransformKeyId != null && ImGui.SmallButton(UiText.T("返回初始参数", "Initial Parameters", "初期パラメータ")))
            controller.SelectSceneObjectInitial();
        var frame = controller.SceneObjectEditorFrame(entry).Clone();
        var value = frame.Value;
        bool changed = false, beginEdit = false, active = false;
        void CollectEdit(bool edited)
        {
            active |= ImGui.IsItemActive();
            if (ImGui.IsItemActivated()) sceneEditGesture = null;
            if (!edited) return;
            var gesture = (entry.Id, controller.SelectedSceneTransformKeyId, controller.DirectorCurrentTime);
            beginEdit |= sceneEditGesture != gesture;
            sceneEditGesture = gesture;
            changed = true;
        }

        if (entry.Kind != SceneObjectKind.ActorVfx)
        {
            var position = value.Position;
            CollectEdit(ImGui.DragFloat3(UiText.T("位置", "Position", "位置"), ref position, .01f));
            value.Position = position;
            var angles = RootRotationToEulerDegrees(value.Rotation);
            bool rotated = ImGui.DragFloat3(UiText.T("旋转 XYZ", "Rotation XYZ", "回転 XYZ"), ref angles, .1f);
            CollectEdit(rotated);
            if (rotated) value.Rotation = Quaternion.CreateFromYawPitchRoll(angles.Y * MathF.PI / 180f, angles.X * MathF.PI / 180f, angles.Z * MathF.PI / 180f);
            if (!entry.IsLight)
            {
                var scale = value.Scale;
                CollectEdit(ImGui.DragFloat3(UiText.T("缩放", "Scale", "スケール"), ref scale, .01f, .001f, 1000f));
                value.Scale = Vector3.Clamp(scale, new Vector3(.001f), new Vector3(1000));
            }
            bool visible = frame.Visible;
            CollectEdit(ImGui.Checkbox(UiText.T("显示", "Visible", "表示"), ref visible));
            frame.Visible = visible;
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.T("重置变换##reset_transform", "Reset Transform##reset_transform", "変形をリセット##reset_transform")))
            {
                controller.ResetSceneObjectParameters(entry.Id, "transform");
                ImGui.PopID();
                return;
            }
        }

        if (entry.Kind is SceneObjectKind.StaticVfx or SceneObjectKind.ActorVfx)
        {
            float speed = frame.Speed;
            CollectEdit(ImGui.DragFloat(UiText.T("速度", "Speed", "速度"), ref speed, .01f, 0, 8));
            frame.Speed = Math.Clamp(speed, 0f, 8f);
        }
        if (entry.IsLight)
        {
            var color = new Vector3(value.Color.X, value.Color.Y, value.Color.Z);
            CollectEdit(ImGui.ColorEdit3(UiText.T("灯光颜色", "Light Color", "照明色"), ref color, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr));
            value.Color = new Vector4(color, 1);
            float intensity = frame.LightIntensity;
            CollectEdit(ImGui.DragFloat(UiText.T("灯光强度", "Light Intensity", "照明の強さ"), ref intensity, .05f, 0, 100));
            frame.LightIntensity = Math.Clamp(intensity, 0, 100);
            float range = frame.LightRange;
            CollectEdit(ImGui.DragFloat(UiText.T("照射范围", "Light Range", "照明の範囲"), ref range, .05f, .01f, 200));
            frame.LightRange = Math.Clamp(range, .01f, 200);
            if (entry.Kind == SceneObjectKind.SpotLight)
            {
                float angle = frame.LightAngle;
                CollectEdit(ImGui.DragFloat(UiText.T("光束角度", "Beam Angle", "照射角度"), ref angle, .1f, 1, 179));
                frame.LightAngle = Math.Clamp(angle, 1, 179);
            }
            DrawAdvancedLightSettings(entry, frame, CollectEdit);
            if (ImGui.SmallButton(UiText.T("重置灯光参数##reset_light", "Reset Light##reset_light", "照明をリセット##reset_light")))
            {
                controller.ResetSceneObjectParameters(entry.Id, "light");
                ImGui.PopID();
                return;
            }
        }

        if (entry.Kind == SceneObjectKind.StaticVfx)
        {
            var color = value.Color;
            CollectEdit(ImGui.ColorEdit4(UiText.T("颜色", "Color", "色"), ref color));
            value.Color = color;
            var intensity = frame.Intensity;
            CollectEdit(ImGui.DragFloat3(UiText.T("强度", "Intensity", "強度"), ref intensity, .01f, 0, 10));
            frame.Intensity = Vector3.Clamp(intensity, Vector3.Zero, new Vector3(10));
        }
        if (entry.IsVfx && ImGui.SmallButton(UiText.T("重置 VFX 参数##reset_vfx", "Reset VFX Parameters##reset_vfx", "VFXパラメータをリセット##reset_vfx")))
        {
            controller.ResetSceneObjectParameters(entry.Id, "vfx");
            ImGui.PopID();
            return;
        }
        frame.Value = value;
        bool cut = frame.Interpolation == KeyframeInterpolationMode.Cut;
        CollectEdit(ImGui.Checkbox(UiText.T("在此帧切换", "Cut at This Key", "このキーで切り替え"), ref cut));
        frame.Interpolation = cut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth;
        if (changed) controller.UpdateSceneObjectFrame(entry, frame, beginEdit);
        if (!active) sceneEditGesture = null;

        string addKey = entry.IsLight ? UiText.T("添加灯光关键帧", "Add Light Keyframe", "照明キーを追加") : entry.IsVfx
            ? UiText.T("添加参数帧", "Add Parameter Key", "パラメータキーを追加")
            : UiText.T("添加变换帧", "Add Transform Key", "変形キーを追加");
        if (ImGui.Button(addKey)) controller.AddSceneObjectKey(entry.Id);
        if (entry.IsVfx)
        {
            if (ImGui.Button(UiText.T("添加开始事件", "Add Start Cue", "開始イベントを追加"))) controller.AddSceneObjectKey(entry.Id, cue: true);
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("添加停止事件", "Add Stop Cue", "停止イベントを追加"))) controller.AddSceneObjectKey(entry.Id, cue: true, start: false);
        }
        if (controller.ScenePlacementStatus(entry) is { } placement) ImGui.TextWrapped(placement);
        ImGui.PopID();
    }

    private (string Owner, string Part, float Time, int LastFrame)? partEdit;

    private void DrawScenePartProperties(SceneObjectEntry entry, SceneObjectPart part)
    {
        ImGui.PushID(part.Id);
        ImGui.TextUnformatted(entry.Name);
        ImGui.TextUnformatted(System.IO.Path.GetFileNameWithoutExtension(part.Path));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(part.Path);
        if (ImGui.SmallButton(UiText.T("返回整组", "Select Whole Group")))
        {
            controller.SelectScenePart(null);
            state.ActiveTimelineTrack = "scene-transform";
            ImGui.PopID();
            return;
        }

        ImGui.BeginDisabled(controller.IsDirectorPlaying || controller.IsRoomSceneReplica(entry));
        var frame = controller.ScenePartEditorFrame().Clone();
        var value = frame.Value;
        var position = value.Position;
        bool edited = ImGui.DragFloat3(UiText.T("局部位置偏移", "Local Position Offset"), ref position, .01f);
        bool active = ImGui.IsItemActive();
        value.Position = position;
        var angles = RootRotationToEulerDegrees(value.Rotation);
        if (ImGui.DragFloat3(UiText.T("局部旋转偏移", "Local Rotation Offset"), ref angles, .1f))
        {
            const float radians = MathF.PI / 180f;
            value.Rotation = Quaternion.CreateFromYawPitchRoll(angles.Y * radians, angles.X * radians, angles.Z * radians);
            edited = true;
        }
        var scale = value.Scale;
        active |= ImGui.IsItemActive();
        edited |= ImGui.DragFloat3(UiText.T("局部缩放倍率", "Local Scale Multiplier"), ref scale, .01f, .001f, 1000f);
        active |= ImGui.IsItemActive();
        value.Scale = Vector3.Clamp(scale, new Vector3(.001f), new Vector3(1000));
        frame.Value = value;
        int tick = ImGui.GetFrameCount();
        if (partEdit is { } previous && (previous.Owner != entry.Id || previous.Part != part.Id ||
            previous.Time != controller.DirectorCurrentTime || previous.LastFrame < tick - 1)) partEdit = null;
        if (edited)
        {
            controller.SetScenePartKey(frame, beginEdit: partEdit == null);
            partEdit = (entry.Id, part.Id, controller.DirectorCurrentTime, tick);
        }
        else if (active && partEdit is { } held) partEdit = (held.Owner, held.Part, held.Time, tick);
        if (!active) partEdit = null;

        if (ImGui.Button(UiText.T("添加部件关键帧", "Add Part Keyframe")))
            controller.AddScenePartKey();
        ImGui.SameLine();
        ImGui.BeginDisabled(controller.SelectedScenePartKeys.Count == 0);
        if (ImGui.SmallButton(UiText.T("清空部件轨道", "Clear Part Track")))
        {
            controller.ClearSelectedScenePartTrack();
            state.ClearTimelineKeySelection();
        }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        ImGui.PopID();
    }

    private void DrawSceneActorBinding(SceneObjectEntry entry, bool caster)
    {
        string? selected = caster ? entry.CasterActorId : entry.TargetActorId;
        int savedSlot = caster ? entry.CasterActorSlot : entry.TargetActorSlot;
        string fallback = caster ? UiText.T("本地玩家", "Local Player", "自キャラクター") : UiText.T("同施放者", "Same as Caster", "発生元と同じ");
        string title = caster ? UiText.T("施放者", "Caster") : UiText.T("目标", "Target", "ターゲット");
        var actor = controller.ActorWorkspaceEntries.FirstOrDefault(x => x.Id == selected);
        string preview = actor?.DisplayName ?? (selected != null || savedSlot > 0 ? UiText.T("未绑定", "Unbound", "未割り当て") : fallback);
        if (!ImGui.BeginCombo(title, preview)) return;
        if (ImGui.Selectable(fallback, selected == null && savedSlot == 0)) controller.SetSceneVfxActor(entry, null, caster);
        foreach (var candidate in controller.ActorWorkspaceEntries)
            if (ImGui.Selectable(candidate.DisplayName + "##" + candidate.Id, selected == candidate.Id))
                controller.SetSceneVfxActor(entry, candidate.Id, caster);
        ImGui.EndCombo();
    }
}
