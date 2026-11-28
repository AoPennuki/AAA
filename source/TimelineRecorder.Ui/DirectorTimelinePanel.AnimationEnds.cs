#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Brio.Resources;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private readonly List<AnimationEndMarker> animationEnds=new();
    private Task<Dictionary<ushort,AnimationClipTiming?>>? timingRead;
    private Dictionary<ushort,AnimationClipTiming?> timings=new();
    private string timingScope="";
    private string pendingTimingScope="";
    private int timingModel;private ushort timingHuman;
    private double nextContextRead;

    private bool HideAnimationEnds=>controller.IsDirectorPlaying||controller.IsActorPlaying||controller.IsActorAnimationPlaying||controller.IsMultiActorAnimationPlaying||controller.IsActorWorkspacePlaying||controller.IsCameraPlaying;
    private void RefreshAnimationEnds()
    {
        animationEnds.Clear();
        if(HideAnimationEnds||cameraTrackScope||FixedTrackScope||ShowActorOverview)return;
        var actor=controller.SelectedActorWorkspaceEntry;if(actor==null)return;
        // Read actor identity on the game/UI thread; only immutable resource IDs
        // cross into the worker. Poll cheaply without a native pointer cache.
        if(ImGui.GetTime()>=nextContextRead)
        {
            timingModel=controller.TryGetActorAppearance(out var appearance)?appearance.ModelCharaId:0;
            timingHuman=controller.TryReadActorDataPath(out var path)?path.Path:(ushort)101;
            nextContextRead=ImGui.GetTime()+.5;
        }
        var keys=controller.IsActorAnimationRecording?controller.ActorAnimationTimeline.Keyframes:actor.AnimationTimeline.Keyframes;
        var ids=keys.Select(k=>k.ActionTimelineId).Distinct().OrderBy(id=>id).ToArray();
        string scope=$"{actor.Id}/{timingModel}/{timingHuman}/"+string.Join(",",ids);
        if(timingRead?.IsCompleted==true)
        {
            if(timingRead.IsCompletedSuccessfully&&pendingTimingScope==scope){timings=timingRead.Result;timingScope=scope;}
            else if(timingRead.IsFaulted){_=timingRead.Exception;if(pendingTimingScope==scope){timingScope=scope;timings=new();}}
            timingRead=null;
        }
        if(timingScope!=scope)
        {
            if(timingRead==null&&GameDataProvider.Instance!=null)
            {
                pendingTimingScope=scope;int model=timingModel;ushort human=timingHuman;
                var index=GameDataProvider.Instance.AnimationTimingIndex;
                timingRead=Task.Run(()=>ids.ToDictionary(id=>id,id=>index.Get(id,model,human)));
            }
            return;
        }
        var followingEvents = new Dictionary<(uint Slot, bool Blend), float>();
        foreach (var key in keys.OrderByDescending(key => key.Time))
        {
            var lane = (key.Slot, key.Blend);
            float? next = followingEvents.TryGetValue(lane, out var nextTime) ? nextTime : null;
            followingEvents[lane] = controller.ToDirectorActorAnimationTime(key.Time);
            if (!timings.TryGetValue(key.ActionTimelineId, out var clip) || clip == null) continue;
            var marker = controller.GetAnimationEndMarker(ActorKeyToken(actor.Id, "anim", key.Id), actor.Binding,
                key, clip.Duration, clip.Loop, next);
            if (marker != null) animationEnds.Add(marker);
        }
    }
    private void DrawAnimationEnds(Vector2 origin,float duration,float pixelsPerSecond)
    {
        if(HideAnimationEnds)return;
        var draw=ImGui.GetWindowDrawList();var mouse=ImGui.GetIO().MousePos;
        float left=StickyLabelX(origin)+TrackLabelWidth,right=ImGui.GetWindowPos().X+ImGui.GetWindowSize().X;
        uint color=ImGui.GetColorU32(new Vector4(.45f,.8f,1,.85f));
        foreach(var marker in animationEnds)
        {
            float x=origin.X+TrackLabelWidth+marker.Time*pixelsPerSecond,y=origin.Y+trackLayout.Y(marker.Track);
            if(x<left+5*VisualScale||x>right||marker.Time>duration)continue;
            draw.AddRect(new Vector2(x-4*VisualScale,y-11*VisualScale),new Vector2(x+4*VisualScale,y+11*VisualScale),color,2*VisualScale,ImDrawFlags.None,1.2f*VisualScale);
            draw.AddLine(new Vector2(x,y-5*VisualScale),new Vector2(x,y+5*VisualScale),color,VisualScale);
            if(ImGui.IsWindowHovered()&&Math.Abs(mouse.X-x)<=7*VisualScale&&Math.Abs(mouse.Y-y)<=14*VisualScale&&!keyHits.Any(h=>h.Contains(mouse)))
                ImGui.SetTooltip(UiText.T($"动画结尾（虚拟标记）\n资源时长 {marker.SourceDuration:0.000} 秒\n变速后 {marker.Duration:0.000} 秒 · 结尾 {marker.Time:0.000}s\n{(marker.NativeClockVerified?"已核对客户端片段倍率":"按关键帧倍率估算；播放后核对客户端倍率")}\n仅供吸附，不参与播放。",$"Animation End (virtual marker)\nClip duration {marker.SourceDuration:0.000} s\nAt current speed {marker.Duration:0.000} s · End {marker.Time:0.000}s\n{(marker.NativeClockVerified?"Native playback rate observed":"Estimated from key speed; verified during playback")}\nSnap guide only; never played."));
        }
    }
    private float SnapAnimationEnd(float raw,float pixelsPerSecond,ISet<string>? excluded=null)
    {
        // Exact clip ends take precedence over a nearby grid division.
        return !HideAnimationEnds&&AnimationEndMarker.TrySnap(raw,animationEnds,pixelsPerSecond,out float marker,excluded)?marker:state.Grid.Snap(raw,pixelsPerSecond);
    }
    private float EditorPointerTime(float mouseX,float zeroX,float duration,float pixelsPerSecond)
        =>Math.Clamp(SnapAnimationEnd((mouseX-zeroX)/pixelsPerSecond,pixelsPerSecond),0,duration);
}
