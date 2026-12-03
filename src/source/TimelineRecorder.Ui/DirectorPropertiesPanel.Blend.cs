using System;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
	private void DrawBlendAnimationFold()
	{
		SetActorFoldDefault(false);
		if (UiLayout.Header(UiText.T("混合动画ID", "Blend Animation ID", "ブレンドID"))) DrawBlendAnimationEditor();
	}
	private void DrawBlendAnimationEditor()
	{
		var frame = controller.ManualBlendAnimationFrame;
		BrioOriginalAnimationSelector.Draw(frame, () => controller.ApplyManualBlendAnimation(), blend: true,modelId:controller.TryGetActorAppearance(out var animationAppearance)?animationAppearance.ModelCharaId:-1);
		ImGui.SameLine();
		int id = frame.ActionTimelineId;
		ImGui.SetNextItemWidth(Math.Max(60, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(UiText.T("混合动画 ID", "Blend Animation ID", "ブレンドID")).X - ImGui.GetStyle().ItemInnerSpacing.X));
		if (ImGui.InputInt(UiText.T("混合动画 ID", "Blend Animation ID", "ブレンドID"), ref id)) frame.ActionTimelineId = (ushort)Math.Clamp(id, 0, 65535);
		float speed = frame.Speed;
		if (ImGui.DragFloat(UiText.T("混合速度", "Blend Speed", "ブレンド速度"), ref speed, .001f, 0, 8, "%.3f")) frame.Speed = Math.Clamp(speed, 0, 8);
		if (ImGui.Button(UiText.T("添加关键帧##blend", "Add Keyframe##blend", "キーフレームを追加##blend"))) controller.AddBlendAnimationKeyframe();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("重置##blend", "Reset##blend", "リセット##blend"))) controller.ResetManualBlendAnimation();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("播放混合", "Play Blend", "ブレンド再生"))) controller.ApplyManualBlendAnimation();
		ImGui.SameLine(); if (ImGui.Button(UiText.T("覆盖关键帧##blend", "Overwrite Keyframe##blend", "キーを上書き##blend"))) controller.AddBlendAnimationKeyframe(replace: true);
		ImGui.TextDisabled(UiText.T("保留基础动画，按客户端原生分区混合；随角色工程保存。", "Keep the base animation and blend using native slots; saved in actor projects."));
	}
}
