#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class BrioActorBoneDriver
{
    private readonly Dictionary<(ushort, DrawDataContainer.WeaponSlot), WeaponPose> weaponPoses = new();

    private sealed record WeaponPose(ActorBinding Actor, uint Territory, nint ActorAddress, nint Owner, nint Draw, nint Skeleton,
        nint Socket, int Partial, uint Bone, ActorBoneAdjustment Before, ActorBoneAdjustment Last);

    private void FollowPoseWeapons(uint territory)
    {
        if (current.Count == 0 && weaponPoses.Count == 0) return;
        var used = new HashSet<(ushort, DrawDataContainer.WeaponSlot)>();
        foreach (var edits in current.Values.GroupBy(edit => edit.Actor.ObjectIndex))
        {
            var binding = edits.First().Actor;
            if (Resolve(binding) is not { } actor) continue;
            var owner = GetSkeleton(actor);
            if (owner == null) continue;
            FollowPoseWeapon(actor, owner, edits, binding, DrawDataContainer.WeaponSlot.MainHand, territory, used);
            FollowPoseWeapon(actor, owner, edits, binding, DrawDataContainer.WeaponSlot.OffHand, territory, used);
        }

        foreach (var (key, previous) in weaponPoses.ToArray())
        {
            if (used.Contains(key)) continue;
            weaponPoses.Remove(key);
            if (previous.Territory != territory || Resolve(previous.Actor) is not { } actor ||
                actor.Address != previous.ActorAddress) continue;
            var owner = GetSkeleton(actor);
            if ((nint)owner != previous.Owner) continue;
            var draw = GetHeldWeapon(actor, key.Item2);
            if (draw == null || (nint)draw != previous.Draw || (nint)draw->Skeleton != previous.Skeleton) continue;
            var socket = GetPoseWeaponSocket(draw, owner);
            if (socket == null || (nint)socket != previous.Socket ||
                socket->BoneIndexMask.PartialSkeletonIdx != previous.Partial ||
                socket->BoneIndexMask.BoneIdx != previous.Bone) continue;
            var live = ReadWeaponPose(draw->Skeleton);
            WriteWeaponPose(draw->Skeleton, RestoreChannels(live, previous.Before, previous.Last, default));
        }
    }

    private void FollowPoseWeapon(ICharacter actor, Skeleton* owner, IEnumerable<Applied> edits, ActorBinding binding,
        DrawDataContainer.WeaponSlot slot, uint territory, HashSet<(ushort, DrawDataContainer.WeaponSlot)> used)
    {
        var draw = GetHeldWeapon(actor, slot);
        if (slot == DrawDataContainer.WeaponSlot.OffHand && draw == GetHeldWeapon(actor, DrawDataContainer.WeaponSlot.MainHand))
            return;
        var socket = GetPoseWeaponSocket(draw, owner);
        if (socket == null) return;
        int partial = socket->BoneIndexMask.PartialSkeletonIdx;
        uint bone = socket->BoneIndexMask.BoneIdx;
        var pose = FindPose(owner, partial);
        if (pose == null || bone >= pose->Skeleton->Bones.Length) return;
        var edited = edits.Where(edit => edit.Pose == (nint)pose).Select(edit => edit.Index).ToHashSet();
        if (!DependsOnEditedJoint(pose->Skeleton, (int)bone, edited)) return;
        var model = pose->GetSyncedPoseModelSpace();
        var world = owner->Transform;
        var child = Read(&socket->ChildTransform);
        if (model == null || model->Data == null || bone >= model->Length ||
            !TryBuildWeaponPose(child, Read(model->Data + bone), new(world.Position, world.Rotation, world.Scale), out var value))
            return;

        var key = (binding.ObjectIndex, slot);
        var live = ReadWeaponPose(draw->Skeleton);
        var baseline = weaponPoses.TryGetValue(key, out var previous) && previous.Territory == territory &&
            previous.ActorAddress == actor.Address && previous.Draw == (nint)draw &&
            previous.Skeleton == (nint)draw->Skeleton && previous.Owner == (nint)owner &&
            previous.Socket == (nint)socket && previous.Partial == partial && previous.Bone == bone &&
            ActorResolver.SameLifetime(previous.Actor, actor)
            ? RecoverBaseline(live, previous.Before, previous.Last) : live;
        WriteWeaponPose(draw->Skeleton, value);
        weaponPoses[key] = new(binding, territory, actor.Address, (nint)owner, (nint)draw, (nint)draw->Skeleton,
            (nint)socket, partial, bone, baseline, value);
        used.Add(key);
    }

    private static Attach.Attachment* GetPoseWeaponSocket(CharacterBase* draw, Skeleton* owner)
    {
        if (draw == null || draw->Skeleton == null || draw->Skeleton == owner) return null;
        ref var attach = ref draw->Attach;
        // Type 4 attaches a weapon to the hand, back or belt selected by the client.
        return attach.ExecuteType == 4 && attach.OwnerSkeleton == owner &&
            attach.TargetSkeleton == draw->Skeleton && attach.AttachmentCount == 1
            ? attach.SkeletonBoneAttachments : null;
    }

    private static CharacterBase* GetHeldWeapon(ICharacter actor, DrawDataContainer.WeaponSlot slot) =>
        (CharacterBase*)((Character*)actor.Address)->DrawData.Weapon(slot).DrawData.DrawObject;

    internal static bool TryBuildWeaponPose(ActorBoneAdjustment offset, ActorBoneAdjustment anchor, ActorBoneAdjustment owner,
        out ActorBoneAdjustment value)
    {
        value = default;
        if (!TryBoneMatrix(offset, out _) || !TryBoneMatrix(anchor, out var socketToModel) ||
            !TryBoneMatrix(owner, out var modelToWorld)) return false;
        var position = Vector3.Transform(offset.Position!.Value, socketToModel * modelToWorld);
        var rotation = Quaternion.Normalize(owner.Rotation!.Value * anchor.Rotation!.Value * offset.Rotation!.Value);
        if (!ActorFullBodyIk.IsFinite(position) || !float.IsFinite(rotation.LengthSquared())) return false;
        value = new(position, rotation, null);
        return true;
    }

    private static ActorBoneAdjustment ReadWeaponPose(Skeleton* skeleton) =>
        new(skeleton->Transform.Position, skeleton->Transform.Rotation, null);

    private static void WriteWeaponPose(Skeleton* skeleton, ActorBoneAdjustment value)
    {
        if (value.Position is { } position) skeleton->Transform.Position = position;
        if (value.Rotation is { } rotation) skeleton->Transform.Rotation = rotation;
    }
}
