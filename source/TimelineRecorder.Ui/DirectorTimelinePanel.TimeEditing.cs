using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using System.Linq;
using TimelineRecorder.Recording;
namespace TimelineRecorder.Ui;
internal sealed partial class DirectorTimelinePanel
{
    private float editKeyTime,editKeyAnchor;
    private readonly HashSet<string> editTimeKeys=new();
    private void DrawKeyframeTimePopup()
    {
        if(!ImGui.BeginPopup("timeline_key_time"))return;
        ImGui.TextUnformatted(UiText.T("关键帧时间","Keyframe Time", "キーフレームの時刻"));
        ImGui.SetNextItemWidth(160);
        bool apply=ImGui.InputFloat(UiText.T("总时间（秒）","Time (s)", "時間（秒）"),ref editKeyTime,0,0,"%.3f",ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.TextDisabled(UiText.T($"移动 {editTimeKeys.Count} 帧，保留相对间距。",$"Move {editTimeKeys.Count} keys, preserving spacing."));
        if((ImGui.Button(UiText.T("应用","Apply"))||apply)&&float.IsFinite(editKeyTime))
        {
            float delta=Math.Max(editKeyTime-editKeyAnchor,-controller.MinimumTimelineKeyTime(editTimeKeys));
            controller.MoveTimelineKeyframes(editTimeKeys,delta);
            if (!editTimeKeys.Any(TimelineController.IsWorldTimingKey))
                controller.SetDirectorCurrentTime(Math.Max(0,editKeyAnchor+delta),true);
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
    private void DrawSnapGrid(ImDrawListPtr draw,Vector2 origin,float zeroX,float left,float right,float duration,float pixelsPerSecond)
    {
        float step=state.Grid.Step();
        if(step<=0||step*pixelsPerSecond<4)return;
        int first=(int)Math.Max(0,Math.Floor((left-zeroX)/pixelsPerSecond/step));
        int last=(int)Math.Min(Math.Ceiling(duration/step),Math.Ceiling((right-zeroX)/pixelsPerSecond/step));
        uint color=ImGui.GetColorU32(new Vector4(.4f,.6f,.7f,.20f));
        for(int i=first;i<=last;i++)
        {
            float x=zeroX+i*step*pixelsPerSecond;
            draw.AddLine(new Vector2(x,origin.Y+28*VisualScale),new Vector2(x,origin.Y+VisibleTrackHeight-8*VisualScale),color);
        }
    }
}
