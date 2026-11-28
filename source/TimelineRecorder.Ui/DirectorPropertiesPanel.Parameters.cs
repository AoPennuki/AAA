using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
	private string? parameterActor;
	private bool parameterOpen;
	public static string ParameterLabel(ActorParameterChannel channel) => channel switch
	{
		ActorParameterChannel.Wetness => UiText.T("角色湿润度", "Actor Wetness", "濡れ具合"),
		ActorParameterChannel.Opacity => UiText.T("透明度", "Opacity", "不透明度"),
		ActorParameterChannel.Size => UiText.T("角色大小", "Actor Size", "キャラクターの大きさ"),
		ActorParameterChannel.MainHandSize => UiText.T("主手大小", "Main Hand Size", "メインハンドの大きさ"),
		_ => UiText.T("副手大小", "Off Hand Size", "オフハンドの大きさ")
	};
	public void DrawActorParameterTools()
	{
		bool open = UiLayout.Header(UiText.T("特殊动画参数", "Special Animation Parameters", "特殊アニメーションパラメータ"));
		var actor = controller.SelectedActorWorkspaceEntry;
		if (open && (!parameterOpen || parameterActor != actor?.Id)) controller.ReadActorParameters();
		parameterOpen = open; parameterActor = actor?.Id;
		if (!open) return;
		ImGui.Separator();
		if (actor == null) { ImGui.TextDisabled(UiText.T("先选择角色目标", "Select an actor target first", "先にキャラクターを選択")); return; }
		ImGui.TextUnformatted(actor.DisplayName);
		if (ImGui.Button(UiText.T("打开特殊动画", "Open Special Animation", "特殊アニメーションを開く"))) { state.Selection = DirectorSelectionKind.Actor; state.SelectedActorId = actor.Id; state.ExpandedSpecialActorIds.Add(actor.Id); }
		bool sync = controller.SyncActorParametersWithRecording;
		if (ImGui.Checkbox(UiText.T("录制角色时同步特殊参数", "Record Special Parameters With Actors", "キャラクターと一緒に特殊パラメータを記録"), ref sync)) controller.SyncActorParametersWithRecording = sync;
		if (ImGui.Button(controller.IsParameterRecording ? UiText.T("停止录制特殊参数", "Stop Special Recording", "特殊パラメータの記録を停止") : UiText.T("录制特殊参数", "Record Special Parameters", "特殊パラメータを記録")))
		{ if (controller.IsParameterRecording) controller.StopParameterRecording(); else controller.StartParameterRecording(); }
		foreach (var channel in new[] { ActorParameterChannel.Wetness, ActorParameterChannel.Size, ActorParameterChannel.Opacity, ActorParameterChannel.MainHandSize, ActorParameterChannel.OffHandSize })
		{
			ImGui.PushID((int)channel);
			ImGui.Separator(); ImGui.TextUnformatted(ParameterLabel(channel));
			var frame = controller.ManualParameter(channel); Vector3 v = frame.Value; bool changed;
			if (channel == ActorParameterChannel.Wetness)
			{
				float wetness = Math.Clamp(Math.Max(v.X, Math.Max(v.Y, v.Z / 3f)), 0, 1);
				changed = ImGui.SliderFloat("##wetness", ref wetness, 0, 1, "%.3f");
				v = new Vector3(wetness, wetness, wetness * 3);
			}
			else if (channel is ActorParameterChannel.MainHandSize or ActorParameterChannel.OffHandSize)
				changed = ImGui.DragFloat3("XYZ", ref v, .01f, 0, 100, "%.3f");
			else changed = ImGui.DragFloat(UiText.T("数值", "Value", "値"), ref v.X, .01f, channel == ActorParameterChannel.Opacity ? 0 : .01f, channel == ActorParameterChannel.Opacity ? 3 : 100, "%.3f");
			if (changed) { frame.Value = v; controller.PreviewActorParameter(channel); }
			if (ImGui.Button(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加"))) { frame.Value = v; controller.AddActorParameterKeyframe(channel); }
			ImGui.SameLine(); if (ImGui.Button(UiText.T("重置", "Reset", "リセット"))) controller.ResetActorParameter(channel);
			ImGui.PopID();
		}
		if (ImGui.Button(UiText.T("读取当前特殊参数", "Read Current Special Parameters", "現在の特殊パラメータを取得"))) controller.ReadActorParameters();
		ImGui.TextWrapped(controller.ParameterStatus);
	}
}
