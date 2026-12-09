#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Brio.Game.Actor.Appearance;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.UI.Controls.Selectors;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed class DirectorSceneObjectTools(TimelineController controller, PluginWindow window, DirectorConsoleState state)
{
    private enum WorldModelLoadMode { Single, SharedGroup, Layout }

    private sealed record WorldModelLoadChoice(string ModelPath, WorldModelMapCatalog.NativeGroup[] Groups,
        WorldModelMapCatalog.LayoutGroup[] Layers)
    {
        internal WorldModelLoadMode Mode { get; set; } =
            SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Furniture && Groups.Length != 0
                ? WorldModelLoadMode.SharedGroup
                : SceneObjectPickerPreferences.WorldLayout && Layers.Length != 0
                    ? WorldModelLoadMode.Layout : WorldModelLoadMode.Single;
        internal int SharedGroupIndex { get; set; }
        internal int LayoutIndex { get; set; }
    }

    private static readonly SceneObjectKind[] WorldKinds = [SceneObjectKind.Model, SceneObjectKind.Prop, SceneObjectKind.Furniture];
    private static readonly SceneObjectKind[] WorldWorkspaceKinds =
        [SceneObjectKind.Assembly, SceneObjectKind.Model, SceneObjectKind.Prop, SceneObjectKind.Furniture];
    private static readonly SceneObjectKind[] LightKinds = [SceneObjectKind.PointLight, SceneObjectKind.SpotLight];
    private static readonly SceneObjectKind[] VfxKinds = [SceneObjectKind.StaticVfx, SceneObjectKind.ActorVfx];

    private MapWorldModelSelector? worldResourcePicker;
    private VfxSelector? vfxResourcePicker;
    private PropSelector? propResourcePicker;
    private FurnitureSelector? furnitureResourcePicker;
    private SceneObjectKind addSceneKind = SceneObjectKind.Furniture;
    private bool automaticVfxPlacement;
    private string addScenePath = "";
    private bool addScenePathFromModelPicker;
    private string? pendingWorldModelPath;
    private WorldModelLoadChoice? worldModelLoadChoice;
    private string assemblyName = "";
    private string? addSceneDisplayName;
    private int propModel, propType, propVariant = 1;
    private string sceneObjectArchivePath = "";
    private string sceneObjectTrackArchivePath = "";
    private string? archiveStatus;
    private string? lastOpenedFurniturePaste;
    private string? expandedAssembly;
    private string? expandedCustomAssembly;
    private string partSearch = "";
    private readonly HashSet<string> assemblySelection = new(StringComparer.Ordinal);
    private string customAssemblyName = "";
    private readonly WorldModelHoverPreview assemblyPreview = new();

    public void Draw()
    {
        if (UiLayout.Header(UiText.T("世界物体##tools_world_objects", "World Objects##tools_world_objects", "ワールドオブジェクト##tools_world_objects"), initialOpen: true))
        {
            DrawAddButton(vfx: false);
            DrawCreateSceneAssembly();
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
        if (!vfx)
        {
            DrawCreateSceneAssembly();
            DrawFurnitureCopy();
        }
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
        if (vfx)
        {
            ImGui.BeginDisabled(controller.IsDirectorPlaying && !controller.IsSceneVfxRecording);
            if (ImGui.SmallButton(controller.IsSceneVfxRecording
                    ? UiText.T("停止场景录制", "Stop Scene Capture", "シーン収録を停止")
                    : UiText.T("录制场景变化", "Capture Scene Changes", "シーンの変化を収録")))
            {
                if (controller.IsSceneVfxRecording) controller.StopSceneVfxRecording();
                else controller.StartSceneVfxRecording();
            }
            ImGui.EndDisabled();
            if (controller.SceneVfxRecordingStatus is { } status) ImGui.TextWrapped(status);
        }

        DrawEntries(vfx ? VfxKinds : WorldWorkspaceKinds);
    }

    private void DrawCreateSceneAssembly()
    {
        const string popup = "create_scene_assembly";
        if (ImGui.SmallButton(UiText.T("创建物件组合", "Create Object Group")))
        {
            assemblySelection.Clear();
            customAssemblyName = "";
            ImGui.OpenPopup(popup);
        }
        if (!ImGui.BeginPopup(popup)) return;
        var available = controller.SceneObjects.Where(controller.CanGroupSceneObject).ToArray();
        assemblySelection.IntersectWith(available.Select(entry => entry.Id));
        ImGui.InputTextWithHint("##custom_assembly_name", UiText.T("组合名称", "Group name"), ref customAssemblyName, 128);
        if (ImGui.BeginChild("##custom_assembly_members",
            new Vector2(320, Math.Max(2, Math.Min(available.Length, 9)) * ImGui.GetFrameHeightWithSpacing()), false))
        {
            foreach (var entry in available)
            {
                bool selected = assemblySelection.Contains(entry.Id);
                if (ImGui.Checkbox($"{entry.Name}##{entry.Id}", ref selected))
                {
                    if (selected) assemblySelection.Add(entry.Id);
                    else assemblySelection.Remove(entry.Id);
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(entry.Path);
            }
            if (available.Length < 2)
                ImGui.TextDisabled(UiText.T("先添加至少两个世界物体", "Add at least two world objects first"));
        }
        ImGui.EndChild();
        ImGui.BeginDisabled(assemblySelection.Count < 2 || controller.IsDirectorPlaying);
        if (ImGui.Button(UiText.T("组成一组", "Group")) &&
            controller.CreateSceneAssembly(assemblySelection, customAssemblyName) is { } assembly)
        {
            SelectSceneObject(assembly.Id);
            expandedCustomAssembly = assembly.Id;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.EndPopup();
    }

    private void DrawEntries(SceneObjectKind[] kinds)
    {
        string? remove = null;
        string? clone = null;
        foreach (var kind in kinds)
        {
            var roots = controller.SceneObjects.Where(entry => entry.Kind == kind && !controller.IsSceneAssemblyMember(entry)).ToArray();
            int count = roots.Length;
            if (!ImGui.TreeNodeEx(SceneObjectLabel(kind) + $" ({count})###scene_group_{kind}", ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            foreach (var entry in roots) DrawEntry(entry);
            ImGui.TreePop();
        }
        if (remove != null) controller.RemoveSceneObject(remove);
        if (clone != null && controller.CloneSceneObject(clone) is { } copy) SelectSceneObject(copy.Id, copy.IsLight);

        void DrawEntry(SceneObjectEntry entry)
        {
            ImGui.PushID(entry.Id);
            bool enabled = entry.Enabled;
            if (ImGui.Checkbox("##visible", ref enabled)) controller.SetSceneObjectEnabled(entry.Id, enabled);
            ImGui.SameLine();
            float removeWidth = ImGui.CalcTextSize("×").X + 2f * ImGui.GetStyle().FramePadding.X;
            float labelWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X - removeWidth - ImGui.GetStyle().ItemSpacing.X);
            bool assembly = entry.IsAssembly || entry.ModelParts != null || entry.Kind == SceneObjectKind.Furniture;
            if (ImGui.Selectable(entry.Name + "##scene_entry", controller.SelectedSceneObjectId == entry.Id,
                assembly ? ImGuiSelectableFlags.AllowDoubleClick : ImGuiSelectableFlags.None, new Vector2(labelWidth, 0)))
            {
                SelectSceneObject(entry.Id, entry.IsLight);
                if (assembly && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                {
                    if (entry.IsAssembly)
                        expandedCustomAssembly = expandedCustomAssembly == entry.Id ? null : entry.Id;
                    else
                    {
                        expandedAssembly = expandedAssembly == entry.Id ? null : entry.Id;
                        partSearch = "";
                    }
                }
            }
            if (ImGui.IsItemHovered())
            {
                if (entry.IsAssembly) ImGui.SetTooltip(UiText.T("双击查看组合物件", "Double-click to open objects"));
                else if (entry.Path.Length != 0) ImGui.SetTooltip(assembly ? entry.Path + "\n" +
                    UiText.T("双击展开部件", "Double-click to open parts") : entry.Path);
            }
            if (ImGui.BeginPopupContextItem("scene_entry_menu"))
            {
                if (ImGui.MenuItem(entry.IsAssembly ? UiText.T("复制组合", "Clone Group") :
                    UiText.T("复制实例", "Clone Instance", "インスタンスを複製"))) clone = entry.Id;
                if (ImGui.MenuItem(entry.IsAssembly ? UiText.T("解散组合", "Ungroup") :
                    UiText.T("移除实例", "Remove Instance", "インスタンスを削除"))) remove = entry.Id;
                ImGui.EndPopup();
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##remove_scene_entry")) remove = entry.Id;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(entry.IsAssembly ? UiText.T("解散组合", "Ungroup") :
                UiText.T("删除实例", "Delete Instance", "インスタンスを削除"));
            if (entry.IsAssembly && expandedCustomAssembly == entry.Id)
            {
                ImGui.Indent();
                foreach (var member in controller.SceneAssemblyMembers(entry.Id)) DrawEntry(member);
                ImGui.Unindent();
            }
            if (expandedAssembly == entry.Id) DrawAssemblyParts(entry);
            ImGui.PopID();
        }
    }

    private void DrawAssemblyParts(SceneObjectEntry entry)
    {
        var parts = controller.SceneAssemblyParts(entry);
        if (parts.Count == 0)
        {
            ImGui.TextDisabled(UiText.T("组合的可编辑部件尚未就绪", "Editable parts are not ready"));
            return;
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##scene_part_search", UiText.T("搜索部件编号", "Search parts by ID"), ref partSearch, 128);
        if (ImGui.BeginChild("##assembly_parts", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * Math.Min(parts.Count, 8)), false))
        {
            string search = partSearch.Trim();
            for (int index = 0; index < parts.Count; index++)
            {
                var part = parts[index];
                string name = part.Path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase)
                    ? WorldModelNames.SharedGroupName(part.Path) : Path.GetFileNameWithoutExtension(part.Path);
                if (!part.Path.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                string label = $"{name} · {index + 1}";
                bool nested = part.Id.Contains('|');
                if (nested) ImGui.Indent();
                if (ImGui.Selectable($"{label}###{part.Id}", controller.SelectedSceneObjectId == entry.Id &&
                    controller.SelectedScenePart?.Id == part.Id))
                {
                    SelectSceneObject(entry.Id, entry.IsLight);
                    controller.SelectScenePart(part);
                    state.ActiveTimelineTrack = TimelineController.ScenePartLane;
                }
                if (ImGui.IsItemHovered()) DrawAssemblyPartPreview(entry, part, nested);
                if (nested) ImGui.Unindent();
            }
        }
        ImGui.EndChild();
    }

    private void DrawAssemblyPartPreview(SceneObjectEntry entry, SceneObjectPart part, bool nested)
    {
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(part.Path);
        int? index = part.LayoutIndex;
        if (part.LocalPosition is { } position)
            ImGui.TextDisabled(UiText.T($"原版局部位置 · {position.X:0.00}, {position.Y:0.00}, {position.Z:0.00}",
                $"Authored local position · {position.X:0.00}, {position.Y:0.00}, {position.Z:0.00}"));
        if (entry.ModelParts?.Any(model => model.InitialDoorState == SceneModelDoorState.Open) == true)
            ImGui.TextDisabled(UiText.T("开门姿态请在场景中查看", "View the open-door pose in the scene"));
        else if (!part.Path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            assemblyPreview.Draw(entry.Id + "|" + part.Id, token => WorldModelThumbnail.ReadAssemblyAsync(
                GameDataProvider.Instance, entry.ModelParts ?? [UnplacedGroup(entry.Path)], index,
                index == null || nested ? part.Path : null, token));
        ImGui.EndTooltip();
    }

    private static SceneModelPart UnplacedGroup(string path) => new(path, Vector3.Zero, Quaternion.Identity, Vector3.One);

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
            pendingWorldModelPath = null;
            worldModelLoadChoice = null;
            var vfxChoice = SceneObjectPickerPreferences.Vfx;
            automaticVfxPlacement = vfx && vfxChoice.Automatic;
            SetAddKind(vfx ? vfxChoice.Kind : SceneObjectPickerPreferences.WorldKind);
            ImGui.OpenPopup(popup);
        }

        if (!ImGui.BeginPopup(popup)) return;
        DrawSceneObjectPicker(kinds);
        ImGui.EndPopup();
    }

    private void SetAddKind(SceneObjectKind kind)
    {
        if (kind == addSceneKind) return;
        if (addSceneKind == SceneObjectKind.Model) worldResourcePicker?.CancelAssemblyQueries();
        if (!VfxKinds.Contains(addSceneKind) || !VfxKinds.Contains(kind)) addScenePath = "";
        pendingWorldModelPath = null;
        addSceneDisplayName = null;
        addScenePathFromModelPicker = false;
        addSceneKind = kind;
        worldModelLoadChoice = null;
    }

    private void DrawSceneObjectPicker(SceneObjectKind[] kinds)
    {
        bool vfx = kinds == VfxKinds;
        string autoLabel = UiText.T("自动识别绑定", "Auto-detect attachment", "バインドを自動判別");
        if (ImGui.BeginCombo(UiText.T("类型", "Type", "種類"), vfx && automaticVfxPlacement ? autoLabel : SceneObjectLabel(addSceneKind)))
        {
            if (vfx && ImGui.Selectable(autoLabel, automaticVfxPlacement))
            {
                automaticVfxPlacement = true;
                SceneObjectPickerPreferences.Remember(addSceneKind, automaticVfx: true);
            }
            foreach (var kind in kinds)
            {
                if (!ImGui.Selectable(SceneObjectLabel(kind), addSceneKind == kind && !(vfx && automaticVfxPlacement))) continue;
                automaticVfxPlacement = false;
                SetAddKind(kind);
                SceneObjectPickerPreferences.Remember(kind, automaticVfx: false);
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
            if (ImGui.InputText(UiText.T("资源路径", "Resource Path", "リソースパス"), ref addScenePath, 512))
            {
                addSceneDisplayName = null;
                addScenePathFromModelPicker = false;
            }
            activate = addSceneKind switch
            {
                SceneObjectKind.Model => DrawPathPicker(worldResourcePicker ??= new("aaa_world_model")),
                SceneObjectKind.Furniture => DrawFurniturePicker(),
                _ => DrawPathPicker(vfxResourcePicker ??= new("aaa_scene_vfx")),
            };
        }

        if (addSceneKind == SceneObjectKind.Model && worldResourcePicker is { } models)
        {
            DrawWorldModelLoadChoice(models, activate);
            return;
        }
        bool valid = addSceneKind == SceneObjectKind.Prop
            ? propModel is > 0 and <= ushort.MaxValue && propType is >= 0 and <= ushort.MaxValue && propVariant is >= 0 and <= ushort.MaxValue
            : !string.IsNullOrWhiteSpace(addScenePath);
        var placement = vfx && valid ? controller.SuggestedVfxPlacement(addScenePath) : null;
        var kindToAdd = vfx && automaticVfxPlacement ? placement ?? SceneObjectKind.StaticVfx : addSceneKind;
        if (placement == SceneObjectKind.ActorVfx)
            ImGui.TextWrapped(UiText.T("此资源使用角色锚点。", "This effect uses an actor attachment.", "このエフェクトはキャラクターに接続します。"));
        ImGui.BeginDisabled(!valid);
        string addLabel = UiText.T("添加实例", "Add Instance", "インスタンスを追加");
        bool add = ImGui.Button(addLabel);
        ImGui.EndDisabled();
        if (valid && (add || activate) && controller.AddSceneObject(kindToAdd,
            addSceneKind == SceneObjectKind.Prop ? "" : addScenePath,
            (ushort)propModel, (ushort)propType, (ushort)propVariant, addSceneDisplayName) is { } entry)
        {
            if (!vfx) SceneObjectPickerPreferences.Remember(addSceneKind,
                confirmedModelChoice: addSceneKind == SceneObjectKind.Furniture);
            SelectSceneObject(entry.Id);
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawWorldModelLoadChoice(MapWorldModelSelector models, bool activate)
    {
        const string loadId = "###aaa_world_model_load_choice";
        string path = PathData.Normalize(addScenePath);
        bool valid = path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);
        var (groups, layers, loading) = models.ModelGroups(valid ? path : "");
        if (valid)
        {
            string status = loading ? UiText.T("正在查找组合…", "Checking for assemblies…") :
                (groups.Length, layers.Length) switch
                {
                    (0, 0) => UiText.T("未找到组合", "No assembly found"),
                    (0, var count) => UiText.T($"原版布局组 {count}", $"Original layouts {count}"),
                    (var count, 0) => UiText.T($"共享组 {count}", $"Shared groups {count}"),
                    _ => UiText.T($"共享组 {groups.Length} · 原版布局组 {layers.Length}",
                        $"Shared groups {groups.Length} · Original layouts {layers.Length}"),
                };
            ImGui.TextUnformatted(status);
            if (groups.Length + layers.Length != 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", groups.Select(group => group.Name).Concat(layers.Select(layer => layer.Name)).Take(10)));
        }
        ImGui.BeginDisabled(!valid);
        bool choose = ImGui.Button(UiText.T("加载模型", "Load Model", "モデルを読み込む"));
        ImGui.EndDisabled();
        if (!string.Equals(pendingWorldModelPath, path, StringComparison.Ordinal)) pendingWorldModelPath = null;
        if ((activate || choose) && valid) pendingWorldModelPath = path;
        if (pendingWorldModelPath is { } requestedPath)
        {
            if (loading)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(UiText.T("取消查询", "Cancel Search"))) pendingWorldModelPath = null;
            }
            else
            {
                pendingWorldModelPath = null;
                if (groups.Length + layers.Length == 0)
                {
                    if (controller.AddSceneObject(SceneObjectKind.Model, requestedPath, displayName: models.NamedModel(requestedPath)) is { } model)
                    {
                        SceneObjectPickerPreferences.Remember(SceneObjectKind.Model);
                        SelectSceneObject(model.Id);
                        ImGui.CloseCurrentPopup();
                    }
                    return;
                }
                worldModelLoadChoice = new(requestedPath, groups, layers);
                assemblyName = "";
                ImGui.OpenPopup(loadId);
            }
        }

        string popup = UiText.T("加载世界物体", "Load World Object", "ワールドオブジェクトを読み込む") + loadId;
        if (worldModelLoadChoice is not { } choice ||
            !ImGui.BeginPopupModal(popup, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted(Path.GetFileName(choice.ModelPath));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(choice.ModelPath);

        if (ImGui.RadioButton(UiText.T("世界模型（单件）", "World Model (Single)"), choice.Mode == WorldModelLoadMode.Single))
            choice.Mode = WorldModelLoadMode.Single;
        if (choice.Groups.Length != 0 &&
            ImGui.RadioButton(UiText.T("家具（原版共享组）", "Furniture (Original Group)"), choice.Mode == WorldModelLoadMode.SharedGroup))
            choice.Mode = WorldModelLoadMode.SharedGroup;
        if (choice.Layers.Length != 0 &&
            ImGui.RadioButton(UiText.T("原版布局组", "Original Layout Group"), choice.Mode == WorldModelLoadMode.Layout))
            choice.Mode = WorldModelLoadMode.Layout;
        if (choice.Mode != WorldModelLoadMode.Single)
        {
            ImGui.SetNextItemWidth(320f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint("###assembly_name", UiText.T("组合名称（可选）", "Group name (optional)"), ref assemblyName, 128);
        }
        if (choice.Mode == WorldModelLoadMode.SharedGroup) DrawSharedGroupChoice(choice);
        if (choice.Mode == WorldModelLoadMode.Layout) DrawLayoutChoice(choice);

        SceneObjectEntry? added = null;
        if (ImGui.Button(UiText.T("加载", "Load", "読み込む")))
        {
            string? customName = string.IsNullOrWhiteSpace(assemblyName) ? null : assemblyName.Trim();
            switch (choice.Mode)
            {
                case WorldModelLoadMode.SharedGroup:
                    var group = choice.Groups[choice.SharedGroupIndex];
                    added = controller.AddSceneObject(SceneObjectKind.Furniture, group.Path, displayName: customName ?? group.Name);
                    break;
                case WorldModelLoadMode.Layout:
                    var layout = choice.Layers[choice.LayoutIndex];
                    added = controller.AddSceneObject(SceneObjectKind.Model, choice.ModelPath,
                        displayName: customName ?? layout.Name, modelParts: layout.Parts);
                    break;
                default:
                    added = controller.AddSceneObject(SceneObjectKind.Model, choice.ModelPath, displayName: models.NamedModel(choice.ModelPath));
                    break;
            }
        }
        ImGui.SameLine();
        if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル")) || added != null)
        {
            worldModelLoadChoice = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
        if (added != null)
        {
            SceneObjectPickerPreferences.Remember(added.Kind, confirmedModelChoice: true, worldLayout: choice.Mode == WorldModelLoadMode.Layout);
            SelectSceneObject(added.Id);
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawSharedGroupChoice(WorldModelLoadChoice choice)
    {
        ImGui.SetNextItemWidth(320f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        if (!ImGui.BeginCombo("###aaa_original_group", choice.Groups[choice.SharedGroupIndex].Name)) return;
        for (int index = 0; index < choice.Groups.Length; index++)
        {
            var group = choice.Groups[index];
            if (ImGui.Selectable($"{group.Name}###{group.Path}", choice.SharedGroupIndex == index)) choice.SharedGroupIndex = index;
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(group.Path);
                if (group.SourceMaps.Length > 0)
                    ImGui.TextWrapped(UiText.T($"来源地图（{group.SourceMaps.Length}） · {string.Join("、", group.SourceMaps.Take(5))}",
                        $"Source maps ({group.SourceMaps.Length}) · {string.Join(", ", group.SourceMaps.Take(5))}"));
                ImGui.TextDisabled(UiText.T($"包含 {group.DistinctModels} 种模型", $"{group.DistinctModels} distinct models"));
                assemblyPreview.Draw(group.Path, token => WorldModelThumbnail.ReadAssemblyAsync(
                    GameDataProvider.Instance, [UnplacedGroup(group.Path)], cancellation: token));
                ImGui.EndTooltip();
            }
        }
        ImGui.EndCombo();
    }

    private void DrawLayoutChoice(WorldModelLoadChoice choice)
    {
        ImGui.SetNextItemWidth(320f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        if (!ImGui.BeginCombo("###aaa_map_layout", choice.Layers[choice.LayoutIndex].Name)) return;
        for (int index = 0; index < choice.Layers.Length; index++)
        {
            var layer = choice.Layers[index];
            string label = UiText.T($"{layer.Name}（{layer.Parts.Length} 件）", $"{layer.Name} ({layer.Parts.Length} parts)");
            if (ImGui.Selectable($"{label}###{layer.Source}", choice.LayoutIndex == index)) choice.LayoutIndex = index;
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(layer.Source);
                if (layer.SourceMap is { } sourceMap)
                    ImGui.TextDisabled(UiText.T($"来源地图 · {sourceMap}", $"Source map · {sourceMap}"));
                if (layer.IsWholeMap)
                    ImGui.TextDisabled(UiText.T("整图静态组合，模型分批加载", "Whole-map static assembly, loaded in batches"));
                else if (layer.HasExplicitDoorState && layer.Parts.Any(part => part.InitialDoorState == SceneModelDoorState.Open))
                    ImGui.TextDisabled(UiText.T("加载后查看原版开门姿态", "Load to see the original open-door pose"));
                else
                    assemblyPreview.Draw(layer.Source, token => WorldModelThumbnail.ReadAssemblyAsync(
                        GameDataProvider.Instance, layer.Parts, cancellation: token));
                ImGui.EndTooltip();
            }
        }
        ImGui.EndCombo();
    }

    private bool DrawPathPicker(GamePathSelector picker)
    {
        picker.Draw();
        var modelPicker = picker as MapWorldModelSelector;
        if (modelPicker?.ConsumeMapSelectionChange() == true)
        {
            pendingWorldModelPath = null;
            worldModelLoadChoice = null;
            if (addScenePathFromModelPicker) addScenePath = "";
            addScenePathFromModelPicker = false;
        }
        if (picker.SoftSelectionChanged && picker.SoftSelected is { } item)
        {
            addScenePath = item.Info.Path;
            addScenePathFromModelPicker = modelPicker != null;
        }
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
        controller.SelectScenePart(null);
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
        SceneObjectKind.Assembly => UiText.T("自定义组合", "Custom Groups"),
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
