using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private sealed record PausedPlayback(bool Director,bool Camera,bool Actor,bool Animation,bool Multi,bool Workspace,
        bool ResetAnimations = false);
    private PausedPlayback? pausedPlayback;
    private readonly List<(ActorBinding Binding,float Speed)> pausedActorSpeeds=new();
    public bool IsPlaybackPaused=>pausedPlayback!=null;
    public void PausePlayback() => PausePlayback(freezeAnimations: true);

    private void PausePlayback(bool freezeAnimations, bool includeCamera = true)
    {
        StopReferenceAudio();
        foreach(var state in groupActorPlaybacks.Values)
        {
            if(freezeAnimations&&state.RunWhilePaused&&IsPlaybackPaused) FreezeActorAnimation(state.Binding);
            state.RunWhilePaused=false;
        }
        foreach(var loop in manualAnimationLoops.Values)
        {
            if(freezeAnimations&&loop.RunWhilePaused&&IsPlaybackPaused) FreezeActorAnimation(loop.Binding);
            loop.RunWhilePaused=false;
        }
        if (!IsDirectorPlaying && !(includeCamera && IsCameraPlaying) && !IsActorPlaying && !IsActorAnimationPlaying &&
            !IsMultiActorAnimationPlaying && !IsActorWorkspacePlaying && (IsPlaybackPaused ||
            manualAnimationLoops.Count == 0 && groupActorPlaybacks.Count == 0 && oneShots.Count == 0)) return;
        if (includeCamera || IsDirectorPlaying) sceneObjectDriver?.SetPaused(true);
        var previous = pausedPlayback;
        pausedPlayback = new(IsDirectorPlaying || previous?.Director == true, (includeCamera && IsCameraPlaying) || previous?.Camera == true,
            IsActorPlaying || previous?.Actor == true, IsActorAnimationPlaying || previous?.Animation == true,
            IsMultiActorAnimationPlaying || previous?.Multi == true, IsActorWorkspacePlaying || previous?.Workspace == true,
            previous?.ResetAnimations == true);
        if (IsDirectorPlaying && HasSceneEditorPreviewAtCursor) heldScenePlaybackFrame = DirectorCurrentTime;
        if (freezeAnimations) FreezePlaybackAnimations();
        if (includeCamera) IsCameraPlaying = false;
        IsDirectorPlaying=IsActorPlaying=IsActorAnimationPlaying=IsMultiActorAnimationPlaying=IsActorWorkspacePlaying=false;
    }

    private void FreezePlaybackAnimations()
    {
        IEnumerable<ActorBinding> targets=(IsDirectorPlaying||IsActorWorkspacePlaying)
            ?GetActorWorkspacePlaybackEntries().Where(a=>a.RootTimeline.Keyframes.Count>0||TimelineMath.HasActorAnimationContent(a.AnimationTimeline)).Select(a=>a.Binding)
            :Enumerable.Empty<ActorBinding>();
        if(IsMultiActorAnimationPlaying)targets=targets.Concat(ActorAnimationTracks.Select(t=>t.Binding));
        if(IsActorPlaying && rootPlaybackBinding != null)targets=targets.Append(rootPlaybackBinding);
        if(IsActorAnimationPlaying&&singleAnimationBinding is { } current)targets=targets.Append(current);
        targets=targets.Concat(oneShots.Values.Select(s=>s.Binding));
        targets=targets.Concat(manualAnimationLoops.Values.Select(loop=>loop.Binding)).Concat(groupActorPlaybacks.Values.Select(s=>s.Binding));
        foreach (var binding in targets)
            if (!ActorWorkspaceEntries.Any(actor => actor.BoneKeyPreviewTime.HasValue && SameSceneBinding(actor.Binding, binding)))
                FreezeActorAnimation(binding);
    }
    private void FreezeActorAnimation(ActorBinding binding)
    {
        if (IsMirrorBindingReserved(binding)) return;
        if (pausedActorSpeeds.Any(item => SameSceneBinding(item.Binding, binding))) return;
        if (actorAnimationDriver.TryRead(binding, out var frame) && PauseNativeAnimation(binding))
            pausedActorSpeeds.Add((CloneBinding(binding), frame.Speed));
    }
    private bool PauseNativeAnimation(ActorBinding binding)=>actorAnimationDriver.TryPause(binding)||actorAnimationDriver.TryApplyOverallSpeed(binding,0);

    private void SeekPausedPlaybackClocks(float rootTime, float animationTime, float cameraTime, bool includeCamera)
    {
        if (pausedPlayback is not { } paused) return;
        if (paused.Camera && includeCamera) cameraPlaybackTime = cameraTime;
        if (paused.Actor) actorPlaybackTime = rootTime;
        if (paused.Animation)
            lastActorAnimationPlaybackTime = actorAnimationPlaybackTime = animationTime;
        if (paused.Multi)
            MultiActorAnimationState.CurrentTime = lastMultiActorAnimationPlaybackTime = multiActorAnimationPlaybackTime = animationTime;
        if (paused.Workspace)
        {
            lastActorWorkspacePlaybackTime = actorWorkspacePlaybackTime = rootTime;
            lastActorWorkspaceAnimationPlaybackTime = actorWorkspaceAnimationPlaybackTime = animationTime;
        }
    }

    public void PausePlaybackAndResetAnimations()
    {
        SuppressAppearanceMotionRestore();
        ReleaseDirectorEndHolds();
        PausePlayback(freezeAnimations: false);
        pausedActorSpeeds.Clear();
        ClearGroupPlayback();
        ClearManualAnimationLoops();
        ReleaseAnimationScrub();
        ResetLocalActorAnimations();
        oneShots.Clear();
        if (pausedPlayback is { } paused)
        {
            pausedPlayback = paused with { ResetAnimations = true };
            ReleaseCameraForAnimationReset(paused);
        }
    }

    private bool ResumePausedPlayback()
    {
        bool resumedGroup = ResumeGroupBoneKeys();
        if (pausedPlayback == null && resumedGroup) return true;
        ReleaseAnimationScrub(pausedPlayback);
        if(pausedPlayback is not { } paused)return false;
        ReacquirePausedTimelineCamera(paused);
        RestorePausedAnimationSpeeds();pausedPlayback=null;sceneObjectDriver?.SetPaused(false);
        IsDirectorPlaying |= paused.Director; IsCameraPlaying |= paused.Camera; IsActorPlaying |= paused.Actor;
        IsActorAnimationPlaying |= paused.Animation; IsMultiActorAnimationPlaying |= paused.Multi; IsActorWorkspacePlaying |= paused.Workspace;
        // A track may have been muted after the native pause saved its original rates.
        UpdateMutedTracks();
        if (paused.Director)
        {
            if (directWorldFrame?.Environment != null)
                ApplyWorldAtTime(DirectorCurrentTime, takeTimelineEnvironment: true);
            if (HasSceneEditorPreviewAtCursor && SelectedSceneObject is { } entry)
                ApplySceneEditorPreview(entry, entry.Sample(DirectorCurrentTime));
        }
        return paused.Director||paused.Camera||paused.Actor||paused.Animation||paused.Multi||paused.Workspace||manualAnimationLoops.Count>0||groupActorPlaybacks.Count>0;
    }
    private void RestorePausedAnimationSpeeds(ActorBinding binding = null)
    {
        for (int i = pausedActorSpeeds.Count - 1; i >= 0; i--)
        {
            var item = pausedActorSpeeds[i];
            if (binding != null && !SameSceneBinding(item.Binding, binding)) continue;
            if (binding == null && IsActorLoopPaused(item.Binding)) continue;
            if(!actorAnimationDriver.TryResume(item.Binding)&&actorAnimationDriver.TryRead(item.Binding,out var frame)&&Math.Abs(frame.Speed)<.0001f)actorAnimationDriver.TryApplyOverallSpeed(item.Binding,item.Speed);
            pausedActorSpeeds.RemoveAt(i);
        }
    }

    private void ReleaseStoppedActorTransport(ActorBinding binding)
    {
        if (IsGroupPlaybackBinding(binding)) return;
        ReleaseActorKeyScrub(binding);
        foreach (var key in oneShots.Where(item => SameSceneBinding(item.Value.Binding, binding)).Select(item => item.Key).ToArray())
            oneShots.Remove(key);
    }

    private void ReleaseActorKeyScrub(ActorBinding binding)
    {
        RestorePausedAnimationSpeeds(binding);
        string identity = ManualAnimationIdentity(binding);
        if (scrubbedAnimations.ContainsKey(identity))
        {
            actorAnimationDriver.CancelSeek(binding);
            actorAnimationDriver.TryResume(binding);
        }
        ForgetActorScrub(identity);
    }

    private void FinishPlaybackStop(PausedPlayback remaining)
    {
        pausedPlayback = remaining;
        if (remaining.Director || remaining.Camera || remaining.Actor || remaining.Animation || remaining.Multi ||
            remaining.Workspace || groupActorPlaybacks.Count != 0 || manualAnimationLoops.Count != 0 || oneShots.Count != 0) return;
        RestorePausedAnimationSpeeds();
        pausedPlayback = null;
        if (!preserveSceneObjectsDuringCleanup) sceneObjectDriver?.SetPaused(false);
    }

    private void StopActorTransportsForSwitch(bool includeRoot = false)
    {
        if (IsDirectorPlaying || pausedPlayback?.Director == true) StopDirectorPlayback(keepWorldPreview: false);
        if (IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) StopActorWorkspacePlayback();
        if (includeRoot && (IsActorPlaying || pausedPlayback?.Actor == true)) StopActorPlayback();
        if (singleAnimationBinding != null || pausedPlayback?.Animation == true) StopActorAnimationPlayback();
        if (IsMultiActorAnimationPlaying || pausedPlayback?.Multi == true) StopAllActorAnimationPlayback();
    }

    private bool HasSeparateAnimationPlayback(ActorBinding binding) =>
        ((IsActorAnimationPlaying || pausedPlayback?.Animation == true) && singleAnimationBinding != null &&
            SameSceneBinding(singleAnimationBinding, binding)) ||
        ((IsMultiActorAnimationPlaying || pausedPlayback?.Multi == true) &&
            ActorAnimationTracks.Any(track => SameSceneBinding(track.Binding, binding)));

    private void ReturnAnimationToRootPlayback(ActorBinding binding)
    {
        if ((!IsActorPlaying && pausedPlayback?.Actor != true) || rootPlaybackBinding == null ||
            !SameSceneBinding(rootPlaybackBinding, binding) || !TryGetRootPlaybackTimelines(out _, out var animation)) return;
        if (pausedPlayback?.Actor == true)
        {
            FreezeActorAnimation(binding);
            if (SyncActorAnimationWithActorPlayback)
                PreviewAnimationPhase(animation, binding, actorPlaybackTime, ActorRootPlaybackScale);
        }
        else if (SyncActorAnimationWithActorPlayback)
            TriggerActorAnimationAtOrBefore(animation, binding, actorPlaybackTime);
        if (DrivesRootAnimation)
        {
            SetRenderedTakesCompleted(binding, false);
            ApplyActorGazeAtTime(animation, binding, actorPlaybackTime);
            PublishBonePreview();
        }
    }
    private void ClearPlaybackPause(){ReleaseDirectorEndHolds();ReleaseAnimationScrub();RestorePausedAnimationSpeeds();pausedPlayback=null;if (!preserveSceneObjectsDuringCleanup) sceneObjectDriver?.SetPaused(false);}
    private bool preserveCameraDuringCleanup;
    private bool preserveSceneObjectsDuringCleanup;
    private bool preserveBoneDraftsDuringCleanup;

    private void RunPreservingBonePreview(Action action)
    {
        bool previous = preserveBoneDraftsDuringCleanup;
        preserveBoneDraftsDuringCleanup = true;
        try { action(); }
        finally
        {
            preserveBoneDraftsDuringCleanup = previous;
            if (!previous) PublishBonePreview();
        }
    }

    private void StopTimelineForEdit(bool resetWorld = false)
    {
        bool previousCamera = preserveCameraDuringCleanup, previousScene = preserveSceneObjectsDuringCleanup;
        bool previousBones = preserveBoneDraftsDuringCleanup;
        preserveCameraDuringCleanup = preserveSceneObjectsDuringCleanup = preserveBoneDraftsDuringCleanup = true;
        try { StopAll(resetWorld); }
        finally
        {
            preserveCameraDuringCleanup = previousCamera;
            preserveSceneObjectsDuringCleanup = previousScene;
            preserveBoneDraftsDuringCleanup = previousBones;
        }
    }

    private void ReleaseSceneObjectOutput(bool keepWorldPreview = false)
    {
        if (preserveSceneObjectsDuringCleanup) return;
        if (keepWorldPreview)
        {
            foreach (var entry in sceneObjects.Where(entry => entry.IsVfx))
            {
                sceneObjectDriver?.Remove(entry.Id);
                sceneActiveCues.Remove(entry.Id);
            }
            return;
        }
        sceneObjectDriver?.Clear();
        sceneActiveCues.Clear();
    }
    private void ReleaseCameraOutput()
    {
        if (!preserveCameraDuringCleanup && !(IsCameraRecording && cameraDriver.IsFreeCameraEnabled))
            cameraDriver.StopPlayback();
    }
    private void ReleaseDofOutput()
    {
        if (preserveCameraDuringCleanup) return;
        dofPreviewActive = false;
        cameraDofDriver.Reset();
    }
}
