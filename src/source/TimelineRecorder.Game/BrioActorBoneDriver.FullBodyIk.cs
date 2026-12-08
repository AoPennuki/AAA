#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class BrioActorBoneDriver
{
    public bool TryReadBodyIkTransform(ActorBinding binding, BodyIkRig rig, out Matrix4x4 modelToWorld)
    {
        lock (gate)
        {
            modelToWorld = default;
            if (!InScene || Resolve(binding) is not { } actor) return false;
            var skeleton = GetSkeleton(actor);
            var pose = FindPose(skeleton, 0);
            if (pose == null || ObserveRig(binding, 0, actor.Address, skeleton, pose) != rig.Identity ||
                rig.NativeLayout is { } layout && !BodySceneMatches(layout)) return false;
            var world = skeleton->Transform;
            return TryBoneMatrix(new(world.Position, world.Rotation, world.Scale), out modelToWorld);
        }
    }

    public BodyIkRig? ReadBodyIkRig(ActorBinding binding) => ReadBodyIkRig(binding, unmodified: false);
    public BodyIkRig? ReadBodyIkBaseRig(ActorBinding binding) => ReadBodyIkRig(binding, unmodified: true);
    public BodyIkRig? ReadPositionIkRig(ActorBinding binding, IReadOnlyCollection<ActorBoneId> endpoints) =>
        ReadBodyIkRig(binding, unmodified: true, endpoints);

    private BodyIkRig? ReadBodyIkRig(ActorBinding binding, bool unmodified, IReadOnlyCollection<ActorBoneId>? endpoints = null)
    {
        lock (gate)
        {
            if (!(endpoints == null ? InScene : CanReadPose(binding)) || Resolve(binding) is not { } actor) return null;
            var skeleton = GetSkeleton(actor);
            var pose = FindPose(skeleton, 0);
            if (pose == null) return null;
            var world = skeleton->Transform;
            if (!TryBoneMatrix(new(world.Position, world.Rotation, world.Scale), out var modelToWorld)) return null;
            var local = pose->GetSyncedPoseLocalSpace();
            var native = pose->Skeleton;
            if (local == null || local->Data == null || local->Length != native->Bones.Length) return null;
            var identity = ObserveRig(binding, 0, actor.Address, skeleton, pose);

            var endPoints = new Dictionary<BodyEffector, int>();
            for (int i = 0; i < native->Bones.Length; i++)
            {
                string? name = native->Bones[i].Name.String;
                if (name == null) continue;
                var bone = new ActorBoneId(name, 0, ActorBoneSlot.Character);
                if (ActorFullBodyIk.TryEffector(bone, out var effector) &&
                    (!name.StartsWith("j_hand_", StringComparison.Ordinal) || !endPoints.ContainsKey(effector)))
                    endPoints[effector] = i;
                if (endpoints?.Contains(bone) == true) endPoints[new BodyEffector(name)] = i;
            }
            if (endPoints.Count == 0) return null;

            var indices = new HashSet<int>();
            foreach (int end in endPoints.Values)
            {
                for (int i = end; i >= 0;)
                {
                    if ((uint)i >= (uint)native->Bones.Length) return null;
                    if (!indices.Add(i)) break;
                    int parent = native->ParentIndices[i];
                    if (parent >= i) return null;
                    i = parent;
                }
            }
            int bodyRoot = FindPelvisTranslationJoint(endPoints, native);
            var ordered = indices.Order().ToArray();
            var dense = ordered.Select((nativeIndex, i) => (nativeIndex, i)).ToDictionary(item => item.nativeIndex, item => item.i);
            var joints = new BodyIkJoint[ordered.Length];
            for (int i = 0; i < ordered.Length; i++)
            {
                int index = ordered[i], parent = native->ParentIndices[index];
                string? name = native->Bones[index].Name.String;
                if (string.IsNullOrWhiteSpace(name)) return null;
                var bone = new ActorBoneId(name, 0, ActorBoneSlot.Character);
                var value = Read(local->Data + index);
                if (unmodified) value = UnmodifiedLocal(binding, bone, actor, pose, value, identity);
                if (!TryBoneMatrix(value, out _)) return null;
                Vector3 scale = value.Scale!.Value;
                if (Math.Abs(scale.X) < .0001f || Math.Abs(scale.Y) < .0001f || Math.Abs(scale.Z) < .0001f) return null;
                joints[i] = new(bone, parent < 0 ? -1 : dense[parent],
                    value.Position!.Value, Quaternion.Normalize(value.Rotation!.Value), scale,
                    parent < 0 && name != "n_root" ? 0 : BodyJointLimit(name),
                    TryReadRestPose(pose, index, out var rest) ? rest.Rotation : null);
            }
            return new(joints, endPoints.ToDictionary(x => x.Key, x => dense[x.Value]),
                dense.GetValueOrDefault(bodyRoot, -1), modelToWorld)
            {
                NativeSkeleton = (nint)skeleton,
                NativeRig = (nint)native,
                NativeLayout = new(actor.Address, (nint)pose, client.TerritoryType, client.IsGPosing,
                    (nint)native->Bones.Data, (nint)native->ParentIndices.Data, native->Bones.Length, ordered) { Identity = identity },
            };
        }
    }

    private bool BodySceneMatches(BodyIkNativeLayout layout) =>
        layout.Territory == client.TerritoryType && layout.InGPose == client.IsGPosing;

    private static int FindPelvisTranslationJoint(Dictionary<BodyEffector, int> endpoints,
        hkaSkeleton* skeleton)
    {
        if (!endpoints.TryGetValue(new("n_hara"), out int pelvis) &&
            !endpoints.TryGetValue(new("j_kosi"), out pelvis)) return -1;
        for (int candidate = pelvis; candidate >= 0; candidate = skeleton->ParentIndices[candidate])
        {
            bool coversBody = true;
            foreach (var (effector, bone) in endpoints)
            {
                if (!effector.IsPelvis && !effector.IsLimb &&
                    effector.BoneName is not ("j_kao" or "j_kubi") &&
                    !effector.BoneName.StartsWith("j_sebo_", StringComparison.Ordinal)) continue;
                int joint = bone;
                while (joint >= 0 && joint != candidate) joint = skeleton->ParentIndices[joint];
                if (joint < 0)
                {
                    coversBody = false;
                    break;
                }
            }
            if (coversBody) return candidate;
        }
        return -1;
    }

    private static float BodyJointLimit(string name)
    {
        if (name == "n_root") return MathF.PI;
        if (name is "n_hara" or "j_kosi" || name.StartsWith("j_sebo_", StringComparison.Ordinal)) return .5f;
        if (name.StartsWith("j_sako_", StringComparison.Ordinal)) return .65f;
        if (name is "j_kubi" or "j_kao" || name.StartsWith("j_asi_d_", StringComparison.Ordinal)) return .85f;
        if (name.StartsWith("j_ude_", StringComparison.Ordinal) ||
            name.StartsWith("j_asi_a_", StringComparison.Ordinal) ||
            name.StartsWith("j_asi_c_", StringComparison.Ordinal)) return 2.4f;
        return 0;
    }
}
