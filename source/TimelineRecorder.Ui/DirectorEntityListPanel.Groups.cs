using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorEntityListPanel
{
    private readonly List<(string Id,Vector2 Min,Vector2 Max)> listRows=new();
    private Vector2? listBoxStart;
    private string groupName="",groupEdit="";
    private bool focusGroupRename;
    private bool DrawGroupHeader(string group,bool collapsed,bool visible)
    {
        if(DirectorPlaybackIcons.Button("group_quick_play_"+group,DirectorPlaybackIcon.Play,UiText.T("从头循环整组角色的动画","Loop This Group From Start"),scale:ImGui.GetTextLineHeight()/24f))controller.PlayActorGroup(group);
        ImGui.SameLine();
        ImGui.SetNextItemOpen(!collapsed,ImGuiCond.Always);
        bool open=ImGui.TreeNodeEx(group+"##actor_group_"+group,ImGuiTreeNodeFlags.OpenOnArrow|ImGuiTreeNodeFlags.NoTreePushOnOpen);
        var min=ImGui.GetItemRectMin();
        if(ImGui.IsItemHovered()&&ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)&&ImGui.GetMousePos().X>min.X+ImGui.GetTreeNodeToLabelSpacing())
        {groupName=group;groupEdit=group;focusGroupRename=true;ImGui.OpenPopup("group_rename_"+group);}
        DrawActorDropTarget(group);
        DrawGroupMenu(group);
        ImGui.SameLine();ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(),ImGui.GetWindowContentRegionMax().X-ImGui.GetFrameHeight()));
        using(Dalamud.Interface.Utility.Raii.ImRaii.PushFont(UiBuilder.IconFont))
            if(ImGui.SmallButton((visible?FontAwesomeIcon.Eye:FontAwesomeIcon.EyeSlash).ToIconString()+"##group_visible_"+group))controller.SetActorGroupVisibility(group,!visible);
        if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("显示／隐藏整组，保留角色各自的显隐和轨道。","Show / hide group, preserving each actor's visibility and tracks."));
        if(ImGui.BeginPopup("group_rename_"+group))
        {
            if(focusGroupRename){ImGui.SetKeyboardFocusHere();focusGroupRename=false;}
            ImGui.SetNextItemWidth(180);
            bool submit=ImGui.InputText(UiText.T("组名","Group Name")+"##group_name",ref groupEdit,128,ImGuiInputTextFlags.EnterReturnsTrue);
            if((ImGui.Button(UiText.T("重命名组","Rename Group"))||submit)&&controller.RenameActorGroup(group,groupEdit))ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
        return open;
    }
    private void DrawGroupMenu(string group)
    {
        if(!ImGui.BeginPopupContextItem("group_menu_"+group))return;
        if(ImGui.MenuItem(UiText.T("播放","Play", "再生")))controller.PlayActorGroup(group);
        if(ImGui.MenuItem(UiText.T("停止循环","Stop Loop"),"",false,controller.IsActorGroupPlaying(group)))controller.StopActorGroup(group);
        if(ImGui.MenuItem(UiText.T("复制组","Clone Group"),"",false,controller.CanSpawnVirtualActor)){controller.CloneActorGroup(group);SyncGroupSelection();}
        if(ImGui.MenuItem(UiText.T("删除组及组内目标","Delete Group and Its Actors"))){controller.DeleteActorGroup(group);SyncGroupSelection();ImGui.EndPopup();return;}
        ImGui.Separator();
        if(groupName!=group){groupName=group;groupEdit=group;}
        ImGui.SetNextItemWidth(180);
        bool submit=ImGui.InputText(UiText.T("组名","Group Name"),ref groupEdit,128,ImGuiInputTextFlags.EnterReturnsTrue);
        if((ImGui.Button(UiText.T("重命名组","Rename Group"))||submit)&&controller.RenameActorGroup(group,groupEdit))ImGui.CloseCurrentPopup();
        if(ImGui.MenuItem(UiText.T("选择组内角色","Select Group Actors")))
        {SelectListActors(controller.ActorWorkspaceEntries.Where(a=>a.GroupName==group).Select(a=>a.Id));}
        if(ImGui.MenuItem(UiText.T("解散组（保留角色）","Ungroup (Keep Actors)")))controller.UngroupActors(group);
        ImGui.EndPopup();
    }
    private string[] draggedActorIds=Array.Empty<string>();
    private void SyncGroupSelection()
    {
        state.SelectedActorId=controller.SelectedActorWorkspaceEntry?.Id;
        state.Selection=state.SelectedActorId==null?DirectorSelectionKind.Camera:DirectorSelectionKind.Actor;
        state.LastActorSelectionIndex=-1;
    }
    private unsafe void DrawActorDragSource(TimelineRecorder.Entities.TimelineActorEntity actor)
    {
        if(!ImGui.BeginDragDropSource())return;
        draggedActorIds=controller.EntityManager.IsSelected(actor.Id)?controller.SelectedActorWorkspaceEntries.Select(a=>a.Id).ToArray():new[]{actor.Id};
        ImGui.SetDragDropPayload("AAA_ACTOR_LIST",null,0);
        ImGui.TextUnformatted(UiText.T("移动角色","Move Actors")+" · "+draggedActorIds.Length);
        ImGui.EndDragDropSource();
    }
    private unsafe void DrawActorDropTarget(string group)
    {
        if(!ImGui.BeginDragDropTarget())return;
        var payload=ImGui.AcceptDragDropPayload("AAA_ACTOR_LIST");
        if(!payload.IsNull&&draggedActorIds.Length>0){controller.MoveActorsToGroup(draggedActorIds,group);draggedActorIds=Array.Empty<string>();}
        ImGui.EndDragDropTarget();
    }
    private void DrawUngroupDropArea()
    {
        if(draggedActorIds.Length==0||!ImGui.IsMouseDown(ImGuiMouseButton.Left))return;
        ImGui.Selectable(UiText.T("拖到这里移出群组","Drop Here to Ungroup"),false,ImGuiSelectableFlags.None,new Vector2(0,Math.Max(ImGui.GetTextLineHeight()*2,ImGui.GetContentRegionAvail().Y)));
        DrawActorDropTarget("");
    }
    private void DrawListBoxSelection()
    {
        if(ImGui.IsWindowHovered()&&!ImGui.IsAnyItemHovered()&&ImGui.IsMouseClicked(ImGuiMouseButton.Left))listBoxStart=ImGui.GetMousePos();
        if(listBoxStart is not Vector2 start)return;
        if(ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var min=Vector2.Min(start,ImGui.GetMousePos());var max=Vector2.Max(start,ImGui.GetMousePos());
            ImGui.GetWindowDrawList().AddRectFilled(min,max,0x303388ff);ImGui.GetWindowDrawList().AddRect(min,max,0xff3388ff);
            if(Vector2.DistanceSquared(start,ImGui.GetMousePos())>16)
            {
                var ids=listRows.Where(row=>row.Max.X>=min.X&&row.Min.X<=max.X&&row.Max.Y>=min.Y&&row.Min.Y<=max.Y).Select(row=>row.Id);
                if(DirectorInput.IsCtrlDown())ids=ids.Concat(controller.SelectedActorWorkspaceEntries.Select(a=>a.Id));
                SelectListActors(ids);
            }
        }
        else listBoxStart=null;
    }
    private void SelectListActors(System.Collections.Generic.IEnumerable<string> source)
    {
        var ids=source.Distinct().ToArray();
        if(ids.Length==controller.SelectedActorWorkspaceEntries.Count&&ids.All(id=>controller.EntityManager.IsSelected(id)))return;
        if(ids.Length==0)controller.ClearActorWorkspaceSelection();
        else{controller.SelectActorWorkspaceEntry(ids[0]);foreach(string id in ids.Skip(1))controller.EntityManager.TryAddSelected(id);}
        state.Selection=DirectorSelectionKind.Actor;state.SelectedActorId=controller.SelectedActorWorkspaceEntry?.Id;
        state.LastActorSelectionIndex=controller.ActorWorkspaceEntries.ToList().FindIndex(a=>a.Id==state.SelectedActorId);
    }

}
