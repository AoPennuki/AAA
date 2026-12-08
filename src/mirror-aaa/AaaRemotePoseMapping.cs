#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

// Each receiver only retains references observed on its own carrier with the publisher's exact rig.
internal sealed class AaaRemotePoseMapping
{
    private static readonly IReadOnlyDictionary<ActorBoneId, ActorBoneAdjustment> NoBones =
        new Dictionary<ActorBoneId, ActorBoneAdjustment>();
    private static readonly IReadOnlyDictionary<ActorBoneId, Vector3> NoIk = new Dictionary<ActorBoneId, Vector3>();
    private readonly Dictionary<ActorBoneId, RemoteBoneRest> source = new();
    private readonly Dictionary<ActorBoneId, RemoteBoneRest?> destination = new();
    internal bool HasSource => source.Count != 0;
    internal static AaaMappedFrame WithoutPose(AaaMappedFrame frame) =>
        frame with { Bones = NoBones, IkTargets = NoIk, RigMatches = false };

    internal void Reset()
    {
        source.Clear();
        destination.Clear();
    }

    internal void ResetDestination() => destination.Clear();

    internal void ObserveSource(AaaMappedFrame frame, Func<ActorBoneId, RemoteBoneRest?> read)
    {
        foreach (var bone in frame.Bones.Keys.Union(frame.IkTargets.Keys))
            if (!source.ContainsKey(bone) && read(bone) is { } observed && observed.Bone == bone)
                source.Add(bone, observed);
    }

    internal AaaMappedFrame Apply(AaaMappedFrame frame, Func<ActorBoneId, RemoteBoneRest?> read)
    {
        var bones = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
        var ambiguousBones = new HashSet<ActorBoneId>();
        foreach (var (bone, value) in frame.Bones)
        {
            if (!TryPair(bone, read, out var from, out var to)) continue;
            if (ambiguousBones.Contains(to.Bone)) continue;
            if (bones.ContainsKey(to.Bone))
            {
                ambiguousBones.Add(to.Bone);
                bones.Remove(to.Bone);
                continue;
            }
            var absolute = frame.BoneOffsets
                ? BrioActorBoneDriver.ApplyRelativePose(from.Local, value, ActorBoneAdjustment.Identity)
                : value;
            var remapped = ActorBoneRetarget.Apply(absolute, from.Local, to.Local);
            if (frame.BoneOffsets)
                remapped = BrioActorBoneDriver.ApplyRelativePose(ActorBoneAdjustment.Identity, remapped, to.Local);
            if (!remapped.IsEmpty) bones.Add(to.Bone, remapped);
        }

        var targets = new Dictionary<ActorBoneId, Vector3>();
        foreach (var (bone, position) in frame.IkTargets)
        {
            if (bone.Partial != 0 || !TryPair(bone, read, out var from, out var to) || to.Bone.Partial != 0 ||
                from.Model.Position is not { } sourcePoint || to.Model.Position is not { } targetPoint ||
                from.Model.Rotation is not { } sourceRotation || to.Model.Rotation is not { } targetRotation) continue;
            // Positions on the wire are in actor model space, rather than relative to the bone's parent.
            float ratio = from.Reach > .0001f && to.Reach > .0001f ? to.Reach / from.Reach : 1f;
            var remapped = targetPoint + Vector3.Transform((position - sourcePoint) * ratio,
                targetRotation * Quaternion.Inverse(sourceRotation));
            if (ActorFullBodyIk.IsFinite(remapped)) targets.Add(to.Bone, remapped);
        }

        return frame with { Bones = bones, IkTargets = targets, RigMatches = bones.Count != 0 || targets.Count != 0 };
    }

    private bool TryPair(ActorBoneId bone, Func<ActorBoneId, RemoteBoneRest?> read,
        out RemoteBoneRest from, out RemoteBoneRest to)
    {
        from = to = null!;
        if (!source.TryGetValue(bone, out var verified)) return false;
        if (!destination.TryGetValue(bone, out var current))
        {
            current = read(bone);
            // A partial can become ready after its parent model. Only cache successful reads.
            if (current != null) destination.Add(bone, current);
        }
        if (current == null || current.Bone.Slot != bone.Slot || current.Bone.Name != bone.Name ||
            !current.Ancestry.SequenceEqual(verified.Ancestry, StringComparer.Ordinal)) return false;
        from = verified;
        to = current;
        return true;
    }
}
