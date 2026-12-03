#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal readonly record struct ActorBoneMarker(ActorBoneId Bone, Vector3 WorldPosition);
internal readonly record struct ActorBoneGizmoFrame(ActorBoneAdjustment Local, Matrix4x4 ParentToWorld,
    ActorBoneIkChain? Chain = null, Matrix4x4? ActorToWorld = null, ActorBoneRigIdentity? Rig = null);

internal sealed unsafe partial class BrioActorBoneDriver
{
    public bool ReadOverlay(ActorBinding binding, ActorBoneId? selected, List<ActorBoneMarker>? markers, out ActorBoneGizmoFrame? frame)
    {
        lock (gate)
        {
            markers?.Clear();
            frame = null;
            if (!InScene || Resolve(binding) is not { } actor) return false;
            var skeleton = GetSkeleton(actor);
            if (skeleton == null) return false;

            // Read the same skeleton transform and model pose used for skinning.
            // DrawObject.Scale is a separate model control and can lag or compound it.
            var world = skeleton->Transform;
            if (!TryBoneMatrix(new(world.Position, world.Rotation, world.Scale), out var modelToWorld))
                return false;

            for (int partial = 0; partial < skeleton->PartialSkeletonCount; partial++)
            {
                if (markers == null && selected?.Partial != partial) continue;
                var pose = FindPose(skeleton, partial);
                if (pose == null) continue;
                var rig = pose->Skeleton;
                ActorBoneRigIdentity? selectedRig = selected?.Partial == partial ? ObserveRig(binding, partial, actor.Address, skeleton, pose) : null;
                if (pose->LocalPose.Data == null || pose->LocalPose.Length != rig->Bones.Length ||
                    pose->ModelPose.Data == null || pose->ModelPose.Length != rig->Bones.Length) continue;
                // A local FK write or a released pin can leave the cached model transforms one update behind.
                var model = pose->GetSyncedPoseModelSpace();
                if (model == null || model->Data == null || model->Length != rig->Bones.Length) continue;

                for (int index = 0; index < model->Length; index++)
                {
                    int parent = rig->ParentIndices[index];
                    string? name = rig->Bones[index].Name.String;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    bool rootHandle = parent < 0 && partial == 0 && name is "n_root" or "n_hara" or "j_kosi";
                    if (!rootHandle && (uint)parent >= (uint)model->Length) continue;
                    var id = new ActorBoneId(name, partial, ActorBoneSlot.Character);
                    if (markers == null && id != selected) continue;
                    var translation = model->Data[index].Translation;
                    var worldPoint = Vector3.Transform(new(translation.X, translation.Y, translation.Z), modelToWorld);
                    markers?.Add(new(id, worldPoint));
                    if (id != selected) continue;
                    var local = pose->GetSyncedPoseLocalSpace();
                    if (local == null || local->Data == null || index >= local->Length) continue;
                    var parentToModel = Matrix4x4.Identity;
                    if (!rootHandle && !TryBoneMatrix(Read(model->Data + parent), out parentToModel)) continue;
                    var localValue = Read(local->Data + index);
                    var parentToWorld = parentToModel * modelToWorld;
                    // Havok composes scale and rotation separately. Keep the handle
                    // centered on the rendered joint even with nonuniform scale.
                    parentToWorld.Translation += worldPoint - Vector3.Transform(localValue.Position!.Value, parentToWorld);
                    var chain = ReadIkChain(id, rig, model->Data, index, modelToWorld);
                    frame = new(localValue, parentToWorld, chain, modelToWorld, selectedRig);
                    if (markers == null) return true;
                }
            }
            return true;
        }
    }

    private static ActorBoneIkChain? ReadIkChain(ActorBoneId endId, hkaSkeleton* rig, hkQsTransformf* model, int end,
        Matrix4x4 modelToWorld)
    {
        int depth = ActorBoneIk.UpperDepth(endId);
        if (depth == 0 || !Matrix4x4.Invert(modelToWorld, out var inverse)) return null;
        bool arm = ActorBoneIk.IsHand(endId);
        int middle = arm ? FindAncestor(rig, end, "j_ude_b_") : rig->ParentIndices[end];
        int upper = arm ? FindAncestor(rig, middle, "j_ude_a_") : end;
        if (!arm)
        {
            for (int i = 0; i < depth; i++)
            {
                if ((uint)upper >= (uint)rig->Bones.Length) return null;
                upper = rig->ParentIndices[upper];
            }
        }
        if (!TryReadJoint(rig, model, endId, upper, out var first) ||
            !TryReadJoint(rig, model, endId, middle, out var second) ||
            !TryReadJoint(rig, model, endId, end, out var target)) return null;

        int bodyIndex = FindAncestor(rig, upper, arm ? "j_sako_" : "n_hara");
        if (!arm && bodyIndex < 0) bodyIndex = FindAncestor(rig, upper, "j_kosi");
        ActorBoneIkJoint? bodyJoint = TryReadJoint(rig, model, endId, bodyIndex, out var body) ? body : null;
        return new(first, second, target, inverse, bodyJoint);
    }

    private static int FindAncestor(hkaSkeleton* rig, int index, string prefix)
    {
        for (int depth = 0; depth < 8 && (uint)index < (uint)rig->Bones.Length; depth++)
        {
            index = rig->ParentIndices[index];
            if ((uint)index < (uint)rig->Bones.Length &&
                rig->Bones[index].Name.String?.StartsWith(prefix, StringComparison.Ordinal) == true) return index;
        }
        return -1;
    }

    private static bool TryReadJoint(hkaSkeleton* rig, hkQsTransformf* model, ActorBoneId end, int index, out ActorBoneIkJoint joint)
    {
        joint = default;
        if ((uint)index >= (uint)rig->Bones.Length) return false;
        int parent = rig->ParentIndices[index];
        if ((uint)parent >= (uint)rig->Bones.Length) return false;

        string? name = rig->Bones[index].Name.String;
        if (string.IsNullOrWhiteSpace(name)) return false;
        var value = Read(model + index);
        var parentRotation = Read(model + parent).Rotation!.Value;
        var rotation = value.Rotation!.Value;
        if (!float.IsFinite(parentRotation.LengthSquared() + rotation.LengthSquared()) ||
            parentRotation.LengthSquared() < 1e-8f || rotation.LengthSquared() < 1e-8f) return false;
        joint = new(end with { Name = name }, value.Position!.Value,
            Quaternion.Normalize(rotation), Quaternion.Normalize(parentRotation));
        return true;
    }

    private static bool TryBoneMatrix(ActorBoneAdjustment transform, out Matrix4x4 matrix)
    {
        matrix = default;
        var scale = transform.Scale!.Value;
        var rotation = transform.Rotation!.Value;
        var position = transform.Position!.Value;
        float length = rotation.LengthSquared();
        if (!float.IsFinite(length) || length < 1e-8f ||
            !float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || !float.IsFinite(scale.Z) ||
            scale.LengthSquared() < 1e-8f ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)) return false;
        matrix = Matrix4x4.CreateScale(scale) *
            Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) *
            Matrix4x4.CreateTranslation(position);
        return true;
    }
}
