#nullable enable
using System;
using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

// Derived editor data only. Never insert this object into an animation timeline.
public sealed record AnimationEndMarker(string SourceToken,string Track,float Time,float SourceDuration,float Duration)
{
    public bool NativeClockVerified { get; init; }
    public static AnimationEndMarker? Create(string token,string track,float start,float duration,float keySpeed,float trackScale,bool loop, float nativeRate = 1, float? interruptedAt = null)
    {
        if(!float.IsFinite(nativeRate)||nativeRate<=0||loop||!float.IsFinite(start)||!float.IsFinite(duration)||duration<=0||!float.IsFinite(keySpeed)||keySpeed<=0||!float.IsFinite(trackScale)||trackScale<=0)return null;
        // Matches TimelineController.ScaledActorAnimationSpeed's native clamp.
        float scaledDuration=duration/(Math.Min(keySpeed*trackScale,8f)*nativeRate),end=start+scaledDuration;
        if (!float.IsFinite(end) || (interruptedAt is { } next && next < end)) return null;
        return new(token, track, end, duration, scaledDuration);
    }
    public static float Snap(float seconds,IEnumerable<AnimationEndMarker> markers,float pixelsPerSecond,ISet<string>? excluded=null,float tolerancePixels=7)
        =>TrySnap(seconds,markers,pixelsPerSecond,out float snapped,excluded,tolerancePixels)?snapped:seconds;
    public static bool TrySnap(float seconds,IEnumerable<AnimationEndMarker> markers,float pixelsPerSecond,out float snapped,ISet<string>? excluded=null,float tolerancePixels=7)
    {
        snapped=seconds;bool found=false;float distance=tolerancePixels/Math.Max(1,pixelsPerSecond);
        foreach(var marker in markers)
        {
            if(excluded?.Contains(marker.SourceToken)==true)continue;
            float delta=Math.Abs(marker.Time-seconds);
            if(delta<=distance){snapped=marker.Time;distance=delta;found=true;}
        }
        return found;
    }
}
