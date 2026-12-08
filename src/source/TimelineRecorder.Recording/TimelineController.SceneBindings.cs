using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    // Brio DalamudService.GetGposeCharacterFromObjectTableByName and
    // ActorTableHelpers' 0..199 / 201..439 ranges (GPL-3.0, LICENSES/Brio-0.8.0.12.txt).
    // Keep each logical role and its authored data, switch only runtime bindings.
    private sealed class ActorModeLink
    {
        public ActorBinding? World,GPose;
        public ActorBinding Origin=null!,LastApplied=null!;
    }
    private IClientState? actorBindingClient;
    private IObjectTable? actorBindingObjects;
    private ITargetManager? actorBindingTargets;
    private bool? actorBindingGpose;
    private float actorBindingPoll;
    private readonly Dictionary<string,ActorModeLink> actorModeLinks=new();
    public string ActorBindingModeStatus {get;private set;}="";
    public void AttachActorSceneBindings(IClientState client,IObjectTable objects, ITargetManager? targets = null)
    {actorBindingClient=client;actorBindingObjects=objects;actorBindingTargets=targets;actorBindingGpose=null;actorBindingPoll=0;}

    public void SynchronizeActorSceneBindings(float delta=0)
    {
        if(actorBindingClient==null||actorBindingObjects==null)return;
        bool gpose=actorBindingClient.IsGPosing,changed=actorBindingGpose!=gpose;
        actorBindingPoll-=delta;
        if(!changed&&actorBindingPoll>0)return;
        actorBindingPoll=.25f;
        if(changed)
        {
            // Finish the existing take before changing any target; these calls
            // preserve authored tracks and never reset the camera/free camera.
            if(IsNativeBoneRecording)CancelNativeBoneRecord(gpose?"进入 GPose，骨骼参数采集已停止并保留缓存。":"退出 GPose，骨骼参数采集已停止并保留缓存。");
            if(IsActorWorkspaceRecording)StopActorWorkspaceRecord(sampleFinal: false);
            if(IsActorRecording)StopActorRecord(sampleFinal: false);
            if(IsActorAnimationRecording)StopActorAnimationRecord(sampleFinal: false);
            CaptureCurrentEditorsToSelectedWorkspaceEntry();
            boneDrafts.Clear();
            PausePlayback();ClearPlaybackPause();
            if (actorBindingGpose.HasValue) actorVfxDriver.Reset();
            actorGazeDriver.ResetAll();nativeEyeDriver.Reset();ResetNativeEyePlaybackDrivers();
            actorBindingGpose=gpose;pickerUpdated=-1000;
        }
        var objects=actorBindingObjects.Where(o=>o is ICharacter&&o.Address!=0).ToArray();
        var reserved=new HashSet<ushort>();
        var preferred=(actorDriver.EnumerateActors()??Array.Empty<ActorBinding>()).GroupBy(b=>b.ObjectIndex).ToDictionary(g=>g.Key,g=>g.First());
        var alive=ActorWorkspaceEntries.Select(a=>a.Id).ToHashSet();
        foreach(string id in actorModeLinks.Keys.Where(id=>!alive.Contains(id)).ToArray())actorModeLinks.Remove(id);
        bool selectedChanged = false;
        int pending = 0;
        var reboundActorIds = new HashSet<string>(StringComparer.Ordinal);
        foreach(var actor in ActorWorkspaceEntries)
        {
            if(actor.Binding.Source is not (ActorBindingSource.NativeGameObject or ActorBindingSource.BrioActor))continue;
            if(actor.Binding.ObjectIndex==0&&actor.Binding.GameObjectId==0&&actor.Binding.EntityId==0&&actor.Binding.DataId==0&&string.IsNullOrEmpty(actor.Binding.Name))continue;
            // An explicitly spawned AAA unit is already an independent actor.
            // Do not guess a similarly named GPose unit for it.
            if(actorSpawnDriver?.Owns(actor.Binding)==true || actor.Binding.LocalEntityGeneration != 0)continue;
            if(!actorModeLinks.TryGetValue(actor.Id,out var link)||!SameSceneBinding(actor.Binding,link.LastApplied))
            {
                var source=CloneBinding(actor.Binding);
                link=new(){Origin=source,LastApplied=source};
                if(source.ObjectIndex<200)link.World=source;
                else if(gpose&&source.ObjectIndex is >=201 and <=439)link.GPose=source;
                else continue; // Independent non-GPose client unit; leave it alone.
                actorModeLinks[actor.Id]=link;
            }
            ActorBinding? remembered=gpose?link.GPose:link.World;
            IGameObject? target=remembered==null?null:objects.FirstOrDefault(o=>IsModeObject(o,gpose)&&ActorResolver.SameLifetime(remembered,o)&&!reserved.Contains(o.ObjectIndex));
            var identity=remembered??(gpose?link.World:link.GPose)??link.Origin;
            target??=FindModeCounterpart(identity,gpose,objects,reserved,b=>actorSpawnDriver?.Owns(b)==true);
            ActorBinding next;
            if(target==null)
            {
                // A pending binding must not keep writing the invisible world
                // actor while its GPose counterpart is still being constructed.
                next=new(){Source=identity.Source,Name=identity.Name,ObjectKind=identity.ObjectKind,DataId=identity.DataId,ObjectIndex=ushort.MaxValue};
                pending++;
            }
            else
            {
                next=ActorResolver.Snapshot(target);
                if(preferred.TryGetValue(next.ObjectIndex,out var backend)&&backend.GameObjectId==next.GameObjectId&&backend.EntityId==next.EntityId)next=CloneBinding(backend);
                reserved.Add(next.ObjectIndex);
                if(gpose)link.GPose=CloneBinding(next);else link.World=CloneBinding(next);
            }
            if(!SameSceneBinding(actor.Binding,next))
            {
                if(!selectedChanged)CaptureCurrentEditorsToSelectedWorkspaceEntry();
                ApplyActorSceneBinding(actor,next);
                selectedChanged |= actor.Id == SelectedActorWorkspaceEntry?.Id;
                reboundActorIds.Add(actor.Id);
            }
            link.LastApplied=CloneBinding(next);
        }
        if (reboundActorIds.Count > 0)
        {
            RebindWorkspaceGazeRoles();
            if (selectedChanged) LoadSelectedWorkspaceEntryToEditors();
            RetargetSceneEffects(reboundActorIds);
            PublishBonePreview();
        }
        ActorBindingModeStatus=pending>0?$"等待 {pending} 个{(gpose?"GPose":"普通场景")}对应单位；轨道数据已保留。":"";
    }
    private IReadOnlyList<ActorBinding> FilterSceneActorChoices(IReadOnlyList<ActorBinding> actors)
    {
        if(actorBindingClient==null)return actors;
        bool gpose=actorBindingClient.IsGPosing;
        return actors.Where(b=>actorSpawnDriver?.Owns(b)==true||(gpose?b.ObjectIndex is >=201 and <=439:b.ObjectIndex<201||b.ObjectIndex>439)).ToArray();
    }
    private static bool SameSceneObject(ActorBinding a,ActorBinding b)=>a.ObjectIndex==b.ObjectIndex
        &&a.GameObjectId==b.GameObjectId&&a.EntityId==b.EntityId&&a.DataId==b.DataId;
    private TimelineActorEntity? FindSceneActorEntry(ActorBinding binding)
    {
        var exact=ActorWorkspaceEntries.FirstOrDefault(a=>SameActorBinding(a.Binding,binding));if(exact!=null)return exact;
        if(actorBindingClient==null||binding.Source is not (ActorBindingSource.NativeGameObject or ActorBindingSource.BrioActor))return null;
        foreach(var actor in ActorWorkspaceEntries)
        {
            if(actorSpawnDriver?.Owns(actor.Binding)==true)continue;
            if(SameSceneObject(actor.Binding,binding))return actor;
            if(!actorModeLinks.TryGetValue(actor.Id,out var link))continue;
            if(new[]{link.World,link.GPose,link.Origin}.Any(b=>b!=null&&SameSceneObject(b,binding)))return actor;
        }
        return null;
    }
    private static bool SameSceneBinding(ActorBinding a,ActorBinding b)=>a.Source==b.Source&&a.ObjectIndex==b.ObjectIndex&&a.GameObjectId==b.GameObjectId&&a.EntityId==b.EntityId&&a.DataId==b.DataId&&a.Name==b.Name&&a.ObjectKind==b.ObjectKind&&
        a.LocalEntityGeneration==b.LocalEntityGeneration&&(a.LocalEntityGeneration==0||a.NativeAddress==b.NativeAddress);
    private static bool IsModeObject(IGameObject actor,bool gpose)=>gpose?actor.ObjectIndex is >=201 and <=439:actor.ObjectIndex<200;
    public static IGameObject? FindModeCounterpart(ActorBinding source,bool gpose,IEnumerable<IGameObject> objects,ISet<ushort>? reserved=null,Func<ActorBinding,bool>? owned=null)
    {
        var candidates=objects.Where(o=>o is ICharacter&&o.Address!=0&&IsModeObject(o,gpose)&&reserved?.Contains(o.ObjectIndex)!=true&&owned?.Invoke(ActorResolver.Snapshot(o))!=true).ToArray();
        // Prefer a preserved network identity if the client retained it. GPose
        // commonly changes it to an object-table ID, so use Brio's name route
        // only when there is exactly one compatible counterpart.
        if(source.EntityId is not 0 and not 0xE0000000)
        {
            var strong=candidates.Where(o=>o.EntityId==source.EntityId).ToArray();
            if(strong.Length==1)return strong[0];
        }
        var named=candidates.Where(o=>!string.IsNullOrEmpty(source.Name)&&string.Equals(o.Name.TextValue,source.Name,StringComparison.Ordinal)).ToArray();
        if(source.DataId!=0)
        {
            var exact=named.Where(o=>o.BaseId==source.DataId).ToArray();
            if(exact.Length==1)return exact[0];
            if(exact.Length>1)return null;
        }
        return named.Length==1?named[0]:null;
    }
    private void ApplyActorSceneBinding(TimelineActorEntity actor, ActorBinding next, bool retargetImportHistory = false)
    {
        var previous=actor.Binding;
        FinishRecordingForActor(actor);
        actorVfxDriver.ReleaseBinding(previous);
        ReleaseActorBoneKeyPreview(actor);
        EndPoseEdit(actor);
        StopGroupActorPlayback(actor.Id);StopManualAnimationLoop(previous);
        ReleaseDirectorEndHolds(previous);
        actorAnimationDriver.TryReset(previous);actorGazeDriver.Reset(previous);
        foreach(var channel in Enum.GetValues<ActorParameterChannel>())parameterDriver?.Reset(previous,channel);
        actor.Binding=CloneBinding(next);actor.RootTimeline.Binding=CloneBinding(next);actor.AnimationTimeline.Binding=CloneBinding(next);
        foreach (var key in CameraTimeline.Keyframes) RetargetCameraKey(key);
        RetargetCameraKey(manualCameraFrame);
        if (!retargetImportHistory) return;

        int actorSlot = ActorWorkspaceEntries.ToList().IndexOf(actor) + 1;
        ulong previousTarget = GazeTargetId(previous);
        ulong newTarget = GazeTargetId(next);
        VisitActorReferencesInHistory(RetargetCameraKey, gaze =>
        {
            if (gaze.NativeMode == 1 && gaze.TargetActorSlot == actorSlot &&
                (gaze.NativeTargetId == 0 || gaze.NativeTargetId == previousTarget))
                gaze.NativeTargetId = newTarget;
        });

        void RetargetCameraKey(CameraKeyframe key)
        {
            if (key.FollowActorBinding is { } binding && SameSceneBinding(binding, previous))
                key.FollowActorBinding = CloneBinding(next);
        }
    }

    private void ReleaseActorReferencesBeforeRemoval(IReadOnlyCollection<TimelineActorEntity> removed)
    {
        var removedIds = removed.Select(actor => actor.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (viewer, target) in localMirrorTargets.ToArray())
            if (removedIds.Contains(viewer) || removedIds.Contains(target.ActorId)) localMirrorTargets.Remove(viewer);
        var actors = ActorWorkspaceEntries;
        var survivors = actors.Where(actor => !removedIds.Contains(actor.Id)).ToArray();
        var retainedSlots = survivors.Select((actor, index) => (actor.Id, Slot: index + 1))
            .ToDictionary(pair => pair.Id, pair => pair.Slot, StringComparer.Ordinal);
        int[] updatedSlots = actors.Select(actor => retainedSlots.GetValueOrDefault(actor.Id)).ToArray();

        foreach (var actor in removed)
            if (BindingRetired(actor.Binding))
                actorVfxDriver.ReleaseBinding(actor.Binding);

        foreach (var actor in survivors) UpdateGazeTimeline(actor.AnimationTimeline);
        foreach (var track in ActorAnimationTracks) UpdateGazeTimeline(track.Timeline);
        UpdateGazeTimeline(ActorAnimationTimeline);
        if (pendingSingleGaze != null) UpdateGazeTimeline(pendingSingleGaze);
        foreach (var pending in pendingWorkspaceGaze.Values) UpdateGazeTimeline(pending);
        UpdateGazeKey(manualActorGazeFrame);

        foreach (var key in CameraTimeline.Keyframes) DetachCamera(key);
        DetachCamera(manualCameraFrame);
        foreach (var item in timelineKeyClipboard)
        {
            if (item.Data is CameraKeyframe camera) DetachCamera(camera);
            if (item.Data is ActorGazeKeyframe gaze) UpdateGazeKey(gaze);
        }
        VisitActorReferencesInHistory(DetachCamera, UpdateGazeKey);

        bool BindingRetired(ActorBinding binding) =>
            removed.Any(actor => SameActorBinding(actor.Binding, binding)) &&
            !survivors.Any(actor => SameActorBinding(actor.Binding, binding));

        void DetachCamera(CameraKeyframe key)
        {
            if (key.FollowActorBinding is not { } binding || !BindingRetired(binding)) return;
            key.FollowActorRoot = false;
            key.FollowActorBinding = null;
        }

        void UpdateGazeKey(ActorGazeKeyframe key)
        {
            if (key.NativeMode != 1 || key.TargetActorSlot <= 0 || key.TargetActorSlot > updatedSlots.Length) return;
            key.TargetActorSlot = updatedSlots[key.TargetActorSlot - 1];
            if (key.TargetActorSlot == 0) key.NativeTargetId = 0;
        }

        void UpdateGazeTimeline(ActorAnimationTimeline timeline)
        {
            foreach (var key in timeline.GazeKeyframes) UpdateGazeKey(key);
        }
    }

    private void VisitActorReferencesInHistory(Action<CameraKeyframe> camera, Action<ActorGazeKeyframe> gaze)
    {
        foreach (var snapshot in timelineUndoStack.Concat(timelineRedoStack))
        {
            IEnumerable<CameraKeyframe> keys = snapshot switch
            {
                TimelineEditSnapshot timeline => timeline.CameraTimeline.Keyframes,
                WorldKeyHistory world => world.Cameras.SelectMany(lane => lane.Keys).OfType<CameraKeyframe>(),
                BoneTrackHistory bones => bones.CameraKeys.SelectMany(lane => lane.Keys).OfType<CameraKeyframe>(),
                _ => []
            };
            foreach (var key in keys) camera(key);
            if (snapshot is not TimelineEditSnapshot saved) continue;
            VisitGazeTimeline(saved.ActorAnimationTimeline);
            if (saved.Workspace == null) continue;
            foreach (var role in saved.Workspace.Actors) VisitGazeTimeline(role.Animation);
            foreach (var track in saved.Workspace.AnimationTracks) VisitGazeTimeline(track.Timeline);
        }

        void VisitGazeTimeline(ActorAnimationTimeline timeline)
        {
            foreach (var key in timeline.GazeKeyframes) gaze(key);
        }
    }
}
