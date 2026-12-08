using System;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    public bool EditMiniAnimationKey(string? actorId, string? keyId, float time, ushort animationId, uint slot)
    {
        if (actorId != SelectedActorWorkspaceEntry?.Id || !float.IsFinite(time) || slot >= 14 ||
            IsActorWorkspaceRecording || IsActorAnimationRecording || (keyId == null && actorId == null))
            return false;

        var key = ActorAnimationTimeline.Keyframes.FirstOrDefault(k => k.Id == keyId && !IsPlaybackHold(k.Id));
        if (keyId != null && key == null)
            return false;

        time = Math.Max(0, time);
        if (key != null && key.ActionTimelineId == animationId &&
            Math.Abs(ToDirectorActorAnimationTime(key.Time) - time) < .0001f)
            return true;

        CaptureCurrentEditorsToSelectedWorkspaceEntry();
        PushTimelineUndoSnapshot(includeWorkspace: true, actorScope: actorId);
        if (key == null)
        {
            key = new ActorAnimationKeyframe
            {
                Id = NewKeyframeId(),
                Time = EnsureUniqueActorAnimationTime(ActorAnimationTimelineTimeFromDirector(time), slot),
                Slot = slot,
                ActionTimelineId = animationId,
                Speed = 1,
                Interrupt = true
            };
            ActorAnimationTimeline.Keyframes.Add(key);
        }
        else
        {
            string token = actorId == null ? TimelineKeyId("anim", key.Id) : TimelineKeyReference.Actor(actorId, "anim", key.Id);
            MoveTimelineKeyframes([token], time - ToDirectorActorAnimationTime(key.Time), recordUndo: false);
            key = ActorAnimationTimeline.Keyframes.First(k => k.Id == keyId);
            key.ActionTimelineId = animationId;
        }
        SortActorAnimationTimeline();
        CaptureCurrentAnimationToSelectedWorkspaceEntry();
        SetDirectorCurrentTime(ToDirectorActorAnimationTime(key.Time), evaluate: false);
        SelectActorAnimationKeyframeById(key.Id, preview: false);
        return true;
    }
}
