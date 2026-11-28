using System;
using System.Linq;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorTimelinePanel
{
    private string? ActorForKeyToken(string token)=>controller.ActorWorkspaceEntries.FirstOrDefault(a=>Timeline.TimelineKeyReference.ForActor(new[]{token},a.Id,false).Count!=0)?.Id;
    private void EnsureKeyContextSelection(string token, IReadOnlyList<string>? group = null)
    {
        if(state.SelectedTimelineKeys.Contains(token))return;
        ClearTimelineSelection();
        if (group == null) state.SelectedTimelineKeys.Add(token);
        else state.SelectedTimelineKeys.UnionWith(group);
    }
    private void ToggleTimelineKey(string token, IReadOnlyList<string>? group = null)
    {
        if (group == null)
        {
            if (!state.SelectedTimelineKeys.Remove(token)) state.SelectedTimelineKeys.Add(token);
        }
        else if (state.SelectedTimelineKeys.Contains(token)) state.SelectedTimelineKeys.ExceptWith(group);
        else state.SelectedTimelineKeys.UnionWith(group);
    }
    private void DrawKeyContextMenu(string token,string id,string track,float time,IReadOnlyList<string>? group = null, string? sceneId = null, float? keyTime = null)
    {
        if(!ImGui.BeginPopupContextItem("key_context_"+id))return;
        state.ActiveTimelineTrack = track;
        DrawKeyContextItems(token, track, time, group, sceneId, keyTime);
        ImGui.EndPopup();
    }

    private void DrawKeyContextItems(string token, string track, float time, IReadOnlyList<string>? group = null,
        string? sceneId = null, float? keyTime = null)
    {
        EnsureKeyContextSelection(token, group);
        bool canCreateGroup = state.SelectedTimelineKeys.Count > 1 &&
            controller.CanCreateTimelineKeyGroup(state.SelectedTimelineKeys);
        if (ImGui.MenuItem(UiText.T("新建组", "Create Group", "グループを作成"), "", false, canCreateGroup))
        {
            if (controller.CreateTimelineKeyGroup(state.SelectedTimelineKeys))
                state.SelectedTimelineKeys.Clear();
        }
        if (state.SelectedTimelineKeys.Count > 1) ImGui.Separator();
        if(ImGui.MenuItem(UiText.T("复制","Copy", "コピー")))controller.CopyTimelineKeyframes(state.SelectedTimelineKeys);
        if (ImGui.MenuItem(UiText.T("粘贴", "Paste", "貼り付け"), "", false, state.BoneWorkspace ? controller.ClipboardOnlyBoneKeys : controller.HasTimelineKeyClipboard))
        {
            var owner = ActorForKeyToken(token);
            if (keyTime is { } cameraTime && Recording.TimelineController.IsCameraKeyLane(track))
                controller.PasteTimelineKeysOnCamera(cameraTime, track);
            else if (keyTime is { } rootTime && track == "root")
                controller.PasteTimelineKeysOnRoot(rootTime, owner ?? controller.SelectedActorWorkspaceEntry?.Id);
            else if (keyTime is { } boneTime && (owner ?? controller.SelectedActorWorkspaceEntry?.Id) is { } role)
                controller.PasteTimelineKeysOnBone(boneTime, role);
            else controller.PasteTimelineKeyframesAt(time, owner, replaceOverlaps: true,
                targetSceneObjectId: track == "world" ? null : sceneId ?? (SceneObjectTrackScope ? controller.SelectedSceneObjectId : null));
        }
        if(track is "anim" or "blend")
        {
            var actor=controller.ActorWorkspaceEntries.FirstOrDefault(a=>a.Id==ActorForKeyToken(token));
            var key=actor?.AnimationTimeline.Keyframes.FirstOrDefault(k=>ActorKeyToken(actor.Id,"anim",k.Id)==token);
            if(actor!=null&&key!=null)
            {
                ImGui.Separator();float speed=key.Speed;
                bool changed=ImGui.DragFloat(UiText.T("播放速度","Playback Speed", "再生速度"),ref speed,.001f,0,8,"%.3f");
                if(ImGui.IsItemActivated())controller.BeginTimelineEdit();
                if(changed)controller.SetAnimationKeyframeSpeed(actor.Id,key.Id,Math.Clamp(speed,0,8),false);
            }
        }
        if(!string.IsNullOrEmpty(controller.TimelineKeyClipboardStatus))ImGui.TextWrapped(controller.TimelineKeyClipboardStatus);
    }
}
