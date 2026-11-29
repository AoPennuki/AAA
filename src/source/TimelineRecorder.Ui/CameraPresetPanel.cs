#nullable enable
using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed class CameraPresetPanel
{
    private const string SettingsPopup = "##camera_preset_settings";
    private float duration = 3;
    private float distance = 3;
    private float orbit = 90;
    private float requestedDuration;
    private CameraMotionPreset pending;
    private string? effectStatus;

    internal void Draw(TimelineController controller, Action? onGenerated = null, bool presets = true, bool vertical = false)
    {
        if (presets)
        {
            bool follow = controller.CameraPresetsFollowActorRoot;
            if (ImGui.Checkbox(UiText.T("跟随角色根位移轨迹", "Follow Actor Root Track", "ルート移動に追従"), ref follow))
                controller.CameraPresetsFollowActorRoot = follow;
        }

        ImGui.BeginDisabled(!controller.CanEditViewportCameraKey);
        bool bake = ImGui.Button(UiText.T("渲染根位移", "Bake Root Motion", "ルート移動をベイク"));
        ImGui.EndDisabled();
        if (bake)
        {
            if (controller.RenderRootMotionCamera(out bool tooDense, out var missingFollowActor)) { effectStatus = null; onGenerated?.Invoke(); }
            else if (tooDense) effectStatus = UiText.T("根位移切换过密，请缩短需要渲染的区间。", "Too many root-motion boundaries. Shorten the bake range.", "ルート移動の切り替えが多すぎます。ベイク区間を短くしてください。");
            else if (missingFollowActor != null)
            {
                effectStatus = UiText.T("跟随对象缺少可用根轨，请检查绑定与轨道状态。", "A follow target has no usable root track.");
                if (!string.IsNullOrWhiteSpace(missingFollowActor)) effectStatus += " " + missingFollowActor;
            }
            else effectStatus = UiText.T("需要相机关键帧，且所选角色须在该时间段有根位移。",
                "Requires camera keys and actor root movement over the same time range.",
                "カメラキーと同じ時間範囲に、選択したキャラクターのルート移動が必要です。");
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("有跟随绑定时，按镜头各段原绑定烘焙。无跟随绑定时，使用当前角色。",
                "Bake existing follow bindings per shot. For an unbound camera track, use the selected actor."));

        if (UiLayout.Header(UiText.T("呼吸镜", "Breathing Camera", "手持ちカメラ"), initialOpen: true))
        {
            if (presets)
            {
                bool overlay = controller.CameraBreathingOverlayEnabled;
                if (ImGui.Checkbox(UiText.T("叠加到其他运镜", "Overlay on Other Presets", "プリセットに揺れを追加"), ref overlay))
                    controller.CameraBreathingOverlayEnabled = overlay;
            }

            if (ImGui.Button(UiText.T("生成呼吸镜", "Generate Breathing Motion", "手持ちの揺れを生成")))
            {
                if (controller.GenerateBreathingCamera()) { effectStatus = null; onGenerated?.Invoke(); }
                else effectStatus = UiText.T("需要至少两个不同时间的相机关键帧。",
                    "Requires at least two camera keys at different times.",
                    "異なる時刻のカメラキーが2つ以上必要です。");
            }

            float speed = controller.CameraBreathingSpeed;
            float strength = controller.CameraBreathingStrength;
            if (FloatField(UiText.T("摇晃速度", "Sway Speed", "揺れの速さ"), ref speed, .05f, .1f, 4f, "%.2fx"))
                controller.CameraBreathingSpeed = speed;
            if (FloatField(UiText.T("摇晃力度", "Sway Strength", "揺れの強さ"), ref strength, .05f, .05f, 3f, "%.2fx", sameLine: !vertical))
                controller.CameraBreathingStrength = strength;
        }

        if (effectStatus != null) ImGui.TextWrapped(effectStatus);

        if (presets && UiLayout.Header(UiText.T("预设动作", "Preset Motions", "プリセット動作"), initialOpen: true))
        {
            DrawButton(CameraMotionPreset.FixedCut);
            DrawButton(CameraMotionPreset.OrbitLeft, sameLine: !vertical);
            DrawButton(CameraMotionPreset.OrbitRight, sameLine: !vertical);
            DrawButton(CameraMotionPreset.OrbitUp, sameLine: !vertical);
            DrawButton(CameraMotionPreset.OrbitDown, sameLine: !vertical);
            DrawButton(CameraMotionPreset.DollyIn);
            DrawButton(CameraMotionPreset.DollyOut, sameLine: !vertical);
            DrawButton(CameraMotionPreset.DollyZoomIn, sameLine: !vertical);
            DrawButton(CameraMotionPreset.DollyZoomOut, sameLine: !vertical);
            DrawButton(CameraMotionPreset.CraneUp);
            DrawButton(CameraMotionPreset.CraneDown, sameLine: !vertical);
            DrawButton(CameraMotionPreset.TruckLeft, sameLine: !vertical);
            DrawButton(CameraMotionPreset.TruckRight, sameLine: !vertical);
            DrawButton(CameraMotionPreset.PanLeft, sameLine: !vertical);
            DrawButton(CameraMotionPreset.PanRight, sameLine: !vertical);
            DrawButton(CameraMotionPreset.HandheldBreathing);
        }

        if (!presets) return;

        if (ImGui.IsPopupOpen(SettingsPopup))
            ImGui.SetNextWindowSizeConstraints(new Vector2(260, 0), new Vector2(float.MaxValue));
        if (!ImGui.BeginPopup(SettingsPopup)) return;
        ImGui.TextUnformatted(Label(pending));
        FloatField(UiText.T("持续时间", "Duration", "長さ"), ref requestedDuration, .05f, .1f, 120, "%.2fs");
        if (UsesDistance(pending))
            FloatField(UiText.T("移动距离", "Move Distance", "移動距離"), ref distance, .05f, .01f, 200f, "%.2f");
        if (UsesAngle(pending))
            FloatField(UiText.T("环绕角度", "Orbit Degrees", "回転角度"), ref orbit, 1, 1, 359, "%.0f°");

        if (ImGui.Button(UiText.T("生成", "Generate", "生成")))
        {
            controller.AddCameraMotionPreset(pending, requestedDuration, distance, orbit);
            if (pending != CameraMotionPreset.FixedCut) duration = requestedDuration;
            onGenerated?.Invoke();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button(UiText.T("取消", "Cancel", "キャンセル"))) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawButton(CameraMotionPreset preset, bool sameLine = false)
    {
        string label = Label(preset);
        float width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
        if (sameLine) ContinueRow(width);
        if (ImGui.Button(label)) Open(preset);
    }

    private void Open(CameraMotionPreset preset)
    {
        pending = preset;
        requestedDuration = preset == CameraMotionPreset.FixedCut ? .1f : duration;
        ImGui.OpenPopup(SettingsPopup);
    }

    private static float RightEdge() =>
        Math.Min(ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X,
            ImGui.GetWindowDrawList().GetClipRectMax().X);

    private static void ContinueRow(float width)
    {
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= RightEdge())
            ImGui.SameLine();
    }

    private static bool FloatField(string label, ref float value, float speed, float min, float max, string format, bool sameLine = false)
    {
        float labelWidth = ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemInnerSpacing.X;
        float fieldWidth = 96;
        if (sameLine) ContinueRow(fieldWidth + labelWidth);
        float available = RightEdge() - ImGui.GetCursorScreenPos().X;
        bool labelAbove = available < 48 + labelWidth;
        if (labelAbove) ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(Math.Clamp(available - (labelAbove ? 0 : labelWidth), 1, fieldWidth));
        if (!ImGui.DragFloat(labelAbove ? "##" + label : label, ref value, speed, min, max, format,
            ImGuiSliderFlags.AlwaysClamp)) return false;
        value = Math.Clamp(value, min, max);
        return true;
    }

    private static bool UsesAngle(CameraMotionPreset preset) =>
        preset is CameraMotionPreset.OrbitLeft or CameraMotionPreset.OrbitRight or CameraMotionPreset.OrbitUp or
            CameraMotionPreset.OrbitDown or CameraMotionPreset.PanLeft or CameraMotionPreset.PanRight;

    private static bool UsesDistance(CameraMotionPreset preset) =>
        preset is CameraMotionPreset.DollyIn or CameraMotionPreset.DollyOut or CameraMotionPreset.DollyZoomIn or
            CameraMotionPreset.DollyZoomOut or CameraMotionPreset.CraneUp or CameraMotionPreset.CraneDown or
            CameraMotionPreset.TruckLeft or CameraMotionPreset.TruckRight or CameraMotionPreset.HandheldBreathing;

    private static string Label(CameraMotionPreset preset) => preset switch
    {
        CameraMotionPreset.HandheldBreathing => UiText.T("手持呼吸镜", "Handheld Sway", "手持ちの揺れ"),
        CameraMotionPreset.FixedCut => UiText.T("固定切镜", "Fixed Cut", "固定カット"),
        CameraMotionPreset.OrbitLeft => UiText.T("左环绕", "Orbit Left", "左回り"),
        CameraMotionPreset.OrbitRight => UiText.T("右环绕", "Orbit Right", "右回り"),
        CameraMotionPreset.OrbitUp => UiText.T("向上环绕", "Orbit Up", "上回り"),
        CameraMotionPreset.OrbitDown => UiText.T("向下环绕", "Orbit Down", "下回り"),
        CameraMotionPreset.DollyIn => UiText.T("慢推近", "Slow Dolly In", "ドリーイン"),
        CameraMotionPreset.DollyOut => UiText.T("慢拉远", "Slow Dolly Out", "ドリーアウト"),
        CameraMotionPreset.DollyZoomIn => UiText.T("希区柯克推近", "Dolly Zoom In", "ドリーズームイン"),
        CameraMotionPreset.DollyZoomOut => UiText.T("希区柯克拉远", "Dolly Zoom Out", "ドリーズームアウト"),
        CameraMotionPreset.CraneUp => UiText.T("向上推动", "Crane Up", "クレーンアップ"),
        CameraMotionPreset.CraneDown => UiText.T("向下推动", "Crane Down", "クレーンダウン"),
        CameraMotionPreset.TruckLeft => UiText.T("左横移", "Truck Left", "左へ並行移動"),
        CameraMotionPreset.TruckRight => UiText.T("右横移", "Truck Right", "右へ並行移動"),
        CameraMotionPreset.PanLeft => UiText.T("左摇镜", "Pan Left", "左パン"),
        CameraMotionPreset.PanRight => UiText.T("右摇镜", "Pan Right", "右パン"),
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };
}
