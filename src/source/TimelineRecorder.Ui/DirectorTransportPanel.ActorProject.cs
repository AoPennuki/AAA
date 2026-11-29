using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTransportPanel
{
	public void DrawActorProjectMenu(string actorId)
	{
		if (ImGui.MenuItem(UiText.T("导入外观配置 .chara…", "Import Appearance .chara…"))) OpenCharacterImport(actorId);
		if (ImGui.MenuItem(UiText.T("保存外观配置 .chara…", "Save Appearance .chara…")))
			window.OpenSaveFile(UiText.T("保存角色外观", "Save Character Appearance"),".chara",controller.DefaultCharacterAppearancePath(actorId),path=>controller.SaveCharacterAppearance(actorId,path));
		if (ImGui.MenuItem(UiText.T("保存角色工程…", "Save Actor Project…")))
			window.OpenSaveFile(UiText.T("保存完整角色工程", "Save Complete Actor Project"), ".gaactor",
				controller.DefaultActorProjectPath(actorId), path => controller.SaveActorProject(actorId, path));
		if (ImGui.MenuItem(UiText.T("导入角色工程…", "Import Actor Project…")))
			window.OpenLoadFile(UiText.T("导入完整角色工程", "Import Complete Actor Project"), ".gaactor",
				controller.DefaultActorProjectPath(actorId), path => controller.ImportActorProject(actorId, path));
		if (ImGui.MenuItem(UiText.T("复制角色轨道", "Copy Actor Tracks", "キャラクタートラックをコピー")))
			window.TryUiAction(() => controller.CopyActorTracks(actorId));
		ImGui.BeginDisabled(!controller.CanPasteTimelineTrack("actor"));
		if (ImGui.MenuItem(UiText.T("粘贴角色轨道", "Paste Actor Tracks", "キャラクタートラックを貼り付け")))
			window.TryUiAction(() => controller.PasteActorTracks(actorId));
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
			ImGui.SetTooltip(UiText.T("替换角色轨道并保留目标的外观与种族关键帧。", "Replace the actor tracks and keep the target's appearance and race keyframes.", "対象の外見と種族キーフレームを保持してキャラクタートラックを置き換えます。"));
		ImGui.EndDisabled();
		string parametersPath = System.IO.Path.ChangeExtension(controller.DefaultActorProjectPath(actorId), ".gaparam");
		if (ImGui.MenuItem(UiText.T("保存角色参数…", "Save Actor Parameters…", "キャラクターパラメータを保存…")))
			window.OpenSaveFile(UiText.T("保存角色参数", "Save Actor Parameters", "キャラクターパラメータを保存"),
				".gaparam", parametersPath, path => controller.SaveActorParameterProject(actorId, path));
		if (ImGui.MenuItem(UiText.T("导入角色参数…", "Import Actor Parameters…", "キャラクターパラメータを読み込む…")))
			window.OpenLoadFile(UiText.T("导入角色参数", "Import Actor Parameters", "キャラクターパラメータを読み込む"),
				".gaparam", parametersPath, path => controller.ImportActorParameterProject(actorId, path));
		if (!string.IsNullOrWhiteSpace(controller.ActorProjectStatus)) ImGui.TextWrapped(controller.ActorProjectStatus);
	}
}
