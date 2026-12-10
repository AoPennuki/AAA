#nullable enable
using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using HMSync.Services;

namespace TimelineRecorder.Ui;

internal sealed partial class HyWorldPanel
{
    private bool carpetBarOpen;

    private void DrawCarpetControls()
    {
        if (!UiLayout.Header(UiText.T("地毯碰撞", "Carpet Collision", "カーペット衝突") + "###aaa_carpet", initialOpen: false))
            return;

        DrawCarpetToggle();
        if (ImGui.SmallButton(UiText.T("打开独立控制栏", "Open Control Bar", "操作バーを開く") + "###carpet_bar_open"))
            carpetBarOpen = true;
        DrawCarpetSlopes();
        DrawCarpetShowRings();
        if (UiLayout.Header(CarpetSettingsLabel + "###carpet_settings", initialOpen: false))
            DrawCarpetSettings();
    }

    internal void CloseCarpetBar() => carpetBarOpen = false;

    internal bool DrawCarpet()
    {
        DrawCarpetOverlay();
        if (!carpetBarOpen) return false;

        bool expanded = ImGui.Begin(
            UiText.T("地毯碰撞", "Carpet Collision", "カーペット衝突") + "###aaa_carpet_bar",
            ref carpetBarOpen, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);
        try
        {
            if (!expanded) return ImGui.IsWindowHovered();
            DrawCarpetToggle();
            ImGui.SameLine();
            DrawCarpetSlopes();
            ImGui.SameLine();
            DrawCarpetShowRings();
            ImGui.SameLine();
            if (ImGui.SmallButton(CarpetSettingsLabel + "###carpet_bar_settings"))
                ImGui.OpenPopup("##carpet_settings_popup");
            bool hovered = false;
            if (ImGui.BeginPopup("##carpet_settings_popup"))
            {
                try
                {
                    ImGui.PushItemWidth(115);
                    try { DrawCarpetSettings(); }
                    finally { ImGui.PopItemWidth(); }
                    hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
                }
                finally { ImGui.EndPopup(); }
            }
            return hovered || ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        }
        finally { ImGui.End(); }
    }

    private static string CarpetSettingsLabel => UiText.T("参数设置", "Settings", "設定");

    private void DrawCarpetToggle()
    {
        bool enabled = carpet.Service.On;
        bool canEnable = runtime.CanControlActor;
        ImGui.BeginDisabled(!enabled && !canEnable);
        if (ImGui.Checkbox(UiText.T("地毯", "Carpet", "カーペット") + "###carpet_enabled", ref enabled))
            carpet.QueueEnabled(enabled);
        ImGui.EndDisabled();

        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        if (!canEnable)
            ImGui.SetTooltip(UiText.T("请先加载自由世界地图。", "Load a Free World map first.", "先に自由世界のマップを読み込んでください。"));
        else if (carpet.SceneUnavailable)
            ImGui.SetTooltip(UiText.T("原生碰撞接口或场景暂不可用。", "The native collision interface or scene is unavailable.",
                "ネイティブ衝突機能またはシーンを利用できません。"));
    }

    private void DrawCarpetSlopes()
    {
        var service = carpet.Service;
        if (ImGui.SmallButton(UiText.T("平地", "Flat", "平地"))) service.SetPitchFlat();
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("上坡", "Uphill", "上り坂"))) service.SetPitchUphill();
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.T("下坡", "Downhill", "下り坂"))) service.SetPitchDownhill();
    }

    private void DrawCarpetShowRings()
    {
        var service = carpet.Service;
        if (ImGui.Checkbox(UiText.T("显示范围", "Show Range", "範囲を表示"), ref service.ShowRings))
            service.SaveTunables();
    }

    private void DrawCarpetSettings()
    {
        var service = carpet.Service;
        bool save = DrawCarpetValue(UiText.T("碰撞范围", "Radius", "衝突範囲"), ref service.Radius, CarpetService.MinRadius, 100);
        save |= DrawCarpetValue(UiText.T("生成间距", "Spacing", "生成間隔"), ref service.Step, CarpetService.MinStep, 50);
        if (ImGui.DragInt(UiText.T("保留碰撞数", "Retained Patches", "保持数"), ref service.Trail,
            1, 1, CarpetService.MaxTrail, "%d", ImGuiSliderFlags.AlwaysClamp))
            service.Trail = Math.Clamp(service.Trail, 1, CarpetService.MaxTrail);
        save |= ImGui.IsItemDeactivatedAfterEdit();
        save |= DrawCarpetValue(UiText.T("方向前置", "Look-ahead", "進行方向の先行距離"), ref service.LeadBase, 0, 50);
        save |= DrawCarpetValue(UiText.T("速度补偿", "Speed Compensation", "速度補正"), ref service.LeadPerSpeed, 0, 10);
        save |= DrawCarpetValue(UiText.T("坡度步进", "Slope Step", "傾斜の段差"), ref service.Pitch, -50, 50);
        save |= DrawCarpetValue(UiText.T("初始高度偏移", "Initial Height Offset", "初期高さオフセット"), ref service.DropOffset, -1000, 1000);
        if (save) service.SaveTunables();
        if (ImGui.SmallButton(UiText.T("恢复地毯默认参数", "Restore Carpet Defaults", "カーペット設定を初期化")))
            service.ResetToDefaults();
    }

    private static bool DrawCarpetValue(string label, ref float value, float minimum, float maximum)
    {
        float edited = value;
        if (ImGui.DragFloat(label, ref edited, .02f, minimum, maximum, "%.2f", ImGuiSliderFlags.AlwaysClamp) &&
            float.IsFinite(edited))
            value = Math.Clamp(edited, minimum, maximum);
        return ImGui.IsItemDeactivatedAfterEdit();
    }

    private void DrawCarpetOverlay()
    {
        var service = carpet.Service;
        if (!service.On || !service.ShowRings) return;

        var patches = service.Footprints;
        var draw = ImGui.GetBackgroundDrawList();
        for (int patch = 0; patch < patches.Length; patch++)
        {
            var (center, radius) = patches[patch];
            uint color = patch == 0 ? 0xFF4040FF : 0xFF40FF40;
            Vector2 previous = default;
            bool havePrevious = false;
            for (int point = 0; point <= 24; point++)
            {
                float angle = point * (MathF.Tau / 24f);
                var world = center + new Vector3(MathF.Cos(angle) * radius, .05f, MathF.Sin(angle) * radius);
                if (gameGui.WorldToScreen(world, out var screen))
                {
                    if (havePrevious) draw.AddLine(previous, screen, color, 1.5f);
                    previous = screen;
                    havePrevious = true;
                }
                else havePrevious = false;
            }
        }
    }
}
