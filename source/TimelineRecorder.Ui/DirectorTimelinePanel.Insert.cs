using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorTimelinePanel
{
    private float insertTime;
    private string? insertActor;
    private string insertTrack="camera";
    private uint insertSlot;
    private bool insertDone;
    private bool poseInsertFailed;
    private void AddAtBlankTrack()
    {
        if(insertActor!=null)
        {
            if(!controller.ActorWorkspaceEntries.Any(a=>a.Id==insertActor))return;
            if(controller.SelectedActorWorkspaceEntry?.Id!=insertActor)controller.SelectActorWorkspaceEntry(insertActor);
        }
        state.ActiveTimelineTrack=insertTrack;
        if (state.BoneWorkspace)
        {
            insertDone = insertTrack switch
            {
                ActorBoneLanes.Body => controller.AddSelectedBonePoseKeys(directorTime: insertTime),
                ActorBoneLanes.Face => controller.AddSelectedFaceControlKeys(KeyframeInterpolationMode.Smooth, insertTime),
                _ => false,
            };
            return;
        }
        controller.SetDirectorCurrentTime(insertTime,evaluate:false);
        if(insertTrack=="anim")controller.SetManualActorAnimationSlot(insertSlot);
        transport.AddKeyframeForActiveTrack();insertDone=true;
    }
    private void HandleBlankTrackMenu(Vector2 origin,Vector2 mouse,Vector2 min,Vector2 max,float zeroX,float duration,float pixelsPerSecond,bool overKey,Func<float,string?> trackAtY,Action<float>? activate)
    {
        if(!ShowActorOverview&&!overKey&&Contains(mouse,min,max)&&ImGui.IsWindowHovered()&&ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            string? track=trackAtY(mouse.Y-origin.Y);
            if(track!=null&&track!="special")
            {
                activate?.Invoke(mouse.Y-origin.Y);insertTrack=track;state.ActiveTimelineTrack=track;
                insertTime=EditorPointerTime(mouse.X,zeroX,duration,pixelsPerSecond);
                insertActor = cameraTrackScope || (FixedTrackScope && !state.BoneWorkspace) ? null : controller.SelectedActorWorkspaceEntry?.Id;
                insertSlot=controller.ManualActorAnimationFrame.Slot;insertDone=false;poseInsertFailed=false;
                if (!state.BoneWorkspace) controller.SetDirectorCurrentTime(insertTime,evaluate:false);
                ImGui.OpenPopup("blank_track_insert");
            }
        }
        if(!ImGui.BeginPopup("blank_track_insert"))return;
        ImGui.TextDisabled($"{insertTime:0.000}s");
        if(ImGui.MenuItem(UiText.T("复制","Copy", "コピー"),"",false,state.SelectedTimelineKeys.Count>0))controller.CopyTimelineKeyframes(state.SelectedTimelineKeys);
        if(ImGui.MenuItem(UiText.T("粘贴","Paste", "貼り付け"),"",false,state.BoneWorkspace ? controller.ClipboardOnlyBoneKeys && insertActor != null : controller.HasTimelineKeyClipboard)){insertDone = controller.PasteTimelineKeyframesAt(insertTime, insertActor,
            targetSceneObjectId: insertTrack != "world" && SceneObjectTrackScope ? controller.SelectedSceneObjectId : null);}
        ImGui.Separator();
        if(insertTrack is "anim" or "blend")
        {
            var frame=insertTrack=="blend"?controller.ManualBlendAnimationFrame:controller.ManualActorAnimationFrame;
            BrioOriginalAnimationSelector.Draw(frame,()=>{insertSlot=frame.Slot;AddAtBlankTrack();},blend:insertTrack=="blend",modelId:controller.TryGetActorAppearance(out var appearance)?appearance.ModelCharaId:0,addKeyOnDoubleClick:true);
            ImGui.SameLine();ImGui.SetNextItemWidth(150);int id=frame.ActionTimelineId;
            bool submit=ImGui.InputInt(UiText.T("动画 ID","Animation ID", "アニメーションID"),ref id,0,0,"%d",ImGuiInputTextFlags.EnterReturnsTrue);
            frame.ActionTimelineId=(ushort)Math.Clamp(id,0,65535);
            if(ImGui.Button(UiText.T("添加关键帧","Add Keyframe", "キーフレームを追加"))||submit)AddAtBlankTrack();
        }
        else if (insertTrack == "scene-cue")
        {
            if (ImGui.MenuItem(UiText.T("添加开始事件", "Add Start Cue", "開始イベントを追加"))) AddAtBlankTrack();
            if (ImGui.MenuItem(UiText.T("添加停止事件", "Add Stop Cue", "停止イベントを追加")) && controller.SelectedSceneObject is { } scene)
            {
                controller.SetDirectorCurrentTime(insertTime, evaluate: false);
                controller.AddSceneObjectKey(scene.Id, cue: true, start: false);
                insertDone = true;
            }
        }
        else if (state.BoneWorkspace)
        {
            var flags = ImGuiSelectableFlags.DontClosePopups;
            if (insertTrack == ActorBoneLanes.Rendered) flags |= ImGuiSelectableFlags.Disabled;
            if (ImGui.Selectable(UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加"), false, flags))
            {
                AddAtBlankTrack();
                poseInsertFailed = !insertDone;
            }
            if (poseInsertFailed)
                ImGui.TextDisabled(UiText.T("当前姿态无法写入此轨道。", "The current pose cannot be keyed on this track.", "現在のポーズはこのトラックに記録できません。"));
        }
        else if(ImGui.MenuItem(UiText.T("添加关键帧","Add Keyframe", "キーフレームを追加"), "", false, insertTrack != ActorBoneLanes.Rendered))AddAtBlankTrack();
        if(insertDone){insertDone=false;ImGui.CloseCurrentPopup();}
        ImGui.EndPopup();
    }
}
