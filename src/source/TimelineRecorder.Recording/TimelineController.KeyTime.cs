using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public float MinimumTimelineKeyTime(IEnumerable<string> keyIds)
    {
        var ids=keyIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return 0;
        if (IsPoseKeySelection(ids)) return MinimumBoneKeyTime(ids);
        float min=float.PositiveInfinity;
        void Add(HashSet<string> tokens,string track,string id,float time){if(tokens.Contains(TimelineKeyId(track,id)))min=Math.Min(min,time);}
        foreach(var key in CameraTimeline.Keyframes)Add(ids,"camera",key.Id,ToDirectorCameraTime(key.Time));
        foreach(var key in CameraTimeline.LensKeyframes)Add(ids,"lens",key.Id,ToDirectorCameraTime(key.Time));
        foreach(var key in CameraTimeline.FovKeyframes)Add(ids,"fov",key.Id,ToDirectorCameraTime(key.Time));
        foreach(var key in CameraTimeline.DistanceKeyframes)Add(ids,"distance",key.Id,ToDirectorCameraTime(key.Time));
        foreach(var key in CameraTimeline.DofKeyframes)Add(ids,"dof",key.Id,ToDirectorCameraTime(key.Time));
        foreach(var key in WorldTimeline.Keyframes)Add(ids,"world",key.Id,key.Time);
        void Actor(HashSet<string> tokens,ActorTimeline root,ActorAnimationTimeline animation)
        {
            foreach(var key in root.Keyframes)Add(tokens,"root",key.Id,ToDirectorActorRootTime(key.Time));
            foreach(var key in animation.Keyframes)Add(tokens,"anim",key.Id,ToDirectorActorAnimationTime(key.Time));
            foreach(var key in animation.LipKeyframes)Add(tokens,"lip",key.Id,ToDirectorActorAnimationTime(key.Time));
            foreach(var key in animation.GazeKeyframes)Add(tokens,"gaze",key.Id,ToDirectorActorAnimationTime(key.Time));
            foreach(var key in animation.NativeEyeKeyframes)Add(tokens,"native_eye",key.Id,ToDirectorActorAnimationTime(key.Time));
            foreach(var key in animation.ParameterKeyframes)Add(tokens,"params",key.Id,ToDirectorActorAnimationTime(key.Time));
            foreach(var key in animation.RaceKeyframes)Add(tokens,"race",key.Id,ToDirectorActorAnimationTime(key.Time));
            min = Math.Min(min, EarliestBoneMoveTime(animation, LocalKeyIds(tokens, "bones:")));
            foreach(var key in animation.VfxEvents)Add(tokens,"vfx",key.Id,ToDirectorActorAnimationTime(key.Time));
        }
        if(ActorWorkspaceEntries.Count==0)Actor(ids,ActorTimeline,ActorAnimationTimeline);
        else foreach(var actor in ActorWorkspaceEntries)
        {
            var tokens=TimelineKeyReference.ForActor(ids,actor.Id,actor.Id==SelectedActorWorkspaceEntry?.Id);
            var (root, animation) = GroupActorTimelines(actor);
            Actor(tokens, root, animation);
        }
        foreach (var key in SceneKeyTimes())
            if (ids.Contains(key.Id)) min = Math.Min(min, key.Time);
        return float.IsFinite(min)?Math.Max(0,min):0;
    }
}
