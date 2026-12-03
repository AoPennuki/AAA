#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private static readonly ActorFaceControl[] mouthControls =
    [
        ActorFaceControl.JawOpen, ActorFaceControl.MouthWidth, ActorFaceControl.JawSide, ActorFaceControl.LipPucker,
        ActorFaceControl.UpperLipLift, ActorFaceControl.LowerLipDrop,
        ActorFaceControl.LeftUpperLipLift, ActorFaceControl.RightUpperLipLift,
        ActorFaceControl.LeftLowerLipDrop, ActorFaceControl.RightLowerLipDrop,
        ActorFaceControl.LeftMouthCorner, ActorFaceControl.RightMouthCorner,
        ActorFaceControl.LeftMouthPull, ActorFaceControl.RightMouthPull
    ];
    private static readonly ActorFaceControl[] eyeAndBrowControls =
    [
        ActorFaceControl.LeftEyeHorizontal, ActorFaceControl.LeftEyeVertical,
        ActorFaceControl.RightEyeHorizontal, ActorFaceControl.RightEyeVertical,
        ActorFaceControl.LeftUpperLid, ActorFaceControl.RightUpperLid,
        ActorFaceControl.LeftLid, ActorFaceControl.RightLid, ActorFaceControl.LeftLowerLid, ActorFaceControl.RightLowerLid,
        ActorFaceControl.LeftBrow, ActorFaceControl.RightBrow, ActorFaceControl.LeftInnerBrow, ActorFaceControl.RightInnerBrow
    ];
    private static readonly ActorFaceControl[] cheekAndNoseControls =
    [
        ActorFaceControl.LeftCheek, ActorFaceControl.RightCheek, ActorFaceControl.LeftNostril, ActorFaceControl.RightNostril
    ];
    private static readonly ActorFaceControl[] teethAndTongueControls =
    [
        ActorFaceControl.UpperTeeth, ActorFaceControl.LowerTeeth, ActorFaceControl.TongueBase,
        ActorFaceControl.TongueMiddle, ActorFaceControl.TongueTip, ActorFaceControl.TongueForward,
        ActorFaceControl.TongueSide
    ];
    private bool faceSlidersEnabled = true;
    private bool faceSyncSides;
    private bool faceExtendedRange;
    private (ActorFaceControl Control, bool Numeric)? faceControlEdit;
    private double nextFaceProfileRefresh;
    private Dictionary<ActorFaceControl, float> faceControlValues = new();
    private float lastFaceControllerTime;
    private int faceControllerHistoryRevision;
    private string? faceControlStatus;
    private bool expressionSyncSides = true;
    private float expressionStrength = 1f;
    private string? expressionEdit;
    private bool expressionUndo;

    private void DrawFaceController()
    {
        double now = ImGui.GetTime();
        if (faceControlEdit == null && (now >= nextFaceProfileRefresh ||
            (!controller.IsDirectorPlaying && lastFaceControllerTime != controller.DirectorCurrentTime) ||
            faceControllerHistoryRevision != controller.BoneDraftHistoryRevision))
        {
            faceControlValues = controller.ReadSelectedFaceControls();
            lastFaceControllerTime = controller.DirectorCurrentTime;
            faceControllerHistoryRevision = controller.BoneDraftHistoryRevision;
            nextFaceProfileRefresh = now + .5;
        }
        if (faceControlValues.Count == 0)
        {
            ImGui.TextWrapped(UiText.T("这个模型暂时没有可绑定的表情骨骼。", "No supported expression bones are available for this model."));
            return;
        }

        bool editing = false;
        ImGui.Checkbox(UiText.T("旧滑块左右同步", "Sync legacy sliders", "旧スライダー左右同期"), ref faceSyncSides);
        ImGui.Checkbox(UiText.T("250% 上限", "250% Range", "上限 250%"), ref faceExtendedRange);
        DrawFaceSliders(UiText.T("嘴部、唇部与嘴角", "Mouth, Lips and Corners", "口・唇・口角"), mouthControls, ref editing, initialOpen: true);
        DrawFaceSliders(UiText.T("眼球、眼睑与眉毛", "Eyes, Eyelids and Brows", "眼球・まぶた・眉"), eyeAndBrowControls, ref editing, initialOpen: true);
        DrawFaceSliders(UiText.T("脸颊与鼻翼", "Cheeks and Nostrils", "頬・小鼻"), cheekAndNoseControls, ref editing);
        DrawFaceSliders(UiText.T("牙齿与舌头", "Teeth and Tongue", "歯と舌"), teethAndTongueControls, ref editing);
        DrawKtisisExpressionSliders(ref editing);
        if (!editing && faceControlEdit != null)
        {
            faceControlEdit = null;
            nextFaceProfileRefresh = 0;
        }

        var interpolation = DrawBoneKeyOptions();
        if (ImGui.Button(UiText.T("记录表情关键帧", "Key Expression", "表情キーを追加")))
        {
            bool added = controller.AddSelectedFaceControlKeys(interpolation);
            faceControlStatus = added ? null : UiText.T("表情关键帧未能写入。", "The expression key could not be recorded.");
            if (added)
            {
                state.ActiveTimelineTrack = ActorBoneLanes.Face;
                nextFaceProfileRefresh = 0;
            }
        }
        ImGui.SameLine();
        if (ImGui.Button(UiText.T("表情归零", "Neutral", "表情を初期化")))
        {
            if (controller.PreviewNeutralFace())
            {
                nextFaceProfileRefresh = 0;
                faceControlStatus = null;
            }
        }
        ImGui.BeginDisabled(!controller.HasFaceControlPreview);
        if (ImGui.Button(UiText.T("还原预览", "Reset Preview", "プレビューを解除")))
        {
            controller.ClearFaceControlPreview();
            nextFaceProfileRefresh = 0;
            faceControlStatus = null;
        }
        ImGui.EndDisabled();
        if (faceControlStatus != null) ImGui.TextWrapped(faceControlStatus);
    }

    private void DrawKtisisExpressionSliders(ref bool editing)
    {
        if (!UiLayout.Header(UiText.T("Ktisis Expressions", "Ktisis Expressions", "Ktisis Expressions"), initialOpen: true))
            return;
        ImGui.Checkbox(UiText.T("左右同步", "Sync Left / Right", "左右を同期"), ref expressionSyncSides);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(80, ImGui.GetContentRegionAvail().X * .42f));
        ImGui.SliderFloat("##expression_strength", ref expressionStrength, 1f, faceExtendedRange ? 2.5f : 1.5f,
            UiText.T("力度 %.1fx", "Strength %.1fx", "強度 %.1fx"));
        editing |= DrawExpressionPair("BrowUp", UiText.T("眉毛上提", "Brow Up", "眉上げ"), ActorFaceControl.ExpressionBrowUpLeft, ActorFaceControl.ExpressionBrowUpRight);
        editing |= DrawExpressionPair("BrowFurrow", UiText.T("眉间挤压", "Brow Furrow", "眉間を寄せる"), ActorFaceControl.ExpressionBrowFurrowLeft, ActorFaceControl.ExpressionBrowFurrowRight);
        editing |= DrawExpressionPair("Blink", UiText.T("眨眼", "Blink", "まばたき"), ActorFaceControl.ExpressionBlinkLeft, ActorFaceControl.ExpressionBlinkRight);
        editing |= DrawExpressionPair("EyeWide", UiText.T("睁眼", "Eye Wide", "目を見開く"), ActorFaceControl.ExpressionEyeWideLeft, ActorFaceControl.ExpressionEyeWideRight);
        editing |= DrawExpressionPair("CheekRaise", UiText.T("颊部上提", "Cheek Raise", "頬上げ"), ActorFaceControl.ExpressionCheekRaiseLeft, ActorFaceControl.ExpressionCheekRaiseRight);
        editing |= DrawExpressionPair("Smile", UiText.T("微笑", "Smile", "Smile"), ActorFaceControl.ExpressionSmileLeft, ActorFaceControl.ExpressionSmileRight);
        editing |= DrawExpressionPair("Grin", UiText.T("咧嘴", "Grin", "Grin"), ActorFaceControl.ExpressionGrinLeft, ActorFaceControl.ExpressionGrinRight);
        editing |= DrawExpressionPair("Frown", UiText.T("皱嘴", "Frown", "Frown"), ActorFaceControl.ExpressionFrownLeft, ActorFaceControl.ExpressionFrownRight);
        editing |= DrawExpression("Pucker", UiText.T("嘟嘴", "Lip Pucker", "Lip Pucker"), ActorFaceControl.ExpressionLipPucker);
        editing |= DrawExpression("UpperLip", UiText.T("上唇开启", "Upper Lip Open", "Upper Lip Open"), ActorFaceControl.ExpressionUpperLipOpen);
        editing |= DrawExpression("LowerLip", UiText.T("下唇开启", "Lower Lip Open", "Lower Lip Open"), ActorFaceControl.ExpressionLowerLipOpen);
        editing |= DrawExpression("Jaw", UiText.T("下颌开启", "Jaw Open", "Jaw Open"), ActorFaceControl.ExpressionJawOpen);

        bool DrawExpressionPair(string key, string label, ActorFaceControl left, ActorFaceControl right)
        {
            float available = ImGui.GetContentRegionAvail().X;
            float spacing = ImGui.GetStyle().ItemSpacing.X;
            float resetWidth = ImGui.GetFrameHeight();
            float width = Math.Max(1,
                (available - ImGui.CalcTextSize(label).X - resetWidth * 2 - spacing * 4) * .5f);
            bool hasLeft = faceControlValues.ContainsKey(left), hasRight = faceControlValues.ContainsKey(right);
            if (!hasLeft && !hasRight) return false;
            bool active = DrawExpression(key + "_L", label + " L", left, width, showLabel: false, paired: right);
            if (hasLeft && hasRight) ImGui.SameLine();
            active |= DrawExpression(key + "_R", label + " R", right, width, showLabel: false, paired: left);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            return active;
        }

        bool DrawExpression(string key, string label, ActorFaceControl control, float width = -1, bool showLabel = true,
            ActorFaceControl? paired = null)
        {
            if (!faceControlValues.TryGetValue(control, out float value)) return false;
            float limit = faceExtendedRange
                ? Math.Max(expressionStrength, MathF.Ceiling(value * 10) / 10)
                : 1.5f;
            float resetWidth = ImGui.GetFrameHeight();
            ImGui.PushID("ktisis_expression_" + key);
            if (showLabel)
                width = Math.Max(1, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(label).X -
                    resetWidth - ImGui.GetStyle().ItemSpacing.X * 2);
            ImGui.SetNextItemWidth(width);
            string format = label.EndsWith(" L", StringComparison.Ordinal) ? "%.3f L" :
                label.EndsWith(" R", StringComparison.Ordinal) ? "%.3f R" : "%.3f";
            bool changed = ImGui.SliderFloat("##value", ref value, 0, limit, format, ImGuiSliderFlags.AlwaysClamp);
            bool active = ImGui.IsItemActive();
            bool started = ImGui.IsItemActivated();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(label);
            ImGui.SameLine();
            bool reset = DrawFaceResetButton(label, controller.HasFaceControlOverride(control) ||
                paired is { } pairedControl && controller.HasFaceControlOverride(pairedControl), resetWidth);
            if (showLabel) { ImGui.SameLine(); ImGui.TextUnformatted(label); }
            if (reset)
            {
                bool applied = controller.ResetFaceControl(control, remember: true, paired);
                if (applied)
                {
                    var restored = controller.ReadSelectedFaceControls();
                    if (restored.TryGetValue(control, out var restoredValue)) faceControlValues[control] = restoredValue;
                    if (paired is { } other && restored.TryGetValue(other, out restoredValue)) faceControlValues[other] = restoredValue;
                    expressionEdit = null;
                    expressionUndo = false;
                    nextFaceProfileRefresh = 0;
                }
                faceControlStatus = applied ? null : UiText.T("当前面部姿态暂不可编辑。", "The current facial pose is unavailable.");
                active = false;
            }
            else if (changed)
            {
                bool remember = expressionEdit != key || (!expressionUndo && started);
                var synchronized = expressionSyncSides && paired is { } other && faceControlValues.ContainsKey(other) ? paired : null;
                bool applied = controller.PreviewFaceControl(control, value, remember, synchronized);
                if (applied)
                {
                    faceControlValues[control] = value;
                    if (synchronized is { } synchronizedControl) faceControlValues[synchronizedControl] = value;
                    expressionEdit = key;
                    expressionUndo = true;
                }
                faceControlStatus = applied ? null : UiText.T("当前面部姿态暂不可编辑。", "The current facial pose is unavailable.");
            }
            if (!active && expressionEdit == key)
            {
                expressionEdit = null;
                expressionUndo = false;
            }
            ImGui.PopID();
            return active;
        }
    }

    private void DrawFaceSliders(string label, ActorFaceControl[] controls, ref bool editing, bool initialOpen = false)
    {
        if (!controls.Any(faceControlValues.ContainsKey) || !UiLayout.Header(label, initialOpen: initialOpen))
            return;

        var style = ImGui.GetStyle();
        float available = ImGui.GetContentRegionAvail().X;
        float spacing = style.ItemSpacing.X;
        float labelWidth = controls.Where(faceControlValues.ContainsKey)
            .Max(control => ImGui.CalcTextSize(FaceControlLabel(control)).X);
        float numberWidth = ImGui.CalcTextSize("-250").X + style.FramePadding.X * 2 +
            (ImGui.GetFrameHeight() + style.ItemInnerSpacing.X) * 2;
        float resetWidth = ImGui.GetFrameHeight();
        float inlineSlider = available - numberWidth - resetWidth - labelWidth - spacing * 3;
        bool inlineLabel = inlineSlider >= ImGui.CalcTextSize("-250%").X + style.FramePadding.X * 2;
        float sliderWidth = Math.Max(1, inlineLabel ? inlineSlider : available - numberWidth - resetWidth - spacing * 2);
        foreach (var control in controls)
        {
            if (!faceControlValues.TryGetValue(control, out float value)) continue;
            float minimumValue = ActorFaceControls.IsMouthControl(control) && !faceExtendedRange
                ? -1.5f : ActorFaceControls.Minimum(control);
            float maximumValue = faceExtendedRange ? 2.5f : 1.5f;
            int minimum = (int)MathF.Round(minimumValue * 100);
            int maximum = (int)MathF.Round(maximumValue * 100);
            int percent = Math.Clamp((int)MathF.Round(value * 100, MidpointRounding.AwayFromZero), minimum, maximum);
            string controlLabel = FaceControlLabel(control);
            ImGui.PushID((int)control);
            if (!inlineLabel) ImGui.TextUnformatted(controlLabel);

            ImGui.SetNextItemWidth(sliderWidth);
            bool sliderChanged = ImGui.SliderInt("##slider", ref percent, minimum, maximum, "%d%%", ImGuiSliderFlags.NoInput);
            bool sliderActive = ImGui.IsItemActive();
            bool sliderStarted = ImGui.IsItemActivated();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Min(numberWidth, Math.Max(1, available - sliderWidth - resetWidth - spacing * 2)));
            bool numberChanged = ImGui.InputInt("##percent", ref percent, 1, 1);
            bool numberActive = ImGui.IsItemActive();
            bool numberStarted = ImGui.IsItemActivated();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{minimum}% ~ {maximum}%");
            ImGui.SameLine();
            var pairedControl = faceSyncSides ? PairedFaceControl(control) : null;
            bool reset = DrawFaceResetButton(controlLabel, controller.HasFaceControlOverride(control) ||
                pairedControl is { } pairedOverride && controller.HasFaceControlOverride(pairedOverride), resetWidth);
            if (inlineLabel)
            {
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(controlLabel);
            }

            float amount = Math.Clamp(percent, minimum, maximum) / 100f;
            if (reset)
            {
                bool changed = controller.ResetFaceControl(control, remember: true, pairedControl);
                if (changed)
                {
                    var restored = controller.ReadSelectedFaceControls();
                    if (restored.TryGetValue(control, out var restoredValue)) faceControlValues[control] = restoredValue;
                    if (pairedControl is { } paired && restored.TryGetValue(paired, out restoredValue)) faceControlValues[paired] = restoredValue;
                    faceControlEdit = null;
                    nextFaceProfileRefresh = 0;
                }
                faceControlStatus = changed ? null : UiText.T("当前面部姿态暂不可编辑。", "The current facial pose is unavailable.");
            }
            else if ((sliderChanged || numberChanged) && amount != value)
            {
                var edit = (control, numberChanged);
                bool changed = controller.PreviewFaceControl(control, amount,
                    remember: faceControlEdit != edit || (numberChanged ? numberStarted : sliderStarted));
                if (changed)
                {
                    faceControlEdit = edit;
                    faceControlValues[control] = amount;
                    if (faceSyncSides && PairedFaceControl(control) is { } paired && faceControlValues.ContainsKey(paired))
                    {
                        controller.PreviewFaceControl(paired, amount, remember: false);
                        faceControlValues[paired] = amount;
                    }
                }
                faceControlStatus = changed ? null : UiText.T("当前面部姿态暂不可编辑。", "The current facial pose is unavailable.");
            }
            if (faceControlEdit is { } active && active.Control == control && (active.Numeric ? numberActive : sliderActive))
                editing = true;
            ImGui.PopID();
        }

    }

    private static ActorFaceControl? PairedFaceControl(ActorFaceControl control) => control switch
    {
        ActorFaceControl.LeftLid => ActorFaceControl.RightLid,
        ActorFaceControl.RightLid => ActorFaceControl.LeftLid,
        ActorFaceControl.LeftUpperLid => ActorFaceControl.RightUpperLid,
        ActorFaceControl.RightUpperLid => ActorFaceControl.LeftUpperLid,
        ActorFaceControl.LeftLowerLid => ActorFaceControl.RightLowerLid,
        ActorFaceControl.RightLowerLid => ActorFaceControl.LeftLowerLid,
        ActorFaceControl.LeftBrow => ActorFaceControl.RightBrow,
        ActorFaceControl.RightBrow => ActorFaceControl.LeftBrow,
        ActorFaceControl.LeftInnerBrow => ActorFaceControl.RightInnerBrow,
        ActorFaceControl.RightInnerBrow => ActorFaceControl.LeftInnerBrow,
        ActorFaceControl.LeftMouthCorner => ActorFaceControl.RightMouthCorner,
        ActorFaceControl.RightMouthCorner => ActorFaceControl.LeftMouthCorner,
        ActorFaceControl.LeftMouthPull => ActorFaceControl.RightMouthPull,
        ActorFaceControl.RightMouthPull => ActorFaceControl.LeftMouthPull,
        ActorFaceControl.LeftUpperLipLift => ActorFaceControl.RightUpperLipLift,
        ActorFaceControl.RightUpperLipLift => ActorFaceControl.LeftUpperLipLift,
        ActorFaceControl.LeftLowerLipDrop => ActorFaceControl.RightLowerLipDrop,
        ActorFaceControl.RightLowerLipDrop => ActorFaceControl.LeftLowerLipDrop,
        ActorFaceControl.LeftCheek => ActorFaceControl.RightCheek,
        ActorFaceControl.RightCheek => ActorFaceControl.LeftCheek,
        ActorFaceControl.LeftNostril => ActorFaceControl.RightNostril,
        ActorFaceControl.RightNostril => ActorFaceControl.LeftNostril,
        ActorFaceControl.LeftEyeHorizontal => ActorFaceControl.RightEyeHorizontal,
        ActorFaceControl.RightEyeHorizontal => ActorFaceControl.LeftEyeHorizontal,
        ActorFaceControl.LeftEyeVertical => ActorFaceControl.RightEyeVertical,
        ActorFaceControl.RightEyeVertical => ActorFaceControl.LeftEyeVertical,
        _ => null,
    };

    private static bool DrawFaceResetButton(string label, bool enabled, float size)
    {
        if (!enabled) ImGui.BeginDisabled();
        bool clicked = ImGui.Button("##reset_face_control", new Vector2(size));
        var center = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * .5f;
        var draw = ImGui.GetWindowDrawList();
        uint color = ImGui.GetColorU32(ImGuiCol.Text);
        float radius = size * .23f;
        draw.PathArcTo(center, radius, -.65f, 4.7f, 15);
        draw.PathStroke(color, ImDrawFlags.None, Math.Max(1, size * .07f));
        var tip = center + new Vector2(0, -radius);
        draw.AddTriangleFilled(tip + new Vector2(radius * .42f, 0),
            tip + new Vector2(-radius * .43f, -radius * .53f),
            tip + new Vector2(-radius * .43f, radius * .53f), color);
        if (!enabled) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.T($"还原 {label} 到当前原始姿态", $"Restore {label} to its underlying pose"));
        return clicked;
    }

    private static string FaceControlLabel(ActorFaceControl control) => control switch
    {
        ActorFaceControl.JawOpen => UiText.T("张嘴", "Jaw Open", "口の開き"),
        ActorFaceControl.LeftLid => UiText.T("左眼开合", "Left Eye Closure", "左目の開閉"),
        ActorFaceControl.RightLid => UiText.T("右眼开合", "Right Eye Closure", "右目の開閉"),
        ActorFaceControl.LeftUpperLid => UiText.T("左上眼睑", "Left Upper Eyelid", "左上まぶた"),
        ActorFaceControl.RightUpperLid => UiText.T("右上眼睑", "Right Upper Eyelid", "右上まぶた"),
        ActorFaceControl.LeftEyeHorizontal => UiText.T("左眼球水平", "Left Eye Horizontal", "左眼球・水平"),
        ActorFaceControl.LeftEyeVertical => UiText.T("左眼球垂直", "Left Eye Vertical", "左眼球・垂直"),
        ActorFaceControl.RightEyeHorizontal => UiText.T("右眼球水平", "Right Eye Horizontal", "右眼球・水平"),
        ActorFaceControl.RightEyeVertical => UiText.T("右眼球垂直", "Right Eye Vertical", "右眼球・垂直"),
        ActorFaceControl.LeftBrow => UiText.T("左眉高低", "Left Brow", "左眉の高さ"),
        ActorFaceControl.RightBrow => UiText.T("右眉高低", "Right Brow", "右眉の高さ"),
        ActorFaceControl.LeftMouthCorner => UiText.T("左嘴角", "Left Mouth Corner", "左口角"),
        ActorFaceControl.RightMouthCorner => UiText.T("右嘴角", "Right Mouth Corner", "右口角"),
        ActorFaceControl.MouthWidth => UiText.T("嘴巴宽窄", "Mouth Width", "口の幅"),
        ActorFaceControl.JawSide => UiText.T("下颌左右", "Jaw Side", "あごの左右"),
        ActorFaceControl.UpperLipLift => UiText.T("上唇升降", "Upper Lip", "上唇"),
        ActorFaceControl.LowerLipDrop => UiText.T("下唇升降", "Lower Lip", "下唇"),
        ActorFaceControl.LipPucker => UiText.T("嘟嘴", "Pucker", "唇をすぼめる"),
        ActorFaceControl.LeftLowerLid => UiText.T("左下眼睑", "Left Lower Lid", "左下まぶた"),
        ActorFaceControl.RightLowerLid => UiText.T("右下眼睑", "Right Lower Lid", "右下まぶた"),
        ActorFaceControl.LeftInnerBrow => UiText.T("左眉内侧", "Left Inner Brow", "左眉の内側"),
        ActorFaceControl.RightInnerBrow => UiText.T("右眉内侧", "Right Inner Brow", "右眉の内側"),
        ActorFaceControl.LeftCheek => UiText.T("左脸颊", "Left Cheek", "左頬"),
        ActorFaceControl.RightCheek => UiText.T("右脸颊", "Right Cheek", "右頬"),
        ActorFaceControl.LeftMouthPull => UiText.T("左嘴角横拉", "Left Corner Pull", "左口角を横に引く"),
        ActorFaceControl.RightMouthPull => UiText.T("右嘴角横拉", "Right Corner Pull", "右口角を横に引く"),
        ActorFaceControl.LeftUpperLipLift => UiText.T("左上唇", "Left Upper Lip", "左上唇"),
        ActorFaceControl.RightUpperLipLift => UiText.T("右上唇", "Right Upper Lip", "右上唇"),
        ActorFaceControl.LeftLowerLipDrop => UiText.T("左下唇", "Left Lower Lip", "左下唇"),
        ActorFaceControl.RightLowerLipDrop => UiText.T("右下唇", "Right Lower Lip", "右下唇"),
        ActorFaceControl.LeftNostril => UiText.T("左鼻翼", "Left Nostril", "左の小鼻"),
        ActorFaceControl.RightNostril => UiText.T("右鼻翼", "Right Nostril", "右の小鼻"),
        ActorFaceControl.UpperTeeth => UiText.T("上牙", "Upper Teeth", "上の歯"),
        ActorFaceControl.LowerTeeth => UiText.T("下牙", "Lower Teeth", "下の歯"),
        ActorFaceControl.TongueBase => UiText.T("舌根", "Tongue Base", "舌の付け根"),
        ActorFaceControl.TongueMiddle => UiText.T("舌中部", "Tongue Middle", "舌の中央"),
        ActorFaceControl.TongueTip => UiText.T("舌先", "Tongue Tip", "舌先"),
        ActorFaceControl.TongueForward => UiText.T("舌头前伸", "Tongue Forward", "舌を前に出す"),
        ActorFaceControl.TongueSide => UiText.T("舌头左右", "Tongue Side", "舌を左右に動かす"),
        _ => control.ToString(),
    };
}
