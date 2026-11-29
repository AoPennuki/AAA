using System;
using System.Collections.Generic;
using System.Linq;
namespace TimelineRecorder.Timeline;
public readonly record struct TimelineGrid(int Division)
{
    public const float CycleSeconds = 60;
    public static TimelineGrid Off => new(0);
    public static IReadOnlyList<TimelineGrid> Choices { get; } = new[]{30,60,120,240,480,960,1920}.Select(n=>new TimelineGrid(n)).Append(Off).ToArray();
    public string Label => Division<=0?"OFF":Division.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public float Step()=>Division<=0?0:CycleSeconds/Division;
    public float PointerTime(float mouseX,float zeroX,float duration,float pixelsPerSecond)
    {
        if(!float.IsFinite(mouseX)||!float.IsFinite(zeroX)||!float.IsFinite(pixelsPerSecond)||pixelsPerSecond<=0)return 0;
        float time=Math.Clamp((mouseX-zeroX)/pixelsPerSecond,0,Math.Max(0,duration));
        return Math.Clamp(Snap(time,pixelsPerSecond),0,Math.Max(0,duration));
    }
    public float Snap(float seconds,float pixelsPerSecond,float tolerancePixels=6)
        => TrySnap(seconds, pixelsPerSecond, out float snapped, tolerancePixels) ? snapped : seconds;

    public bool TrySnap(float seconds, float pixelsPerSecond, out float snapped, float tolerancePixels = 6)
    {
        snapped = seconds;
        float step = Step();
        if (step <= 0 || !float.IsFinite(seconds) || !float.IsFinite(pixelsPerSecond) || pixelsPerSecond <= 0) return false;
        float nearest = (float)(Math.Round((double)seconds / step) * step);
        if (!(Math.Abs(nearest - seconds) <= Math.Min(step * .25f, tolerancePixels / pixelsPerSecond))) return false;
        snapped = nearest;
        return true;
    }
}
