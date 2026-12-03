#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private sealed record ReceivedMirrorPose(ActorBinding Binding, ActorBonePreview[] Channels,
        IReadOnlyList<ActorFaceOverride> FaceControls)
    {
        public FaceDraft? Face { get; set; }
    }
    private readonly Dictionary<TimelineActorEntity, ReceivedMirrorPose> receivedMirrorPoses = new();

    // Call on the controller thread for the workspace actor dedicated to this mirror role.
    public bool TryApplyReceivedMirrorPose(TimelineActorEntity actor,
        IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> bones, IReadOnlyDictionary<ActorBoneId, Vector3> positions,
        bool boneOffsets = false, IReadOnlyList<ActorFaceOverride>? faceControls = null)
    {
        faceControls ??= [];
        if (bones.Count == 0 && positions.Count == 0 && faceControls.Count == 0)
        {
            ClearReceivedMirrorPose(actor);
            return true;
        }

        ObserveBoneScene();
        if (boneDriver == null || !ActorWorkspaceEntries.Contains(actor) || actorSpawnDriver?.Owns(actor.Binding) != true)
            return false;
        if (!IsBoneEditInGPose && !AllowWorldBonePreview)
        {
            if (faceControls.Count == 0)
            {
                ClearReceivedMirrorPose(actor);
                return bones.Count == 0 && positions.Count == 0;
            }
            bones = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
            positions = new Dictionary<ActorBoneId, Vector3>();
        }
        if (faceControls.Any(item => !item.IsValid()) || faceControls.Select(item => item.Control).Distinct().Count() != faceControls.Count)
            return false;

        var binding = CloneBinding(actor.Binding);
        var authored = new Dictionary<ActorBoneId, ActorBonePreview>(bones.Count);
        var rigs = new Dictionary<int, ActorBoneRigIdentity>();
        foreach (var (bone, value) in bones)
        {
            if (value.IsEmpty || !TryNormalizeBoneAdjustment(value, out var normalized) ||
                !boneDriver.TryRead(binding, bone, out _)) return false;
            if (!rigs.TryGetValue(bone.Partial, out var rig))
            {
                if (!TryReadEditableBoneRig(binding, bone.Partial, out rig)) return false;
                rigs.Add(bone.Partial, rig);
            }
            var absolute = boneOffsets ? default : normalized;
            authored.Add(bone, new ActorBonePreview(binding, bone, absolute, rig, RenderedChannels: absolute)
            { AnimationOffsets = boneOffsets ? normalized : default });
        }

        if (positions.Count != 0)
        {
            if (boneDriver.ReadPositionIkRig(binding, positions.Keys.ToArray()) is not { } rig) return false;
            var targets = new Dictionary<BodyEffector, BodyIkTarget>();
            foreach (var (bone, position) in positions)
            {
                var effector = new BodyEffector(bone.Name);
                if (!ActorFullBodyIk.IsFinite(position) || !rig.Effectors.TryGetValue(effector, out int index) ||
                    rig.Joints[index].Bone != bone) return false;
                targets.Add(effector, new(position, Quaternion.Identity));
            }
            var actorSpace = rig with { ModelToWorld = Matrix4x4.Identity };
            if (!ActorFullBodyIk.TrySolvePositions(actorSpace, targets, actor.PoseConstraintMode ?? defaultBodyIkConstraintMode,
                BodyIkFollowThreshold, out var solved) || !TryReadEditableBoneRig(binding, 0, out var identity)) return false;
            foreach (var (bone, value) in solved)
            {
                var priorEdit = authored.TryGetValue(bone, out var manual)
                    ? manual : new ActorBonePreview(binding, bone, default, identity);
                authored[bone] = priorEdit with
                {
                    Value = priorEdit.Value.Overlay(value),
                    RenderedChannels = priorEdit.RenderedChannels.Overlay(value),
                    AnimationOffsets = priorEdit.AnimationOffsets.Without(value)
                };
            }
        }

        var prior = receivedMirrorPoses.GetValueOrDefault(actor);
        receivedMirrorPoses[actor] = new(binding, authored.Values.ToArray(), faceControls.ToArray())
        {
            Face = prior != null && SameSceneBinding(prior.Binding, binding) && prior.FaceControls.SequenceEqual(faceControls)
                ? prior.Face : null
        };
        PublishBonePreview();
        return true;
    }

    internal void AdoptReceivedMirrorPose(TimelineActorEntity actor)
    {
        if (!receivedMirrorPoses.Remove(actor, out var mirror) || !SameSceneBinding(actor.Binding, mirror.Binding)) return;
        foreach (var channel in mirror.Channels)
        {
            if (channel.Rig is not { } rig || boneDriver?.TryRead(actor.Binding, channel.Bone, out var native) != true) continue;
            var mask = channel.Value.Overlay(channel.AnimationOffsets);
            var rendered = native.ForChannels(mask);
            GetActorBoneDraft(actor, channel.Bone, updateFocus: false)
                .SetValue(channel.Bone, rendered, rig, merge: true, native, rendered);
        }
        if (mirror.Face != null)
            GetActorBoneDraft(actor, default, updateFocus: false).Face = mirror.Face;
        PublishBonePreview();
    }

    public void ClearReceivedMirrorPose(TimelineActorEntity actor)
    {
        if (receivedMirrorPoses.Remove(actor)) PublishBonePreview();
    }

    private FaceDraft? CurrentReceivedMirrorFace(TimelineActorEntity actor, ReceivedMirrorPose mirror)
    {
        if (mirror.FaceControls.Count == 0 || boneDriver == null || !ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Face) ||
            appearanceDriver?.IsRedrawing(actor.Binding) == true) return null;
        var playback = ActorAnimationPlaybackSample(actor);
        if (mirror.Face is { } current && current.Additive == AdditiveBonePose &&
            TryReadEditableBoneRig(actor.Binding, current.Partial, out var rig) && rig == current.Rig &&
            current.MatchesNativePose(actor.Binding, boneDriver, playback.Timeline, playback.Time)) return current;
        var face = CaptureFaceDraft(actor);
        face?.ApplyOverrides(mirror.FaceControls);
        return mirror.Face = face;
    }

    private void AppendReceivedMirrorPose(TimelineActorEntity actor, ReceivedMirrorPose mirror, List<ActorBonePreview> preview,
        List<BodyIkPreview>? pins, List<MutedBoneLayers>? muted)
    {
        if (!SameSceneBinding(actor.Binding, mirror.Binding) || actorSpawnDriver?.Owns(actor.Binding) != true)
        {
            receivedMirrorPoses.Remove(actor);
            AppendActorBonePreview(actor, preview, pins: pins, muted: muted);
            return;
        }
        var face = CurrentReceivedMirrorFace(actor, mirror);
        if (mirror.Channels.Length == 0)
        {
            AppendActorBonePreview(actor, preview, pins: pins, muted: muted, faceOverride: face);
            return;
        }
        var enabled = mirror.Channels.Where(item => ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(item.Bone)));
        if (face == null || face.Pose.Count == 0)
        {
            preview.AddRange(enabled);
            return;
        }
        var channels = enabled.ToDictionary(item => item.Bone);
        foreach (var (bone, value) in face.Pose)
        {
            if (channels.TryGetValue(bone, out var manual))
            {
                var remaining = value.Without(manual.Value.Overlay(manual.AnimationOffsets));
                channels[bone] = manual with
                {
                    Value = remaining.Overlay(manual.Value),
                    BasePose = face.BasePose(bone).ForChannels(remaining),
                    Additive = AdditiveBonePose && !remaining.IsEmpty
                };
            }
            else
                channels.Add(bone, new(mirror.Binding, bone, value, face.Rig, face.BasePose(bone), AdditiveBonePose));
        }
        preview.AddRange(channels.Values);
    }

    private void AppendWorldMirrorFaces(List<ActorBonePreview> preview)
    {
        foreach (var (actor, mirror) in receivedMirrorPoses)
        {
            if (!SameSceneBinding(actor.Binding, mirror.Binding) || !OwnsMirrorVirtualActor(actor) ||
                CurrentReceivedMirrorFace(actor, mirror) is not { } face) continue;
            foreach (var (bone, value) in face.Pose)
                preview.Add(new ActorBonePreview(mirror.Binding, bone, value, face.Rig, face.BasePose(bone), AdditiveBonePose));
        }
    }
}
