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
    internal (string Id, ActorBoneId[] Bones)? ReadMirrorRig(TimelineActorEntity actor)
    {
        if (appearanceDriver?.IsRedrawing(actor.Binding) == true || boneDriver?.ListCaptureBones(actor.Binding) is not { Count: > 0 } bones)
            return null;
        var mapped = bones.Select(entry => entry.Bone).Where(bone => bone.Partial is >= 0 and <= 255 &&
            bone.Name.Length is > 0 and <= 64).Distinct().Take(512).ToArray();
        return (BoneParameterLogCodec.ComputeSkeletonIdentity(bones), mapped);
    }

    internal string? ReadMirrorRigIdentity(TimelineActorEntity actor) => GetBoneSkeletonIdentity(actor.Binding);

    public bool HasAuthoredPoseEdits(TimelineActorEntity actor) =>
        FindAuthoredPoseDraft(actor) is { } draft &&
        (draft.Values.Values.Any(edit => !edit.Authored.IsEmpty) ||
            draft.AuthoredLimbTargets.Count > 0 || draft.Body?.AuthoredPositions.Count > 0);

    // Read editor inputs on the controller thread before building an outbound frame.
    public (IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> Bones,
        IReadOnlyDictionary<ActorBoneId, Vector3> IkTargets, bool BoneOffsets) ReadAuthoredPoseEdits(TimelineActorEntity actor)
    {
        var bones = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        var targets = new Dictionary<ActorBoneId, Vector3>();
        if (FindAuthoredPoseDraft(actor) is not { } draft) return (bones, targets, false);

        var currentRigs = new Dictionary<int, ActorBoneRigIdentity?>();
        foreach (var (bone, edit) in draft.Values)
            if (!edit.Authored.IsEmpty && ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.For(bone)) &&
                MatchesRig(bone.Partial, edit.Rig))
            {
                var preview = new ActorBonePreview(actor.Binding, bone, edit.Value, edit.Rig, edit.BasePose, AdditiveBonePose);
                preview = boneDriver!.MatchPreviewForEditing(preview);
                var authored = preview.Value.ForChannels(edit.Authored);
                if (AdditiveBonePose)
                    authored = BrioActorBoneDriver.ApplyRelativePose(ActorBoneAdjustment.Identity, authored, preview.BasePose ?? edit.BasePose);
                if (!authored.IsEmpty) bones.Add(bone, authored);
            }

        if (!ActorBoneLanes.Enabled(actor.DisabledTracks, ActorBoneLanes.Body)) return (bones, targets, AdditiveBonePose && bones.Count != 0);
        foreach (var (bone, target) in draft.AuthoredLimbTargets)
            if (MatchesRig(bone.Partial, target.Rig))
                targets.Add(bone, target.Position);
        if (draft.Body is { AuthoredPositions.Count: > 0 } body && MatchesRig(0, body.NativeIdentity))
            foreach (var (effector, position) in body.AuthoredPositions)
                if (body.Rig.Effectors.TryGetValue(effector, out int index))
                    targets[body.Rig.Joints[index].Bone] = position;
        return (bones, targets, AdditiveBonePose && bones.Count != 0);

        bool MatchesRig(int partial, ActorBoneRigIdentity expected)
        {
            if (!currentRigs.TryGetValue(partial, out var resolved))
            {
                resolved = TryReadEditableBoneRig(actor.Binding, partial, out var rig) ? rig : null;
                currentRigs.Add(partial, resolved);
            }
            return resolved == expected;
        }
    }

    private BoneDraft? FindAuthoredPoseDraft(TimelineActorEntity actor)
    {
        long scene = ObserveBoneScene();
        return boneDrafts.TryGetValue(actor.Id, out var draft) && draft.SceneRevision == scene &&
            SameSceneBinding(actor.Binding, draft.Binding) ? draft : null;
    }
}
