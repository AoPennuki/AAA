#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed class DirectorSceneObjectTools(TimelineController controller, PluginWindow window, DirectorConsoleState state)
{
    private static readonly SceneObjectKind[] WorldKinds = [SceneObjectKind.Model, SceneObjectKind.Prop, SceneObjectKind.Furniture];
    private static readonly SceneObjectKind[] LightKinds = [SceneObjectKind.PointLight, SceneObjectKind.SpotLight];
    private static readonly SceneObjectKind[] VfxKinds = [SceneObjectKind.StaticVfx, SceneObjectKind.ActorVfx];

    private WorldObjectSelector? worldResourcePicker;
    private VfxSelector? vfxResourcePicker;
    private PropSelector? propResourcePicker;
    private FurnitureSelector? furnitureResourcePicker;
    private SceneObjectKind addSceneKind = SceneObjectKind.Furniture;
    private bool automaticVfxPlacement;
    private string addScenePath = "";
    private string? addSceneDisplayName;
    private int propModel, propType, propVariant = 1;
    private string sceneObjectArchivePath = "";
    private string sceneObjectTrackArchivePath = "";
    private string? archiveStatus;
    private string? lastOpenedFurniturePaste;

    public void Draw()
    {
        if (UiLayout.Header(UiText.T("世界物体##tools_world_objects", "World Objects##tools_world_objects", "ワールドオブジェクト##tools_world_objects"), initialOpen: true))
        {
            DrawAddButton(vfx: false);
            DrawFurnitureCopy();
        }
        if (UiLayout.Header(UiText.T("VFX##tools_vfx", "VFX##tools_vfx"), initialOpen: true))
            DrawAddButton(vfx: true);
    }

    public void DrawObjectWorkspace()
    {
        DrawSection(vfx: false);
        DrawSection(vfx: true);
        DrawLighting();
        DrawSelectedTrackArchive();
    }

    private void DrawFurnitureCopy()
    {
        bool busy = controller.IsPastingFurniture;
        int count = controller.FurnitureBlueprintCount;
        ImGui.BeginDisabled(busy || !controller.IsFurnitureSceneReady);
        if (ImGui.SmallButton(UiText.T("复制房间家具", "Copy room furniture")))
            controller.RequestIndoorFurnitureCopy();
        ImGui.BeginDisabled(count == 0);
        if (ImGui.SmallButton(UiText.T("在当前位置粘贴", "Paste at player position")))
            controller.RequestIndoorFurniturePaste();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.T("以本地角色当前位置为整组中心，保留家具间距和朝向。",
                "Place the group at the local player, with furniture spacing and orientation preserved."));
        ImGui.EndDisabled();
        if (count > 0)
        {
            string clear = UiText.T($"清除暂存 ({count})", $"Clear copied layout ({count})");
            UiLayout.SameLineIfButtonFits(UiLayout.ButtonLabelWidth(clear));
            ImGui.BeginDisabled(busy);
            if (ImGui.SmallButton(clear))
                controller.RequestClearFurnitureBlueprint();
            ImGui.EndDisabled();
        }
        if (controller.FurnitureCopyStatus.Length != 0) ImGui.TextWrapped(controller.FurnitureCopyStatus);
        if (controller.LastPastedFurnitureId is { } id && id != lastOpenedFurniturePaste &&
            controller.SceneObjects.Any(entry => entry.Id == id))
        {
            lastOpenedFurniturePaste = id;
            SelectSceneObject(id, isLight: false);
            state.BoneWorkspace = false;
            state.RequestBoneWorkspaceOpen = false;
            state.EditFurnitureGroup = true;
        }
    }

    private void DrawSelectedTrackArchive()
    {
        if (controller.SelectedSceneObject is not { } entry) return;
        if (!UiLayout.Header(UiText.T("单对象轨道存档", "Single Object Track Archive", "オブジェクト軌道アーカイブ"), initialOpen: false)) return;
        ImGui.TextUnformatted(entry.Name);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("保存轨道", "Save Track", "トラックを保存")))
        {
            string path = sceneObjectTrackArchivePath.Length > 0 ? sceneObjectTrackArchivePath : DefaultTrackArchivePath(entry);
            window.OpenSaveFile(UiText.T("保存单对象轨道", "Save Single Object Track", "単一オブジェクトのトラックを保存"),
                ".gaobj", path, selected => SaveSceneObjectTrack(entry.Id, selected));
        }
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("导入轨道", "Import Track", "トラックを読み込み")))
            window.OpenLoadFile(UiText.T("导入单对象轨道", "Import Single Object Track", "単一オブジェクトのトラックを読み込み"),
                ".gaobj", sceneObjectTrackArchivePath.Length > 0 ? sceneObjectTrackArchivePath : DefaultTrackArchivePath(entry),
                selected => ImportSceneObjectTrack(entry.Id, selected));
        if (archiveStatus != null) ImGui.TextWrapped(archiveStatus);
    }

    private string DefaultTrackArchivePath(SceneObjectEntry entry)
    {
        string name = entry.Name;
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return Path.Combine(Path.GetDirectoryName(controller.SceneProjectPath) ?? ".", name + ".gaobj");
    }

    private void SaveSceneObjectTrack(string id, string path)
    {
        try
        {
            controller.SaveSceneObjectTrack(id, path);
            sceneObjectTrackArchivePath = path;
            archiveStatus = UiText.T("对象轨道已保存。", "Object track saved.", "オブジェクトトラックを保存しました。");
        }
        catch (Exception error)
        {
            archiveStatus = UiText.T("轨道存档失败：", "Track archive failed: ", "トラックの保存に失敗しました: ") + error.Message;
        }
    }

    private void ImportSceneObjectTrack(string id, string path)
    {
        try
        {
            controller.ImportSceneObjectTrack(id, path);
            sceneObjectTrackArchivePath = path;
            archiveStatus = UiText.T("对象轨道已导入。", "Object track imported.", "オブジェクトトラックを読み込みました。");
        }
        catch (Exception error)
        {
            archiveStatus = UiText.T("轨道导入失败：", "Track import failed: ", "トラックの読み込みに失敗しました: ") + error.Message;
        }
    }

    internal void DrawLighting()
    {
        if (!UiLayout.Header(UiText.T("灯光##tools_lights", "Lighting##tools_lights", "照明##tools_lights"))) return;

        DrawAddLights();
        ImGui.SameLine();
        ImGui.BeginDisabled(!controller.SceneObjects.Any(entry => entry.IsLight));
        if (ImGui.SmallButton(UiText.T("清空灯光", "Clear Lights", "照明を消去"))) controller.ClearSceneLights();
        ImGui.EndDisabled();
        DrawEntries(LightKinds);

        if (!UiLayout.Header(UiText.T("灯光轨道##tools_light_track", "Light Track##tools_light_track", "照明トラック##tools_light_track"), initialOpen: true)) return;
        if (controller.SelectedSceneObject is { IsLight: true } light)
            DrawLightTrack(light);
        else
            ImGui.TextDisabled(UiText.T("先选择灯光", "Select a light first", "先に照明を選択"));
    }

    private void DrawLightTrack(SceneObjectEntry light)
    {
        const string lane = "scene-transform";
        ImGui.PushID(light.Id);
        ImGui.TextUnformatted(light.Name);
        bool enabled = !light.DisabledTracks.Contains(lane);
        if (ImGui.Checkbox(UiText.T("启用灯光轨道", "Enable Light Track", "照明トラックを有効化"), ref enabled))
            controller.SetSceneObjectTrackEnabled(light.Id, lane, enabled);

        if (ImGui.SmallButton(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加")))
        {
            SelectSceneObject(light.Id, isLight: true);
            controller.AddSceneObjectKey(light.Id);
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(light.Keys.Count == 0);
        if (ImGui.SmallButton(UiText.T("清空轨道", "Clear Track", "トラックを消去")))
        {
            controller.ClearSceneObjectTrack(light.Id, lane);
            state.SelectedTimelineKeys.Clear();
        }
        ImGui.EndDisabled();

        float time = controller.DirectorCurrentTime;
        float duration = Math.Max(1, Math.Max(time, controller.DirectorDuration));
        if (light.Keys.Count > 0) duration = Math.Max(duration, light.Keys[^1].Time);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##light_track_time", ref time, 0, duration, "%.3fs"))
        {
            if (state.Selection != DirectorSelectionKind.SceneLight) SelectSceneObject(light.Id, isLight: true);
            controller.SetDirectorCurrentTime(time, evaluate: true);
        }
        Vector2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
        float inset = Math.Min((max.X - min.X) * .5f, ImGui.GetStyle().GrabMinSize * .5f + 2);
        uint color = ImGui.GetColorU32(new Vector4(.34f, .74f, 1, 1));
        var draw = ImGui.GetWindowDrawList();
        foreach (var key in light.Keys)
        {
            float x = min.X + inset + (max.X - min.X - inset * 2) * (key.Time / duration);
            draw.AddLine(new Vector2(x, max.Y - 5), new Vector2(x, max.Y - 1), color, 2);
        }

        if (light.Keys.Count != 0 && UiLayout.Tree(UiText.T("关键帧##tools_light_keys", "Keyframes##tools_light_keys", "キーフレーム##tools_light_keys")))
        {
            foreach (var key in light.Keys)
                if (ImGui.Selectable($"{key.Time:0.000}s##{key.Id}", controller.SelectedSceneTransformKeyId == key.Id))
                {
                    SelectSceneObject(light.Id, isLight: true);
                    controller.SetDirectorCurrentTime(key.Time, evaluate: true);
                    controller.SelectSceneObjectKey(light.Id, key.Id, cue: false);
                    state.SelectedTimelineKeys.Add(TimelineController.SceneKeyToken(light.Id, lane, key.Id));
                }
            ImGui.TreePop();
        }
        ImGui.PopID();
    }

    private void DrawAddLights()
    {
        if (ImGui.SmallButton(UiText.T("添加灯光", "Add Light", "照明を追加"))) ImGui.OpenPopup("aaa_add_scene_light");
        if (!ImGui.BeginPopup("aaa_add_scene_light")) return;
        foreach (var kind in LightKinds)
        {
            string label = SceneObjectLabel(kind);
            if (ImGui.MenuItem(label) && controller.AddSceneObject(kind, "", displayName: label) is { } light)
                SelectSceneObject(light.Id, isLight: true);
        }
        ImGui.EndPopup();
    }

    private void DrawSection(bool vfx)
    {
        string section = vfx ? UiText.T("VFX##scene_vfx", "VFX##scene_vfx") : UiText.T("世界物体##scene_objects", "World Objects##scene_objects", "ワールドオブジェクト##scene_objects");
        if (!UiLayout.Header(section, initialOpen: true)) return;

        DrawAddButton(vfx);
        if (!vfx) DrawFurnitureCopy();
        ImGui.SameLine();
        ImGui.BeginDisabled(!controller.SceneObjects.Any(entry => !entry.IsLight && entry.IsVfx == vfx));
        if (ImGui.SmallButton(vfx ? UiText.T("清空 VFX", "Clear VFX", "VFXを消去") : UiText.T("清空物体", "Clear Objects", "オブジェクトを消去")))
            controller.ClearSceneObjects(vfx);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("存档", "Save", "保存")))
        {
            string path = sceneObjectArchivePath.Length > 0 ? sceneObjectArchivePath : DefaultArchivePath();
            if (File.Exists(path)) SaveSceneObjectArchive(path);
            else window.OpenSaveFile(UiText.T("保存物体和 VFX 存档", "Save Object and VFX Archive", "オブジェクトとVFXを保存"), ".gaaa", path, SaveSceneObjectArchive);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("保存全部世界物体与 VFX。", "Save all world objects and VFX.", "すべてのワールドオブジェクトとVFXを保存します。"));
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("导入", "Import", "読み込む")))
            window.OpenLoadFile(UiText.T("导入物体和 VFX 存档", "Import Object and VFX Archive", "オブジェクトとVFXを読み込む"), ".gaaa",
                sceneObjectArchivePath.Length > 0 ? sceneObjectArchivePath : DefaultArchivePath(), ImportSceneObjectArchive);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("导出", "Export", "書き出す")))
            window.OpenSaveFile(UiText.T("导出物体和 VFX 存档", "Export Object and VFX Archive", "オブジェクトとVFXを書き出す"), ".gaaa",
                sceneObjectArchivePath.Length > 0 ? sceneObjectArchivePath : DefaultArchivePath(), SaveSceneObjectArchive);
        if (archiveStatus != null) ImGui.TextWrapped(archiveStatus);

        DrawEntries(vfx ? VfxKinds : WorldKinds);
    }

    private void DrawEntries(SceneObjectKind[] kinds)
    {
        string? remove = null;
        string? clone = null;
        foreach (var kind in kinds)
        {
            int count = controller.SceneObjects.Count(entry => entry.Kind == kind);
            if (!ImGui.TreeNodeEx(SceneObjectLabel(kind) + $" ({count})###scene_group_{kind}", ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            foreach (var entry in controller.SceneObjects)
            {
                if (entry.Kind != kind) continue;
                ImGui.PushID(entry.Id);
                bool enabled = entry.Enabled;
                if (ImGui.Checkbox("##visible", ref enabled)) controller.SetSceneObjectEnabled(entry.Id, enabled);
                ImGui.SameLine();
                float removeWidth = ImGui.CalcTextSize("×").X + 2f * ImGui.GetStyle().FramePadding.X;
                float labelWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X - removeWidth - ImGui.GetStyle().ItemSpacing.X);
                if (ImGui.Selectable(entry.Name + "##scene_entry", controller.SelectedSceneObjectId == entry.Id,
                    ImGuiSelectableFlags.None, new Vector2(labelWidth, 0)))
                    SelectSceneObject(entry.Id, entry.IsLight);
                if (ImGui.IsItemHovered() && entry.Path.Length != 0) ImGui.SetTooltip(entry.Path);
                if (ImGui.BeginPopupContextItem("scene_entry_menu"))
                {
                    if (ImGui.MenuItem(UiText.T("复制实例", "Clone Instance", "インスタンスを複製"))) clone = entry.Id;
                    if (ImGui.MenuItem(UiText.T("移除实例", "Remove Instance", "インスタンスを削除"))) remove = entry.Id;
                    ImGui.EndPopup();
                }
                ImGui.SameLine();
                if (ImGui.SmallButton("×##remove_scene_entry")) remove = entry.Id;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.T("删除实例", "Delete Instance", "インスタンスを削除"));
                ImGui.PopID();
            }
            ImGui.TreePop();
        }
        if (remove != null) controller.RemoveSceneObject(remove);
        if (clone != null && controller.CloneSceneObject(clone) is { } copy) SelectSceneObject(copy.Id, copy.IsLight);
    }

    private string DefaultArchivePath() => Path.ChangeExtension(controller.SceneProjectPath, ".objects.gaaa");

    private void SaveSceneObjectArchive(string path)
    {
        try
        {
            TimelineIo.SaveSceneProject(path, new SceneProjectFile
            {
                ProjectName = Path.GetFileNameWithoutExtension(path),
                SceneObjects = controller.SceneObjectsArchive().Where(entry => !entry.IsLight).ToList(),
            });
            sceneObjectArchivePath = path;
            archiveStatus = UiText.T("物体与 VFX 存档已保存。", "World object and VFX archive saved.", "ワールドオブジェクトとVFXを保存しました。");
        }
        catch (Exception error)
        {
            archiveStatus = UiText.T("存档失败：", "Archive failed: ") + error.Message;
        }
    }

    private void ImportSceneObjectArchive(string path)
    {
        try
        {
            var project = TimelineIo.LoadSceneProject(path);
            int imported = controller.ImportSceneObjects(project.SceneObjects);
            sceneObjectArchivePath = path;
            archiveStatus = UiText.T($"已导入 {imported} 个物体或 VFX。", $"Imported {imported} world objects or VFX.");
            if (imported > 0) state.Selection = DirectorSelectionKind.SceneObject;
        }
        catch (Exception error)
        {
            archiveStatus = UiText.T("导入失败：", "Import failed: ") + error.Message;
        }
    }

    private void DrawAddButton(bool vfx)
    {
        var kinds = vfx ? VfxKinds : WorldKinds;
        string popup = vfx ? "aaa_add_vfx" : "aaa_add_world_object";
        if (ImGui.SmallButton(vfx ? UiText.T("添加 VFX", "Add VFX", "VFXを追加") : UiText.T("添加物体", "Add Object", "オブジェクトを追加")))
        {
            automaticVfxPlacement = vfx;
            SetAddKind(vfx ? kinds[0] : SceneObjectKind.Furniture);
            ImGui.OpenPopup(popup);
        }

        if (!ImGui.BeginPopup(popup)) return;
        DrawSceneObjectPicker(kinds);
        ImGui.EndPopup();
    }

    private void SetAddKind(SceneObjectKind kind)
    {
        if (kind == addSceneKind) return;
        if (!VfxKinds.Contains(addSceneKind) || !VfxKinds.Contains(kind)) addScenePath = "";
        addSceneDisplayName = null;
        addSceneKind = kind;
    }

    private void DrawSceneObjectPicker(SceneObjectKind[] kinds)
    {
        bool vfx = kinds == VfxKinds;
        string autoLabel = UiText.T("自动识别绑定", "Auto-detect attachment", "バインドを自動判別");
        if (ImGui.BeginCombo(UiText.T("类型", "Type", "種類"), vfx && automaticVfxPlacement ? autoLabel : SceneObjectLabel(addSceneKind)))
        {
            if (vfx && ImGui.Selectable(autoLabel, automaticVfxPlacement)) automaticVfxPlacement = true;
            foreach (var kind in kinds)
            {
                if (!ImGui.Selectable(SceneObjectLabel(kind), addSceneKind == kind && !(vfx && automaticVfxPlacement))) continue;
                automaticVfxPlacement = false;
                SetAddKind(kind);
            }
            ImGui.EndCombo();
        }

        bool activate;
        if (addSceneKind == SceneObjectKind.Prop)
        {
            bool edited = ImGui.InputInt(UiText.T("模型", "Model", "モデル"), ref propModel, 0, 0);
            edited |= ImGui.InputInt(UiText.T("类别", "Category", "カテゴリ"), ref propType, 0, 0);
            edited |= ImGui.InputInt(UiText.T("变体", "Variant", "バリエーション"), ref propVariant, 0, 0);
            if (edited) addSceneDisplayName = null;
            if (propResourcePicker == null)
            {
                propResourcePicker = new("aaa_world_prop");
                propResourcePicker.SetGearSelect(null, ActorEquipSlot.Prop);
            }
            propResourcePicker.Draw();
            if (propResourcePicker.SoftSelectionChanged && propResourcePicker.SoftSelected is { } item)
            {
                var model = new WeaponModelId { Value = item.ModelId };
                propModel = model.Id;
                propType = model.Type;
                propVariant = model.Variant;
                addSceneDisplayName = item.Name.Split('\n', 2)[0];
            }
            activate = propResourcePicker.SelectionChanged;
        }
        else
        {
            if (ImGui.InputText(UiText.T("资源路径", "Resource Path", "リソースパス"), ref addScenePath, 512)) addSceneDisplayName = null;
            activate = addSceneKind switch
            {
                SceneObjectKind.Model => DrawPathPicker(worldResourcePicker ??= new("aaa_world_model")),
                SceneObjectKind.Furniture => DrawFurniturePicker(),
                _ => DrawPathPicker(vfxResourcePicker ??= new("aaa_scene_vfx")),
            };
        }

        bool valid = addSceneKind == SceneObjectKind.Prop
            ? propModel is > 0 and <= ushort.MaxValue && propType is >= 0 and <= ushort.MaxValue && propVariant is >= 0 and <= ushort.MaxValue
            : !string.IsNullOrWhiteSpace(addScenePath);
        var placement = vfx && valid ? controller.SuggestedVfxPlacement(addScenePath) : null;
        var kindToAdd = vfx && automaticVfxPlacement ? placement ?? SceneObjectKind.StaticVfx : addSceneKind;
        if (placement == SceneObjectKind.ActorVfx)
            ImGui.TextWrapped(UiText.T("此资源使用角色锚点。", "This effect uses an actor attachment.", "このエフェクトはキャラクターに接続します。"));
        ImGui.BeginDisabled(!valid);
        bool add = ImGui.Button(UiText.T("添加实例", "Add Instance", "インスタンスを追加"));
        ImGui.EndDisabled();
        if (valid && (add || activate) && controller.AddSceneObject(kindToAdd,
            addSceneKind == SceneObjectKind.Prop ? "" : addScenePath,
            (ushort)propModel, (ushort)propType, (ushort)propVariant, addSceneDisplayName) is { } entry)
        {
            SelectSceneObject(entry.Id);
            ImGui.CloseCurrentPopup();
        }
    }

    private bool DrawPathPicker(GamePathSelector picker)
    {
        picker.Draw();
        if (picker.SoftSelectionChanged && picker.SoftSelected is { } item)
            addScenePath = item.Info.Path;
        return picker.SelectionChanged;
    }

    private bool DrawFurniturePicker()
    {
        furnitureResourcePicker ??= new("aaa_world_furniture");
        furnitureResourcePicker.Draw();
        if (furnitureResourcePicker.SoftSelectionChanged && furnitureResourcePicker.SoftSelected is { } item)
        {
            addScenePath = item.GetPath();
            addSceneDisplayName = item.Name;
        }
        return furnitureResourcePicker.SelectionChanged;
    }

    private void SelectSceneObject(string id, bool isLight = false)
    {
        controller.SelectSceneObject(id);
        state.Selection = isLight ? DirectorSelectionKind.SceneLight : DirectorSelectionKind.SceneObject;
        state.ActiveTimelineTrack = "scene-transform";
        state.SelectedTimelineKeys.Clear();
        state.ActorTrackOverview = false;
        state.ActorPickerVisible = false;
        state.SelectedActorId = null;
    }

    internal static string SceneObjectLabel(SceneObjectKind kind) => kind switch
    {
        SceneObjectKind.Model => UiText.T("世界模型", "World Model", "背景モデル"),
        SceneObjectKind.StaticVfx => UiText.T("场景 VFX", "Scene VFX", "シーンVFX"),
        SceneObjectKind.Prop => UiText.T("道具", "Prop", "小道具"),
        SceneObjectKind.Furniture => UiText.T("家具", "Furniture", "調度品"),
        SceneObjectKind.PointLight => UiText.T("点光源", "Point Light", "点光源"),
        SceneObjectKind.SpotLight => UiText.T("聚光灯", "Spotlight", "スポットライト"),
        SceneObjectKind.ActorVfx => UiText.T("角色 VFX", "Actor VFX", "キャラクターVFX"),
        _ => kind.ToString()
    };

    private sealed class PropSelector(string id) : GearSelector(id)
    {
        protected override void PopulateList() =>
            AddItems(GameDataProvider.Instance.ModelDatabase.GetAllGear().Where(item => item.IsWorldProp));
    }
}
