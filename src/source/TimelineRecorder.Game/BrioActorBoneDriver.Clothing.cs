#nullable enable
using System;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class BrioActorBoneDriver
{
    private void FollowPoseClothing(uint territory)
    {
        var thighs = current.Where(static pair => pair.Key.Item2 is
            { Partial: 0, Slot: ActorBoneSlot.Character, Name: "j_asi_a_l" or "j_asi_a_r" } &&
            pair.Value.Last.Rotation.HasValue).ToArray();
        foreach (var (key, thigh) in thighs)
        {
            if (Resolve(thigh.Actor) is not { } actor || actor.Address != thigh.Address) continue;
            var skeleton = GetSkeleton(actor);
            var pose = FindPose(skeleton, 0);
            if ((nint)pose != thigh.Pose || pose == null || (nint)pose->Skeleton != thigh.Rig) continue;
            var rig = pose->Skeleton;
            int hip = rig->ParentIndices[thigh.Index];
            if ((uint)hip >= (uint)rig->Bones.Length || rig->Bones[hip].Name.String != "j_kosi" ||
                !TryReadRestPose(pose, thigh.Index, out var thighRest)) continue;

            char side = key.Item2.Name[^1];
            int lower = FindSkirtRelative(rig, thigh.Index, $"j_asi_b_{side}", $"j_asi_c_{side}");
            if (lower < 0 || !TryReadRestPose(pose, lower, out var lowerRest)) continue;
            var thighAxis = lowerRest.Position!.Value;
            if (thighAxis.LengthSquared() < .000001f) continue;
            thighAxis = Vector3.Normalize(thighAxis);
            var down = Vector3.Transform(thighAxis, thighRest.Rotation!.Value);
            var before = Vector3.Transform(thighAxis, thigh.Before.Rotation!.Value);
            var after = Vector3.Transform(thighAxis, thigh.Last.Rotation!.Value);
            var motion = after - before;
            motion -= Vector3.Dot(motion, down) * down;
            if (motion.LengthSquared() < .000001f) continue;
            motion = Vector3.Normalize(motion);
            float thighSwing = MathF.Acos(Math.Clamp(Vector3.Dot(before, after), -1f, 1f));
            if (thighSwing < .006f) continue;

            foreach (char panel in "fbs")
            {
                var bone = new ActorBoneId($"j_sk_{panel}_a_{side}", 0, ActorBoneSlot.Character);
                var panelKey = (key.Item1, bone);
                if (current.ContainsKey(panelKey)) continue;
                int index = FindSkirtRelative(rig, hip, bone.Name);
                if (index < 0 || !TryReadRestPose(pose, index, out var panelRest)) continue;

                // These roots share the hip frame. Their bind positions identify
                // which panel the thigh is approaching, even on a different race.
                var outward = panelRest.Position!.Value - thighRest.Position!.Value;
                outward -= Vector3.Dot(outward, down) * down;
                if (outward.LengthSquared() < .000001f) continue;
                outward = Vector3.Normalize(outward);
                float lift = Math.Min(1.65f, thighSwing * Vector3.Dot(motion, outward));
                if (lift < .006f) continue;

                var locals = pose->GetSyncedPoseLocalSpace();
                if (locals == null || locals->Data == null || index >= locals->Length) continue;
                var live = Read(locals->Data + index);
                if (previous.TryGetValue(panelKey, out var old) && old.Territory == territory &&
                    old.Identity == thigh.Identity && HasAppliedStorage(pose, old) &&
                    ActorResolver.SameLifetime(old.Actor, actor))
                    live = RecoverBaseline(live, old.Before, old.Last);
                var axis = Vector3.Normalize(Vector3.Cross(down, outward));
                var rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, lift) * live.Rotation!.Value);
                if (!float.IsFinite(rotation.LengthSquared())) continue;
                ApplyPoseEdit(panelKey, thigh.Actor, actor, skeleton, pose, index, new(null, rotation, null), territory, linked: true);
            }
        }
    }

    private static int FindSkirtRelative(hkaSkeleton* rig, int parent, string joint, string? alternate = null)
    {
        for (int i = parent + 1; i < rig->Bones.Length; i++)
        {
            if (rig->ParentIndices[i] != parent) continue;
            string? name = rig->Bones[i].Name.String;
            if (name == joint || (alternate != null && name == alternate)) return i;
        }
        return -1;
    }
}
