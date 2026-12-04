#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private string? groupedObjectId, groupedVfxId;
    private SceneObjectEntry? GroupedLight => controller.SelectedSceneObject is { IsLight: true } selected
        ? selected : controller.SceneObjects.FirstOrDefault(entry => entry.IsLight);

    private SceneObjectEntry? SceneGroupEntry(bool vfx)
    {
        if (controller.SelectedSceneObject is { IsLight: false } selected && selected.IsVfx == vfx)
        {
            if (vfx) groupedVfxId = selected.Id;
            else groupedObjectId = selected.Id;
            return selected;
        }

        string? previous = vfx ? groupedVfxId : groupedObjectId;
        return controller.SceneObjects.FirstOrDefault(entry => entry.Id == previous && !entry.IsLight && entry.IsVfx == vfx)
            ?? controller.SceneObjects.FirstOrDefault(entry => !entry.IsLight && entry.IsVfx == vfx);
    }

    private string? SceneGroupTrackAtY(float y) => (y / VisualScale) switch
    {
        >= 42 and < 82 => "world",
        >= 82 and < 122 => "environment",
        >= 122 and < 162 when SceneGroupEntry(vfx: false) != null => "scene-transform",
        >= 162 and < 182 when SceneGroupEntry(vfx: true) != null => "scene-transform",
        >= 182 and < 202 when SceneGroupEntry(vfx: true) != null => "scene-cue",
        >= 202 and < 242 when GroupedLight != null => "scene-transform",
        >= 242 and < 282 when controller.SelectedScenePart != null => TimelineController.ScenePartLane,
        _ => null
    };

    private void ActivateSceneGroupRow(float y)
    {
        string? track = SceneGroupTrackAtY(y);
        if (track is "world" or "environment") state.Selection = DirectorSelectionKind.World;
        else if (track == TimelineController.ScenePartLane) state.Selection = DirectorSelectionKind.SceneObject;
        else if (track != null)
        {
            var entry = y >= 202 * VisualScale ? GroupedLight :
                SceneGroupEntry(y >= 162 * VisualScale);
            if (entry != null) ActivateSceneGroupEntry(entry);
        }
    }

    private void ActivateSceneGroupEntry(SceneObjectEntry entry)
    {
        state.Selection = entry.IsLight ? DirectorSelectionKind.SceneLight : DirectorSelectionKind.SceneObject;
        if (controller.SelectedSceneObjectId != entry.Id) controller.SelectSceneObject(entry.Id);
        controller.SelectScenePart(null);
    }

    private void DrawSceneTrackGroup(Vector2 origin, float duration, float pixelsPerSecond)
    {
        DrawWorldTrack(origin, duration, pixelsPerSecond);
        DrawEntry(SceneGroupEntry(vfx: false), 142, UiText.T("物体", "Objects", "オブジェクト"), vfx: false);
        DrawEntry(SceneGroupEntry(vfx: true), 182, "VFX", vfx: true);
        DrawEntry(GroupedLight, 222,
            UiText.T("灯光", "Lighting", "照明"), vfx: false);
        if (controller.SelectedSceneObject is { } parent && controller.SelectedScenePart is { } part)
        {
            const string lane = TimelineController.ScenePartLane;
            float y = 262f * VisualScale;
            string label = UiText.T("部件变换", "Part Transform");
            DrawTrackBase(origin, y, label, pixelsPerSecond, lane, lane + parent.Id);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(part.Path);
            var keys = controller.SelectedScenePartKeys;
            for (int index = 0; index < keys.Count; index++)
            {
                var key = keys[index];
                string token = TimelineController.SceneKeyToken(parent.Id, lane, key.Id);
                DrawKey(token, lane, index, token, origin, y, key.Time, controller.DirectorCurrentTime == key.Time,
                    duration, pixelsPerSecond, () => state.ActiveTimelineTrack = lane, sceneEntry: parent);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{part.Path} · {key.Time:0.000}s");
            }
        }

        void DrawEntry(SceneObjectEntry? entry, float laneY, string label, bool vfx)
        {
            float y = laneY * VisualScale;
            if (entry == null)
            {
                DrawTrackBase(origin, y, label, pixelsPerSecond);
                return;
            }

            string transformTrack = "scene-transform";
            DrawTrackBase(origin, y, label, pixelsPerSecond, transformTrack, "scene_group_" + entry.Id,
                () => ActivateSceneGroupEntry(entry), entry);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(entry.Name);

            for (int i = 0; i < entry.Keys.Count; i++)
            {
                var key = entry.Keys[i];
                string token = TimelineController.SceneKeyToken(entry.Id, transformTrack, key.Id);
                DrawKey(token, transformTrack, i, token, origin, y - (vfx ? 9 * VisualScale : 0), key.Time,
                    controller.SelectedSceneObjectId == entry.Id && controller.SelectedSceneTransformKeyId == key.Id,
                    duration, pixelsPerSecond, () =>
                    {
                        ActivateSceneGroupEntry(entry);
                        controller.SelectSceneObjectKey(entry.Id, key.Id, cue: false);
                    }, sceneEntry: entry, halfHeight: vfx ? 8 : 14);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{entry.Name} · {key.Time:0.000}s");
            }

            if (!vfx) return;
            const string cueTrack = "scene-cue";
            for (int i = 0; i < entry.Cues.Count; i++)
            {
                var cue = entry.Cues[i];
                string token = TimelineController.SceneKeyToken(entry.Id, cueTrack, cue.Id);
                DrawKey(token, cueTrack, i, token, origin, y + 9 * VisualScale, cue.Time,
                    controller.SelectedSceneObjectId == entry.Id && controller.SelectedSceneCueId == cue.Id,
                    duration, pixelsPerSecond, () =>
                    {
                        ActivateSceneGroupEntry(entry);
                        controller.SelectSceneObjectKey(entry.Id, cue.Id, cue: true);
                    }, sceneEntry: entry, halfHeight: 8);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{entry.Name} · {cue.Time:0.000}s · {(cue.Start ? UiText.T("开始", "Start", "開始") : UiText.T("停止", "Stop", "停止"))}");
            }
        }
    }

    private bool HasSceneCueLane => controller.SelectedSceneObject?.IsVfx == true;

    private string? SceneObjectTrackAtY(float y)
    {
        if (controller.SelectedSceneObject == null) return null;
        y /= VisualScale;
        if (y is >= 42 and < 82) return "scene-transform";
        return HasSceneCueLane && y is >= 82 and < 122 ? "scene-cue" : null;
    }

    private void DrawSceneObjectTracks(Vector2 origin, float duration, float pixelsPerSecond)
    {
        float y = 62 * VisualScale;
        if (controller.SelectedSceneObject is not { } entry)
        {
            bool lighting = state.Selection == DirectorSelectionKind.SceneLight;
            DrawTrackBase(origin, y, lighting ? UiText.T("灯光参数", "Light Parameters", "照明パラメータ") : UiText.T("物体变换", "Object Transform", "オブジェクトの変形"), pixelsPerSecond);
            string hint = lighting ? UiText.T("从特殊动画参数中选择灯光", "Select a light in Special Animation Parameters")
                : controller.SceneObjects.Any(candidate => !candidate.IsLight)
                    ? UiText.T("从左侧选择一个物体或 VFX", "Select an object or VFX from the sidebar")
                    : UiText.T("先在左侧添加物体或 VFX", "Add an object or VFX from the sidebar");
            ImGui.GetWindowDrawList().AddText(
                new Vector2(StickyLabelX(origin) + TrackLabelWidth + 12 * VisualScale, origin.Y + y - ImGui.GetTextLineHeightWithSpacing()),
                ImGui.GetColorU32(ImGuiCol.TextDisabled), hint);
            return;
        }

        const string transformTrack = "scene-transform";
        string label = entry.IsLight ? UiText.T("灯光参数", "Light Parameters", "照明パラメータ") : entry.IsVfx ? UiText.T("VFX 参数", "VFX Parameters", "VFXパラメータ") : UiText.T("物体变换", "Object Transform", "オブジェクトの変形");
        DrawTrackBase(origin, y, label, pixelsPerSecond, transformTrack);
        for (int i = 0; i < entry.Keys.Count; i++)
        {
            var key = entry.Keys[i];
            string token = TimelineController.SceneKeyToken(entry.Id, transformTrack, key.Id);
            DrawKey(token, transformTrack, i, token, origin, y, key.Time, controller.SelectedSceneTransformKeyId == key.Id,
                duration, pixelsPerSecond, () => controller.SelectSceneObjectKey(entry.Id, key.Id, cue: false));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{key.Time:0.000}s");
        }

        if (!HasSceneCueLane) return;
        const string cueTrack = "scene-cue";
        y = 102 * VisualScale;
        DrawTrackBase(origin, y, UiText.T("开始 / 停止", "Start / Stop", "開始・停止"), pixelsPerSecond, cueTrack);
        for (int i = 0; i < entry.Cues.Count; i++)
        {
            var cue = entry.Cues[i];
            string token = TimelineController.SceneKeyToken(entry.Id, cueTrack, cue.Id);
            DrawKey(token, cueTrack, i, token, origin, y, cue.Time, controller.SelectedSceneCueId == cue.Id,
                duration, pixelsPerSecond, () => controller.SelectSceneObjectKey(entry.Id, cue.Id, cue: true));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{cue.Time:0.000}s · {(cue.Start ? UiText.T("开始", "Start", "開始") : UiText.T("停止", "Stop", "停止"))}");
        }
    }

    private IEnumerable<string> SceneObjectRangeTokens(string track, int min, int max, SceneObjectEntry? entry = null)
    {
        entry ??= controller.SelectedSceneObject;
        if (entry == null) return Array.Empty<string>();
        var ids = track switch
        {
            "scene-cue" => entry.Cues.Select(k => k.Id),
            TimelineController.ScenePartLane => controller.SelectedScenePartKeys.Select(k => k.Id),
            _ => entry.Keys.Select(k => k.Id),
        };
        return ids.Skip(min).Take(max - min + 1).Select(id => TimelineController.SceneKeyToken(entry.Id, track, id));
    }

    private void DrawSceneObjectTrackMenu(SceneObjectEntry entry, string track)
    {
        if (!ImGui.BeginPopupContextItem("scene_track_" + track)) return;
        if (ImGui.MenuItem(UiText.T("清理", "Clear", "消去")))
        {
            controller.ClearSceneObjectTrack(entry.Id, track);
            ClearTimelineSelection();
        }
        ImGui.EndPopup();
    }
}
