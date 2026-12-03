#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private readonly Dictionary<ActorBindingIdentity, NativeActorVfxCapture.Watch> nativeVfxRecording = new();

    private void UpdateNativeVfxRecording()
    {
        if (actorVfxDriver is not OwnedActorVfxDriver vfx) return;
        if (!IsActorWorkspaceRecording && !IsActorAnimationRecording && !IsActorRecording)
        {
            ReleaseNativeVfxRecording();
            return;
        }

        var live = new HashSet<ActorBindingIdentity>();
        if (IsActorWorkspaceRecording)
        {
            float time = ActorAnimationTimelineTimeFromDirector(actorWorkspaceRecordTime);
            foreach (var actor in GetActorWorkspaceRecordingEntries())
                if (!WorkspaceRecordingEnded(actor.Id)) Read(actor.Binding, actor.AnimationTimeline, time);
        }
        if (IsActorAnimationRecording && singleAnimationRecordBinding is { } animation)
            Read(animation, singleAnimationRecordOwner?.AnimationTimeline ?? ActorAnimationTimeline, actorAnimationRecordTime);
        else if (IsActorRecording && actorRootRecordingState is { } root)
            Read(root.Binding, singleRootRecordOwner?.AnimationTimeline ?? ActorAnimationTimeline,
                ActorAnimationTimelineTimeFromDirector(ToDirectorActorRootTime(actorRecordTime)));

        foreach (var key in nativeVfxRecording.Keys.Where(key => !live.Contains(key)).ToArray())
            if (nativeVfxRecording.Remove(key, out var removed)) removed.Dispose();

        void Read(ActorBinding binding, ActorAnimationTimeline timeline, float time)
        {
            if (!ActorLaneEnabled(binding, "vfx")) return;
            var key = ActorBindingIdentity.From(binding);
            if (!live.Add(key)) return;
            if (!nativeVfxRecording.TryGetValue(key, out var watch))
            {
                if (vfx.ObserveNativeActor(binding) is not { } observing) return;
                nativeVfxRecording.Add(key, watch = observing);
            }
            foreach (var effect in watch.Drain())
                if (effect.Started)
                    timeline.VfxEvents.Add(new ActorVfxEventKeyframe
                    {
                        Id = NewKeyframeId(), Time = Math.Max(0, time), ResourcePath = effect.Path,
                        TargetMode = effect.Target == 0 ? ActorVfxTargetMode.Self : ActorVfxTargetMode.CurrentTarget
                    });
        }
    }

    private void ReleaseNativeVfxRecording()
    {
        foreach (var watch in nativeVfxRecording.Values) watch.Dispose();
        nativeVfxRecording.Clear();
    }
}
