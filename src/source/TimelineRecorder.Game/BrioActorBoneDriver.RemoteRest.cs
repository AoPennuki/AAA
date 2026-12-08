#nullable enable
using System.Collections.Generic;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed record RemoteBoneRest(ActorBoneId Bone, ActorBoneAdjustment Local, ActorBoneAdjustment Model,
    string[] Ancestry, float Reach);

internal sealed unsafe partial class BrioActorBoneDriver
{
    public RemoteBoneRest? ReadRemoteBoneRest(ActorBinding binding, ActorBoneId requested)
    {
        lock (gate)
        {
            if (CanReadRemoteCarrier?.Invoke(binding) != true || Resolve(binding) is not { } actor ||
                !TryReadRest(binding, requested, out var bone, out var local) ||
                !LocateReadBone(binding, actor, bone, out var pose, out int index)) return null;

            var ancestry = new List<string>();
            var reference = new List<ActorBoneAdjustment>();
            var skeleton = pose->Skeleton;
            for (int joint = index; joint >= 0;)
            {
                var name = skeleton->Bones[joint].Name.String;
                if (string.IsNullOrEmpty(name) || !TryReadRestPose(pose, joint, out var rest) ||
                    !rest.Position.HasValue || !rest.Rotation.HasValue || !rest.Scale.HasValue) return null;
                ancestry.Add(name);
                reference.Add(rest);
                int parent = skeleton->ParentIndices[joint];
                if (parent < -1 || parent >= joint) return null;
                joint = parent;
            }

            // Same model-space composition used by the AAA IK solver.
            var position = Vector3.Zero;
            var rotation = Quaternion.Identity;
            var scale = Vector3.One;
            float reach = 0;
            for (int joint = reference.Count - 1; joint >= 0; joint--)
            {
                var rest = reference[joint];
                var offset = Vector3.Transform(rest.Position!.Value * scale, rotation);
                position += offset;
                rotation = Quaternion.Normalize(rotation * rest.Rotation!.Value);
                scale *= rest.Scale!.Value;
                if (joint != reference.Count - 1) reach += offset.Length();
            }
            if (!ActorRootKeyframe.IsFinitePosition(position) || !ActorFullBodyIk.IsFinite(scale) ||
                !float.IsFinite(reach) || !float.IsFinite(rotation.LengthSquared())) return null;
            return new(bone, local, new(position, rotation, scale), ancestry.ToArray(), reach);
        }
    }
}
