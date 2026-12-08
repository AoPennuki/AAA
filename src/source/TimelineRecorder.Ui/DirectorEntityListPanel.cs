using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorEntityListPanel(TimelineController controller, DirectorConsoleState state, DirectorTransportPanel transport, DirectorSceneObjectTools sceneObjectTools, DirectorPropertiesPanel properties)
{
	private string? renameActorId;
	private string renameText = "";
	private bool focusRename;
	public void Draw()
	{
		ImGui.TextUnformatted(UiText.T("实体列表", "Entity List", "エンティティ一覧"));
		UiLayout.SameLineIfButtonFits(58f);
		ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - 58f));
		UiText.DrawCompactLanguageSwitcher("entity_list");
		float available = ImGui.GetContentRegionAvail().X;
		float actionWidth = Math.Max(1, (available - ImGui.GetStyle().ItemSpacing.X * 2) / 3);
		string cameraTab = UiText.T("相机", "Camera", "カメラ");
		string actorTab = UiText.T("角色", "Actors", "キャラクター");
		string objectTab = UiText.T("物体", "Objects", "オブジェクト");
		bool equalWidths = actionWidth >= Math.Max(UiLayout.ButtonLabelWidth(cameraTab),
			Math.Max(UiLayout.ButtonLabelWidth(actorTab), UiLayout.ButtonLabelWidth(objectTab)));
		Vector4 tabColor = new(.2605f, .473f, .5835f, 1f);
		DrawTab(cameraTab, DirectorSelectionKind.Camera);
		DrawTab(actorTab, DirectorSelectionKind.Actor);
		DrawTab(objectTab, DirectorSelectionKind.SceneObject);
		ImGui.Separator();

		void DrawTab(string label, DirectorSelectionKind selection)
		{
			bool active = !state.BoneWorkspace && (state.Selection == selection ||
				selection == DirectorSelectionKind.SceneObject && (state.Selection == DirectorSelectionKind.World || state.IsSceneSelection));
			float width = equalWidths ? actionWidth : Math.Min(available, UiLayout.ButtonLabelWidth(label));
			if (selection != DirectorSelectionKind.Camera) UiLayout.SameLineIfButtonFits(width);
			bool clicked = DrawColoredButton(label, tabColor, width);
			bool returnToActors = selection == DirectorSelectionKind.Camera && active && ImGui.IsItemHovered() &&
				ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
			if (active)
			{
				Vector2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
				float inset = (max.X - min.X) * .28f;
				ImGui.GetWindowDrawList().AddLine(new Vector2(min.X + inset, max.Y - 2),
					new Vector2(max.X - inset, max.Y - 2), ImGui.GetColorU32(new Vector4(.55f, .83f, 1, 1)), 2);
			}
			if (returnToActors)
			{
				state.Selection = DirectorSelectionKind.Actor;
				state.SelectedActorId = controller.SelectedActorWorkspaceEntry?.Id;
				state.ActiveTimelineTrack = "anim";
				state.ActorTrackOverview = false;
				state.LastActorSelectionIndex = -1;
				return;
			}
			if (!clicked || active) return;

			if (state.BoneWorkspace) properties.CancelBoneGizmo();
			state.BoneWorkspace = false;
			state.Selection = selection;
			state.ActorPickerVisible = false;
			state.ActorTrackOverview = false;
			state.LastActorSelectionIndex = -1;
			state.SelectedActorId = selection == DirectorSelectionKind.Actor ? controller.SelectedActorWorkspaceEntry?.Id : null;
		}

		if (state.BoneWorkspace)
		{
			properties.DrawBoneWorkspaceList();
			return;
		}
		if (state.Selection is DirectorSelectionKind.SceneObject or DirectorSelectionKind.SceneLight or DirectorSelectionKind.World)
		{
			sceneObjectTools.DrawObjectWorkspace();
			return;
		}
		if (state.Selection == DirectorSelectionKind.Camera)
		{
			properties.DrawCameraSidebar();
			return;
		}

		bool ActionButton(string label) => ImGui.Button(label, new Vector2(actionWidth, 0));
		if (ActionButton(UiText.T("新建目标", "New Target", "対象を追加")))
		{
			state.ActorPickerVisible = !state.ActorPickerVisible;
		}
		Vector2 itemRectMin = ImGui.GetItemRectMin();
		Vector2 itemRectMax = ImGui.GetItemRectMax();
		ImGui.SameLine();
		if (ActionButton(UiText.T("当前目标", "Current Target", "現在のターゲット")))
		{
			AddCurrentTarget();
		}
		ImGui.SameLine();
		if (ActionButton(UiText.T("删除选中", "Delete Selected", "選択を削除")) && controller.SelectedActorWorkspaceEntries.Count > 0)
		{
			DeleteSelectedActors();
		}
		ImGui.BeginDisabled(!controller.CanSpawnVirtualActor);
		if(ActionButton(UiText.T("生成单位", "Spawn Unit", "ユニット生成")))
		{
			var actor=controller.SpawnVirtualActor();
			if(actor!=null){state.Selection=DirectorSelectionKind.Actor;state.SelectedActorId=actor.Id;state.ActorTrackOverview=false;}
		}
		if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("以本地玩家为模板创建虚拟单位。", "Create a virtual unit using the local player as template.", "自キャラクターをもとに仮想ユニットを作成します。"));
		ImGui.SameLine();
		ImGui.BeginDisabled(controller.SelectedActorWorkspaceEntry==null);
		if(ActionButton(UiText.T("复制角色", "Clone Actor", "キャラクターを複製")))
		{
			var actor=controller.SpawnVirtualActor(copySelected:true);
			if(actor!=null){state.Selection=DirectorSelectionKind.Actor;state.SelectedActorId=actor.Id;state.ActorTrackOverview=false;}
		}
		ImGui.EndDisabled();ImGui.EndDisabled();
		ImGui.SameLine();
		if (ActionButton(UiText.T("清空单位", "Clear Units", "全員を削除")) && controller.ActorWorkspaceEntries.Count > 0) ClearActors();
		if(controller.ActorSpawnWasRequested)ImGui.TextWrapped(controller.ActorSpawnStatus);
		bool flag = false;
		Vector2 pickerMin = Vector2.Zero;
		Vector2 pickerMax = Vector2.Zero;
		if (state.ActorPickerVisible)
		{
			flag = DrawActorPicker(out pickerMin, out pickerMax);
		}
		if (state.ActorPickerVisible && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
		{
			Vector2 mousePos = ImGui.GetIO().MousePos;
			if (!Contains(mousePos, itemRectMin, itemRectMax) && (!flag || !Contains(mousePos, pickerMin, pickerMax)))
			{
				state.ActorPickerVisible = false;
			}
		}
		ImU8String text = new ImU8String(2, 2);
		text.AppendFormatted(UiText.T("时间轴实体", "Timeline Entities", "タイムラインの対象"));
		text.AppendLiteral(": ");
		text.AppendFormatted(controller.ActorWorkspaceEntries.Count);
		ImGui.AlignTextToFramePadding();
		ImGui.TextDisabled(text);
		string outlineLabel = UiText.T("描边", "Outline", "輪郭");
		UiLayout.SameLineIfButtonFits(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(outlineLabel).X);
		bool outline = UiLayout.Current.ShowVirtualActorOutline;
		if (ImGui.Checkbox(outlineLabel + "###aaa_virtual_actor_outline", ref outline))
			UiLayout.Current.ShowVirtualActorOutline = outline;
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(UiText.T("高亮当前选中的 AAA 虚拟角色或镜像。", "Outline the selected AAA virtual actor or mirror.", "選択中の AAA 仮想キャラクターやミラーに輪郭を表示します。"));
		ImGui.TextDisabled(UiText.T("Shift 连选，Ctrl 加选/取消。", "Shift selects a range; Ctrl adds/removes.", "Shiftで範囲選択、Ctrlで選択を追加・解除。"));

        listRows.Clear();
        string? removeActorId = null;
        var groups=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<controller.ActorWorkspaceEntries.Count;i++)
        {
            var actor=controller.ActorWorkspaceEntries[i];
            if (string.IsNullOrEmpty(actor.GroupName))
            {
                if (DrawActorRow(actor, i)) removeActorId = actor.Id;
                continue;
            }
            if(!groups.Add(actor.GroupName))continue;
            string group=actor.GroupName;
            bool open=DrawGroupHeader(group,actor.GroupCollapsed,actor.GroupVisible);
            foreach(var member in controller.ActorWorkspaceEntries.Where(a=>a.GroupName==group))member.GroupCollapsed=!open;
            if(open)
            {
                ImGui.Indent(10);
                for (int j = 0; j < controller.ActorWorkspaceEntries.Count; j++)
                {
                    var member = controller.ActorWorkspaceEntries[j];
                    if (member.GroupName == group && DrawActorRow(member, j)) removeActorId = member.Id;
                }
                ImGui.Unindent(10);
            }
        }
        DrawUngroupDropArea();
        DrawListBoxSelection();
        if (removeActorId != null && controller.TryRemoveActorWorkspaceEntry(removeActorId))
            RefreshActorSelectionAfterRemoval();
        if(!string.IsNullOrEmpty(controller.ActorGroupStatus))ImGui.TextWrapped(controller.ActorGroupStatus);
    }
    private bool DrawActorRow(TimelineActorEntity timelineActorEntity,int i)
    {
			if(ImGui.SmallButton(">##actor_appearance_"+timelineActorEntity.Id))transport.OpenCharacterImport(timelineActorEntity.Id);
			if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("导入角色外观 .chara","Import character appearance .chara"));
			ImGui.SameLine();
            bool playing = controller.IsActorLoopPlaying(timelineActorEntity.Id);
            if (DirectorPlaybackIcons.Button("actor_quick_play_" + timelineActorEntity.Id,
                playing ? DirectorPlaybackIcon.Pause : DirectorPlaybackIcon.Play,
                playing ? UiText.T("暂停当前角色", "Pause this actor") : UiText.T("播放或继续当前角色循环", "Play or resume this actor loop"),
                scale: ImGui.GetTextLineHeight()/24f))
                controller.ToggleActorLoop(timelineActorEntity.Id);
            ImGui.SameLine();
			bool selected = state.Selection == DirectorSelectionKind.Actor && controller.EntityManager.IsSelected(timelineActorEntity.Id);
			ImU8String label = new ImU8String(28, 4);
			label.AppendFormatted(i + 1);
			label.AppendLiteral(" ");
			label.AppendFormatted((i == 0) ? UiText.T("主角", "Protagonist", "主役") : UiText.T("群演", "Actor", "キャラクター"));
			label.AppendLiteral(" | ");
			label.AppendFormatted(timelineActorEntity.DisplayName);
			bool mirrorPinned = controller.IsMirrorActorPinned(timelineActorEntity);
			if (mirrorPinned) label.AppendFormatted(UiText.T(" [镜像]", " [Mirror]"));
			label.AppendLiteral("##director_actor_");
			label.AppendFormatted(timelineActorEntity.Id);
			float actionsWidth = UiLayout.ButtonLabelWidth("×") + ImGui.GetFrameHeight() + 2 * ImGui.GetStyle().ItemSpacing.X;
			float labelWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X - actionsWidth);
			if (ImGui.Selectable(label, selected, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(labelWidth, 0f)))
			{
                if(!selected||controller.SelectedActorWorkspaceEntries.Count<2||DirectorInput.IsCtrlDown()||DirectorInput.IsShiftDown()||ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))SelectActor(timelineActorEntity.Id, i);
				if(ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
				{
					renameActorId=timelineActorEntity.Id;renameText=timelineActorEntity.DisplayName;focusRename=true;
					ImGui.OpenPopup("actor_rename_"+timelineActorEntity.Id);
				}
			}
			if (mirrorPinned && ImGui.IsItemHovered())
				ImGui.SetTooltip(UiText.T("正在接收镜像，清空单位会保留此演员。", "This actor is receiving a mirror and is kept when clearing units."));
            listRows.Add((timelineActorEntity.Id,ImGui.GetItemRectMin(),ImGui.GetItemRectMax()));
            DrawActorDragSource(timelineActorEntity);DrawActorDropTarget(timelineActorEntity.GroupName);
			if (ImGui.BeginPopupContextItem("actor_project_" + timelineActorEntity.Id))
			{
				if (renameActorId != timelineActorEntity.Id) { renameActorId = timelineActorEntity.Id; renameText = timelineActorEntity.DisplayName; }
				ImGui.SetNextItemWidth(180);
				bool submit = ImGui.InputText(UiText.T("名称", "Name", "名前") + "##rename", ref renameText, 128, ImGuiInputTextFlags.EnterReturnsTrue);
				if ((ImGui.Button(UiText.T("重命名", "Rename", "名前を変更")) || submit) && controller.RenameActorWorkspaceEntry(timelineActorEntity.Id, renameText)) ImGui.CloseCurrentPopup();
				ImGui.Separator();
                if(ImGui.MenuItem(UiText.T("用选中角色新建组", "Group Selected Actors")))controller.GroupSelectedActors();
                if(!string.IsNullOrEmpty(timelineActorEntity.GroupName)&&ImGui.MenuItem(UiText.T("移出组", "Remove From Group")))controller.UngroupActor(timelineActorEntity.Id);
                transport.DrawActorProjectMenu(timelineActorEntity.Id);
				ImGui.EndPopup();
			}
			if(ImGui.BeginPopup("actor_rename_"+timelineActorEntity.Id))
			{
				if(focusRename){ImGui.SetKeyboardFocusHere();focusRename=false;}
				ImGui.SetNextItemWidth(200);
				bool submit=ImGui.InputText(UiText.T("名称","Name", "名前")+"##actor_name",ref renameText,128,ImGuiInputTextFlags.EnterReturnsTrue);
				if((ImGui.Button(UiText.T("重命名","Rename", "名前を変更"))||submit)&&controller.RenameActorWorkspaceEntry(timelineActorEntity.Id,renameText))ImGui.CloseCurrentPopup();
				ImGui.EndPopup();
			}
            ImGui.SameLine();
            ImGui.BeginDisabled(mirrorPinned);
            bool remove = ImGui.SmallButton("×##actor_remove_" + timelineActorEntity.Id);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(mirrorPinned
                    ? UiText.T("此演员由镜像会话管理。", "This actor is managed by the mirror session.")
                    : UiText.T("删除这名工作区角色。", "Remove this actor from the workspace."));
            ImGui.EndDisabled();
            ImGui.SameLine();
            using(Dalamud.Interface.Utility.Raii.ImRaii.PushFont(Dalamud.Interface.UiBuilder.IconFont))
            if(ImGui.SmallButton((timelineActorEntity.Visible?Dalamud.Interface.FontAwesomeIcon.Eye: Dalamud.Interface.FontAwesomeIcon.EyeSlash).ToIconString()+"##actor_visible_"+timelineActorEntity.Id))
                controller.SetActorVisibility(timelineActorEntity.Id,!timelineActorEntity.Visible);
            if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("显示／隐藏角色及主副手，保留其轨道数据。", "Show / hide actor and weapons, keeping its tracks."));
            return remove;
    }

	private bool DrawActorPicker(out Vector2 pickerMin, out Vector2 pickerMax)
	{
		var choices=controller.GetActorPickerChoices().Where(x=>!controller.HasActorWorkspaceBinding(x.Binding)).ToList();
		List<ActorBinding> list=choices.Select(x=>x.Binding).ToList();
		ImU8String text = new ImU8String(2, 2);
		text.AppendFormatted(UiText.T("可添加单位", "Available Units"));
		text.AppendLiteral(": ");
		text.AppendFormatted(list.Count);
		ImGui.TextDisabled(text);
		ImGui.TextDisabled(UiText.T("只显示当前有渲染层、且还没加入工作区的单位。", "Only units with render layers that are not already in the workspace are shown."));
		if (!ImGui.BeginChild("director_actor_picker", new Vector2(0f, 220f), border: true))
		{
			ImGui.EndChild();
			pickerMin = ImGui.GetItemRectMin();
			pickerMax = ImGui.GetItemRectMax();
			return true;
		}
		if (list.Count == 0)
		{
			ImGui.TextDisabled(UiText.T("当前没有可添加单位。", "No units are available to add."));
			ImGui.EndChild();
			pickerMin = ImGui.GetItemRectMin();
			pickerMax = ImGui.GetItemRectMax();
			return true;
		}
		for (int num = 0; num < list.Count; num++)
		{
			ActorBinding actorBinding = list[num];
			ImU8String label = new ImU8String(21, 1);
			label.AppendLiteral("+##add_actor_binding_");
			label.AppendFormatted(num);
			if (ImGui.SmallButton(label))
			{
				AddActor(actorBinding);
			}
			ImGui.SameLine();
			ImU8String label2 = new ImU8String(21, 2);
			label2.AppendFormatted(actorBinding.Name+(choices[num].Distance is float d?$"  {d:0.0}m":"  —"));
			label2.AppendLiteral("##pick_actor_binding_");
			label2.AppendFormatted(num);
			if (ImGui.Selectable(label2))
			{
				AddActor(actorBinding);
			}
		}
		ImGui.EndChild();
		pickerMin = ImGui.GetItemRectMin();
		pickerMax = ImGui.GetItemRectMax();
		return true;
	}

	private void SelectActor(string id, int index)
	{
		state.ActorTrackOverview = false;
		if (DirectorInput.IsShiftDown() && state.LastActorSelectionIndex >= 0)
		{
			controller.SelectActorWorkspaceEntryRange(state.LastActorSelectionIndex, index);
		}
		else if (DirectorInput.IsCtrlDown())
		{
			controller.ToggleActorWorkspaceEntrySelection(id);
		}
		else
		{
			controller.SelectActorWorkspaceEntry(id);
		}
		state.Selection = DirectorSelectionKind.Actor;
		state.SelectedActorId = controller.SelectedActorWorkspaceEntry?.Id;
		state.LastActorSelectionIndex = index;
	}

	private void AddCurrentTarget()
	{
		state.ActorTrackOverview = false;
		TimelineActorEntity timelineActorEntity = controller.AddCurrentTargetWorkspaceEntry();
		if (timelineActorEntity != null)
		{
			state.Selection = DirectorSelectionKind.Actor;
			state.SelectedActorId = timelineActorEntity.Id;
			state.LastActorSelectionIndex = controller.ActorWorkspaceEntries.Count - 1;
			state.ActorPickerVisible = false;
		}
	}

	private void AddActor(ActorBinding binding)
	{
		state.ActorTrackOverview = false;
		TimelineActorEntity timelineActorEntity = controller.AddActorWorkspaceEntry(binding);
		state.Selection = DirectorSelectionKind.Actor;
		state.SelectedActorId = timelineActorEntity.Id;
		state.LastActorSelectionIndex = controller.ActorWorkspaceEntries.Count - 1;
		state.ActorPickerVisible = false;
	}

	private void DeleteSelectedActors()
	{
		controller.RemoveSelectedActorWorkspaceEntries();
		RefreshActorSelectionAfterRemoval();
	}

	private void ClearActors()
	{
		controller.ClearActorWorkspaceEntries();
		RefreshActorSelectionAfterRemoval();
	}

	private void RefreshActorSelectionAfterRemoval()
	{
		state.SelectedActorId = controller.SelectedActorWorkspaceEntry?.Id;
		state.Selection = state.SelectedActorId == null ? DirectorSelectionKind.Camera : DirectorSelectionKind.Actor;
		state.LastActorSelectionIndex = -1;
	}

	private static bool DrawColoredButton(string label, Vector4 color, float width)
	{
		ImGui.PushStyleColor(ImGuiCol.Button, color);
		ImGui.PushStyleColor(ImGuiCol.ButtonHovered, LightenButton(color, .13f));
		ImGui.PushStyleColor(ImGuiCol.ButtonActive, LightenButton(color, .21f));
		bool clicked = ImGui.Button(label, new Vector2(width, 0));
		ImGui.PopStyleColor(3);
		return clicked;
	}

	private static Vector4 LightenButton(Vector4 color, float amount) =>
		Vector4.Lerp(color, Vector4.One, amount);

	private static bool Contains(Vector2 point, Vector2 min, Vector2 max)
	{
		if (point.X >= min.X && point.X <= max.X && point.Y >= min.Y)
		{
			return point.Y <= max.Y;
		}
		return false;
	}
}
