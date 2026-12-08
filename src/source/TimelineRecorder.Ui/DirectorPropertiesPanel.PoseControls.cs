#nullable enable
using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private readonly ActorBoneId[][] listedHandBones = [[], []];
    private readonly int[] handSpreadMasks = [TimelineController.AllHandSpreadFingers, TimelineController.AllHandSpreadFingers];
    private bool fingerUndo;

    private void RefreshWorkspaceBoneList()
    {
        double now = ImGui.GetTime();
        if (now < nextBoneListRefresh) return;
        listedBones = controller.ListActorBones();
        var fingers = listedBones.Where(bone => bone.Slot == ActorBoneSlot.Character &&
            ActorBoneGroups.Includes(ActorBoneGroup.Fingers, bone, "")).ToArray();
        listedHandBones[0] = fingers.Where(bone => bone.Name.EndsWith("_l", StringComparison.Ordinal)).ToArray();
        listedHandBones[1] = fingers.Where(bone => bone.Name.EndsWith("_r", StringComparison.Ordinal)).ToArray();
        nextBoneListRefresh = now + .5;
    }

    private void DrawHandPoseControls(TimelineActorEntity actor)
    {
        RefreshWorkspaceBoneList();
        bool editable = controller.IsActorTrackEnabled(actor.Id, ActorBoneLanes.Body);
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) fingerUndo = false;
        DrawHand(0, UiText.T("左手", "Left Hand", "左手"));
        DrawHand(1, UiText.T("右手", "Right Hand", "右手"));

        void DrawHand(int hand, string label)
        {
            var bones = listedHandBones[hand];
            if (bones.Length == 0 || !UiLayout.Header(label, initialOpen: true)) return;
            bool right = hand == 1;
            var values = controller.ReadHandCurl(bones, right);
            ImGui.PushID(hand);
            ImGui.BeginDisabled(!editable);
            if (ImGui.Button(UiText.T("握拳", "Fist", "握る"))) SetHand(1);
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("张开", "Open Hand", "開く"))) SetHand(0);
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("重置", "Reset", "リセット") + "##hand"))
            {
                if (controller.ResetHandPose(bones, right)) values = controller.ReadHandCurl(bones, right);
            }

            var spread = controller.ReadHandSpread(bones, right, handSpreadMasks[hand]);
            ImGui.BeginDisabled(!spread.HasValue);
            float spreadPercent = (spread ?? 0f) * 100;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##finger_spread", ref spreadPercent, TimelineController.HandSpreadMinimum * 100,
                    TimelineController.HandSpreadMaximum * 100,
                    UiText.T("侧向张开 %.0f%%", "Finger Spread %.0f%%", "指の開き %.0f%%"), ImGuiSliderFlags.AlwaysClamp) &&
                controller.PreviewHandSpread(bones, right, spreadPercent / 100, !fingerUndo, handSpreadMasks[hand]))
            {
                fingerUndo = true;
                spread = spreadPercent / 100;
            }
            ImGui.EndDisabled();

            string[] fingers = [UiText.T("1 拇指", "1 Thumb", "1 親指"), UiText.T("2 食指", "2 Index", "2 人差し指"),
                UiText.T("3 中指", "3 Middle", "3 中指"), UiText.T("4 无名指", "4 Ring", "4 薬指"),
                UiText.T("5 小指", "5 Little", "5 小指")];
            float available = ImGui.GetContentRegionAvail().X;
            var style = ImGui.GetStyle();
            float checkWidth = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + fingers.Max(name => ImGui.CalcTextSize(name).X);
            float sliderWidth = Math.Max(1, available - checkWidth - style.ItemSpacing.X);
            for (int finger = 0; finger < fingers.Length; finger++)
            {
                ImGui.SetNextItemWidth(sliderWidth);
                ImGui.BeginDisabled(!values[finger].HasValue);
                float percent = values[finger].GetValueOrDefault() * 100;
                bool changed = ImGui.SliderFloat("##curl" + finger, ref percent, -20, 100, "%.0f%%", ImGuiSliderFlags.AlwaysClamp);
                if (changed && controller.PreviewHandCurl(bones, right, finger, percent / 100, !fingerUndo))
                    fingerUndo = true;
                ImGui.EndDisabled();
                ImGui.SameLine();
                int bit = 1 << finger;
                bool include = (handSpreadMasks[hand] & bit) != 0;
                if (ImGui.Checkbox(fingers[finger] + "##spread", ref include))
                {
                    float target = include ? spread.GetValueOrDefault() : 0;
                    var current = controller.ReadHandSpread(bones, right, bit);
                    if (!current.HasValue || Math.Abs(current.Value - target) < .001f ||
                        controller.PreviewHandSpread(bones, right, target, remember: true, fingerMask: bit))
                    {
                        handSpreadMasks[hand] ^= bit;
                    }
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.T("参与侧向张开", "Include in Finger Spread", "指の開きの対象"));
            }
            ImGui.EndDisabled();
            ImGui.PopID();

            void SetHand(float amount)
            {
                if (controller.PreviewHandCurl(bones, right, null, amount, remember: true))
                    values = controller.ReadHandCurl(bones, right);
            }
        }
    }

}
