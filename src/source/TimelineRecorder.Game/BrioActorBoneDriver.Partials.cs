#nullable enable
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation.Rig;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class BrioActorBoneDriver
{
    private void FollowConnectedPartials(uint territory)
    {
        if (current.Count == 0) return;
        var editedBodies = current.Where(static item => item.Key.Item2.Partial == 0)
            .GroupBy(static item => item.Key.Item1).ToArray();
        foreach (var entries in editedBodies)
        {
            var binding = entries.First().Value.Actor;
            if (Resolve(binding) is not { } actor) continue;
            var skeleton = GetSkeleton(actor);
            if (skeleton == null || skeleton->PartialSkeletonCount < 2) continue;
            var body = FindPose(skeleton, 0);
            if (body == null) continue;
            var sampled = body->GetSyncedPoseModelSpace();
            if (sampled == null || sampled->Data == null || sampled->Length != body->Skeleton->Bones.Length) continue;

            var editedJoints = entries.Where(item => item.Value.Pose == (nint)body)
                .Select(static item => item.Value.Index).ToHashSet();
            if (editedJoints.Count == 0) continue;
            for (int partial = 1; partial < skeleton->PartialSkeletonCount; partial++)
            {
                var pose = FindPose(skeleton, partial);
                if (pose == null || pose == body) continue;
                var rig = pose->Skeleton;
                var links = &skeleton->PartialSkeletons[partial];
                int rootCount = 0;
                for (int i = 0; i < rig->Bones.Length; i++)
                    if (rig->ParentIndices[i] < 0) rootCount++;

                // As in Brio's ReparentPartials, a single-root part uses the stored
                // connection indices, and a multi-root part uses exact shared names.
                for (int root = 0; root < rig->Bones.Length; root++)
                {
                    if (rig->ParentIndices[root] >= 0) continue;
                    string? name = rig->Bones[root].Name.String;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    int anchor = ConnectedBodyJoint(body->Skeleton, links, rootCount, root, name);
                    if (!DependsOnEditedJoint(body->Skeleton, anchor, editedJoints)) continue;

                    var id = new ActorBoneId(name, partial, ActorBoneSlot.Character);
                    var value = Read(sampled->Data + anchor);
                    if (TryNormalizeAttachedTransform(value, out var next))
                        ApplyPoseEdit((entries.Key, id), binding, actor, skeleton, pose, root, next, territory, linked: true);
                }
            }
        }
    }

    private static int ConnectedBodyJoint(hkaSkeleton* body, PartialSkeleton* links, int rootCount, int root, string name)
    {
        if (rootCount == 1)
            return root == links->ConnectedBoneIndex ? links->ConnectedParentBoneIndex : -1;
        int match = -1;
        for (int i = 0; i < body->Bones.Length; i++)
        {
            if (body->Bones[i].Name.String != name) continue;
            if (match >= 0) return -1;
            match = i;
        }
        return match;
    }

    private static bool DependsOnEditedJoint(hkaSkeleton* body, int index, HashSet<int> edited)
    {
        for (int depth = 0; depth < body->Bones.Length && (uint)index < (uint)body->Bones.Length; depth++)
        {
            if (edited.Contains(index)) return true;
            index = body->ParentIndices[index];
        }
        return false;
    }

    private static bool TryNormalizeAttachedTransform(ActorBoneAdjustment value, out ActorBoneAdjustment normalized)
    {
        normalized = default;
        if (!TryBoneMatrix(value, out _)) return false;
        normalized = value.Normalize();
        return true;
    }
}
