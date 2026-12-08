#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    // Simulant 04e74fe, EntitySpawner.FailedCreations.cs (GPL-3.0-only).
    // Use the in-process framework and SDK tables instead of an external process handle.
    private sealed record Allocation(long World, uint Territory, nint Layout, nint Manager, nint Table,
        ushort LocalIndex, ushort Slot, nint Address);
    private sealed record PendingCleanup(Allocation Allocation, LocalRoomEntityRegistry.Observation? Identity, bool LocalOnly);
    private enum AllocationState { Missing, Pending, Different, Present }
    private readonly List<PendingCleanup> failedAllocations = [];
    private long worldEpoch = 1;
    private long nextCleanup;

    internal void InvalidateScene()
    {
        ++worldEpoch;
        foreach (var entry in owned.Values)
        {
            if (entry.RemotePresentation) ReleaseRemoteEffects?.Invoke(entry.Binding);
            retired.Add(entry.Lease.Generation);
        }
        owned.Clear();
        remoteNameplateViews.Clear();
        failedAllocations.Clear();
        registry.Reset();
        targetRecovery.Reset();
        TargetPlacement = null;
    }

    private AllocationState ReadAllocation(Allocation allocation, out LocalRoomEntityRegistry.Observation identity,
        bool requireGlobalRegistration = true)
    {
        identity = default;
        if (!InScene) return AllocationState.Pending;
        if (allocation.World != worldEpoch || allocation.Territory != client.TerritoryType || allocation.Layout != Scene() ||
            allocation.Manager != (nint)ClientObjectManager.Instance() || allocation.Table != (nint)GameObjectManager.Instance())
            return AllocationState.Different;

        var manager = (ClientObjectManager*)allocation.Manager;
        var slots = ((GameObjectManager*)allocation.Table)->Objects.IndexSorted;
        if (allocation.LocalIndex >= manager->BattleCharas.Length || allocation.Slot >= slots.Length)
            return AllocationState.Different;
        var local = (GameObject*)manager->GetObjectByIndex(allocation.LocalIndex);
        GameObject* indexed = slots[allocation.Slot];
        if (local == null && indexed == null) return AllocationState.Missing;
        if (allocation.Address == 0) return AllocationState.Pending;
        if ((local != null && (nint)local != allocation.Address) || (indexed != null && (nint)indexed != allocation.Address) ||
            objects.LocalPlayer?.Address == allocation.Address) return AllocationState.Different;
        if (local == null || (requireGlobalRegistration && indexed == null)) return AllocationState.Pending;
        if (local->ObjectIndex != allocation.Slot) return AllocationState.Different;
        var vtable = local->VirtualTable;
        if (vtable == null || vtable->GetGameObjectId == null) return AllocationState.Pending;
        identity = new(allocation.Address, local->GetGameObjectId().Id, local->EntityId, local->BaseId, (byte)local->ObjectKind);
        return AllocationState.Present;
    }

    private void QueueFailedAllocation(Allocation allocation, LocalRoomEntityRegistry.Observation? known = null, bool localOnly = false)
    {
        var state = ReadAllocation(allocation, out var observation, requireGlobalRegistration: false);
        if (state is AllocationState.Different or AllocationState.Missing) return;
        // Snapshot ownership in the creation/deletion call. A retry cannot claim
        // a newly observed occupant when ownership was never established.
        var item = new PendingCleanup(allocation, known ?? (state == AllocationState.Present ? observation : null), localOnly);
        failedAllocations.Add(item);
        if (TryReclaim(item)) failedAllocations.Remove(item);
    }

    private void RetryCleanup()
    {
        if (failedAllocations.Count == 0 || Environment.TickCount64 < nextCleanup) return;
        nextCleanup = Environment.TickCount64 + 500;
        failedAllocations.RemoveAll(TryReclaim);
    }

    // Deletion can leave an actor registered after its playback lease is retired.
    private bool MatchesPendingInteractionAllocation(PendingCleanup pending, LocalRoomEntityRegistry.Observation identity) =>
        ReadAllocation(pending.Allocation, out var current, requireGlobalRegistration: false) ==
            AllocationState.Present && current == identity;

    private bool TryReclaim(PendingCleanup pending)
    {
        var state = ReadAllocation(pending.Allocation, out var current, requireGlobalRegistration: !pending.LocalOnly);
        if (state is AllocationState.Missing or AllocationState.Different) return true;
        if (state != AllocationState.Present || pending.Identity == null) return false;
        if (current != pending.Identity.Value) return true;
        try
        {
            var allocation = pending.Allocation;
            // CGF NativeTargetRecovery checks live slots before retiring the actor.
            var address = allocation.Address;
            targetRecovery.BeforeDelete(target => target.Address == address);
            state = ReadAllocation(allocation, out var verified, requireGlobalRegistration: !pending.LocalOnly);
            if (state is AllocationState.Missing or AllocationState.Different) return true;
            if (state != AllocationState.Present) return false;
            if (verified != current) return true;
            ((ClientObjectManager*)allocation.Manager)->DeleteObjectByIndex(allocation.LocalIndex, 0);
            return ReadAllocation(allocation, out var after, requireGlobalRegistration: !pending.LocalOnly) switch
            {
                AllocationState.Missing or AllocationState.Different => true,
                AllocationState.Present => after != current,
                _ => false
            };
        }
        catch (Exception ex)
        {
            log.Warning(ex, "AAA could not reclaim a local actor. The original allocation remains tracked.");
            return false;
        }
    }

    // Simulant 04e74fe PlayerAppearanceSnapshot.Native.cs. Store authenticated
    // local reads in managed values. World identifiers remain local diagnostics.
    internal sealed record PlayerState(string Name, byte Job, byte Level, byte SubKind, ushort HomeWorld, ushort CurrentWorld);

    internal PlayerState? ReadPlayerState(ActorBinding binding)
    {
        if (!InScene || NativeRoomObjectIdentity.ResolveSlot(objects, binding) is not { } live) return null;
        var player = (Character*)live.Address;
        var obj = &player->GameObject;
        if (obj->ObjectKind != ObjectKind.Pc || !NativeRoomObjectIdentity.TryReadRegistered(obj, out var before)) return null;
        ReadOnlySpan<byte> name = obj->Name;
        int terminator = name.IndexOf((byte)0);
        if (terminator >= 0) name = name[..terminator];
        PlayerState result;
        try
        {
            result = new(new UTF8Encoding(false, true).GetString(name), player->CharacterData.ClassJob,
                player->CharacterData.Level, obj->SubKind, player->HomeWorld, player->CurrentWorld);
        }
        catch (DecoderFallbackException) { return null; }
        return NativeRoomObjectIdentity.ResolveSlot(objects, binding)?.Address == live.Address &&
            NativeRoomObjectIdentity.TryReadRegistered(obj, out var after) && before.Id == after.Id ? result : null;
    }

    private string ReadNativeRegistration(GameObject* actor, string name, float displacement)
    {
        var table = CharacterManager.Addresses.Instance.Value == 0 ? null : CharacterManager.Instance();
        bool networkTable = false;
        if (table != null)
            foreach (var item in table->BattleCharas)
                if ((nint)item.Value == (nint)actor) { networkTable = true; break; }

        var control = TargetSystem.Addresses.Instance.Value == 0 ? null : TargetSystem.Instance();
        var ui = UIModule.Instance();
        var worldUi = ui != null && ui->VirtualTable != null && ui->VirtualTable->GetUI3DModule != null
            ? ui->GetUI3DModule() : null;
        bool characterUi = false;
        int plateIndex = -1;
        System.Numerics.Vector3? candidatePosition = null;
        if (worldUi != null)
        {
            var characters = worldUi->CharacterObjectInfoPointers;
            for (int i = 0; i < Math.Clamp(worldUi->CharacterObjectInfoCount, 0, characters.Length); i++)
                if (characters[i].Value is var info && info != null && info->GameObject == actor) { characterUi = true; break; }
            var nameplates = worldUi->NamePlateObjectInfoPointers;
            for (int i = 0; i < Math.Clamp(worldUi->NamePlateObjectInfoCount, 0, nameplates.Length); i++)
                if (nameplates[i].Value is var info && info != null && info->GameObject == actor)
                {
                    plateIndex = info->NamePlateIndex;
                    candidatePosition = info->NamePlatePos;
                    break;
                }
        }
        bool addonVisible = false;
        float? addonScale = null;
        if (plateIndex >= 0 && plateIndex < AddonNamePlate.NumNamePlateObjects &&
            plateIndex < worldUi->NamePlateObjectIds.Length &&
            NativeRoomObjectIdentity.TryReadRegistered(actor, out var id) && worldUi->NamePlateObjectIds[plateIndex].Id == id.Id &&
            AtkUnitManager.MemberFunctionPointers.GetAddonByName != null)
        {
            var units = RaptureAtkUnitManager.Instance();
            var addon = units == null ? null : (AddonNamePlate*)units->GetAddonByName("NamePlate");
            if (addon != null && addon->NamePlateObjectArray != null)
            {
                var plate = &addon->NamePlateObjectArray[plateIndex];
                addonVisible = plate->RootComponentNode != null && plate->IsVisible;
                if (addonVisible) addonScale = plate->RootComponentNode->ScaleX;
            }
        }
        string plateDetails = "";
        if (actor->DrawObject != null && actor->DrawObject->LoadState == 3 &&
            GameObject.MemberFunctionPointers.GetNamePlateWorldPosition != null &&
            GameObject.MemberFunctionPointers.GetNamePlateColors != null)
        {
            FFXIVClientStructs.FFXIV.Common.Math.Vector3 anchor = default;
            if (actor->GetNamePlateWorldPosition(&anchor) != null)
            {
                var colors = actor->GetNamePlateColors();
                var point = (System.Numerics.Vector3)anchor;
                string anchorError = candidatePosition is { } candidate
                    ? System.Numerics.Vector3.Distance(candidate, point).ToString("0.000") : "无候选";
                plateDetails = $"\n铭牌锚点 {point} · 候选偏差 {anchorError} · 原生配色 {colors.Data:X16} · " +
                    $"位置缩放 {actor->NameplateOffsetScaleMultiplier:0.00} · 节点缩放 {addonScale?.ToString("0.00") ?? "不可见"}";
            }
        }
        bool nativeTargetable = actor->VirtualTable != null && actor->VirtualTable->GetIsTargetable != null && actor->GetIsTargetable();
        return $"{name} · 全局 ID {Read(NativeRoomObjectIdentity.TryReadRegistered(actor, out _))} · CharacterManager {Read(networkTable)}\n" +
            $"原生可选 {Read(nativeTargetable)} · 屏幕目标表 {Read(control != null && Contains(&control->TargetableObjectsOnScreen, actor))} · " +
            $"过滤表 {Read(control != null && Contains(&control->ObjectFilterArray1, actor))} · 已选中 {Read(targets.Target?.Address == (nint)actor)}\n" +
            $"UI3D 角色 {Read(characterUi)} · 铭牌候选 {Read(plateIndex >= 0)} · 原生铭牌节点可见 {Read(addonVisible)} ·" +
            $" 逻辑/模型差 {displacement:0.000}" + plateDetails;

        static string Read(bool value) => value ? "是" : "否";
        static bool Contains(GameObjectArray* array, GameObject* actor)
        {
            var slots = array->Objects;
            for (int i = 0; i < Math.Clamp(array->Length, 0, slots.Length); i++)
                if (slots[i].Value == actor) return true;
            return false;
        }
    }
}
