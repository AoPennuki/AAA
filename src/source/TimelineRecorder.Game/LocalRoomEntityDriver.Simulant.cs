// Local character creation adapted from Simulant 04e74fe18ecb4b4ddffc5e4b2e9b783acbf83f26
// Simulant/Core/Entity/EntitySpawner.cs, GPL-3.0-only.
// AAA supplies the SDK, framework thread, world generation and allocation ownership.
#nullable enable
using System;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    private const int LocalCharacterSlotStart = 200;
    private const int GameObjectNameCapacity = 64;

    private static void SpawnPlayer(Character* native, Character* source, PlayerState state)
    {
        const CharacterSetupContainer.CopyFlags upstreamFlags = CharacterSetupContainer.CopyFlags.ClassJob |
            CharacterSetupContainer.CopyFlags.Position | CharacterSetupContainer.CopyFlags.Name;
        native->CharacterSetup.CopyFromCharacter(source, upstreamFlags);
        native->GameObject.ObjectKind = ObjectKind.Pc;
        native->GameObject.SubKind = state.SubKind;
        native->CharacterData.ClassJob = state.Job;
        native->CharacterData.Level = state.Level;
    }

    private BNpcAppearanceData? SpawnBNpc(Character* native, uint baseId, uint nameId)
    {
        native->CharacterSetup.SetupBNpc(baseId, nameId);
        BNpcAppearanceData? appearance = RefreshBNpcDrawData(native, baseId);
        native->GameObject.ObjectKind = ObjectKind.BattleNpc;
        native->GameObject.SubKind = (byte)BattleNpcSubKind.Combatant;
        native->GameObject.BaseId = baseId;
        native->NameId = nameId;
        native->CharacterData.Level = 1;
        // A local carrier never inherits the source's combat allegiance.
        native->CharacterData.Battalion = 0;
        native->CharacterData.IsHostile = false;
        return appearance;
    }

    private ActorBinding? CreateCharacter(ClientObjectManager* manager, GameObjectManager* table, ICharacter player,
        nint layout, PlayerState? playerState, MirrorNativeActorKind kind, uint baseId, uint nameId, uint expectedModel,
        string name, Vector3 position, float facing, bool standalone, bool remotePresentation, bool dutyHostile)
    {
        if (!Stable || Scene() != layout ||
            ClientObjectManager.Instance() != manager || GameObjectManager.Instance() != table) return null;
        var freeSlots = SnapshotFreeClientActorSlots(manager, table);
        if (Array.IndexOf(freeSlots, true) < 0) { Status = "客户端没有可用于原生载体的空槽。"; return null; }
        // Use the client's default allocation, as in Simulant.
        // V1.1.0 uses the SDK client-only allocation variant for the targetable presentation actor.
        uint index = remotePresentation ? manager->CreateBattleCharacter(param: 1) : manager->CreateBattleCharacter();
        if (index >= freeSlots.Length || !freeSlots[index])
        { Status = "客户端未返回预先核验的空槽。"; return null; }
        log.Information("AAA native carrier slot allocated. Slot={Slot}; Kind={Kind}", LocalCharacterSlotStart + index, kind);

        var native = manager->GetObjectByIndex((ushort)index);
        var allocation = new Allocation(worldEpoch, client.TerritoryType, layout, (nint)manager, (nint)table,
            (ushort)index, (ushort)(LocalCharacterSlotStart + index), (nint)native);
        bool keep = false;
        try
        {
            if (native == null || (nint)native == player.Address || native->GameObject.ObjectIndex != allocation.Slot ||
                ReadAllocation(allocation, out var original, requireGlobalRegistration: !standalone && !remotePresentation) != AllocationState.Present)
            { Status = "分配后的对象槽无法确认归属。"; return null; }
            if (!NativeRoomObjectIdentity.IsClientCarrierId(original.EntityId, original.ObjectId, allocation.Slot))
            { Status = "客户端未分配仅本地使用的原生身份。"; return null; }
            ref var obj = ref native->GameObject;
            obj.TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
            BNpcAppearanceData? pendingAppearance = null;
            if (playerState is { } state)
            {
                var source = (Character*)player.Address;
                if (remotePresentation)
                {
                    native->CharacterSetup.CopyFromCharacter(source, CharacterSetupContainer.CopyFlags.WeaponHiding |
                        CharacterSetupContainer.CopyFlags.ClassJob | CharacterSetupContainer.CopyFlags.Position);
                    native->CharacterSetup.CopyFromCharacter(native, CharacterSetupContainer.CopyFlags.None);
                    native->GameObject.ObjectKind = ObjectKind.Pc;
                    native->GameObject.SubKind = state.SubKind;
                    native->CharacterData.ClassJob = state.Job;
                    native->CharacterData.Level = state.Level;
                }
                else SpawnPlayer(native, source, state);
            }
            else
            {
                pendingAppearance = SpawnBNpc(native, baseId, nameId);
                if (native->ModelContainer.ModelCharaId != expectedModel)
                { Status = "本地 NPC 模型与选中的模板不一致。"; return null; }
            }

            // Keep the SDK allocator's identity on both room actors and standalone samples.
            obj.TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
            if (!NativeRoomObjectIdentity.IsClientCarrierId(obj.EntityId, obj.GetGameObjectId(), allocation.Slot))
            { Status = "初始化后的单位未保持客户端本地身份。"; return null; }
            if (remotePresentation)
            {
                native->AccountId = 0;
                native->ContentId = 0;
                native->CharacterData.Battalion = 0;
                native->CharacterData.IsHostile = false;
            }
            else native->SetMode(CharacterModes.Normal, 0);
            if (remotePresentation)
            {
                SetRemoteVisibility(native, false);
                name = FitRemoteName(name, obj.Name.Length);
            }
            else obj.RenderFlags &= ~(VisibilityFlags.Model | VisibilityFlags.Nameplate);
            obj.Name.Clear();
            Encoding.UTF8.GetEncoder().Convert(name.AsSpan(), obj.Name[..^1], true, out _, out _, out _);
            if (remotePresentation) obj.UpdateFlags |= ObjectUpdateFlags.Name;
            obj.DefaultPosition = position;
            obj.DefaultRotation = facing;
            obj.SetPosition(position.X, position.Y, position.Z);
            obj.SetRotation(facing);

            var wrapper = standalone || remotePresentation ? objects.CreateObjectReference((nint)native) : objects[obj.ObjectIndex];
            if (ReadAllocation(allocation, out var identity, requireGlobalRegistration: !standalone && !remotePresentation) != AllocationState.Present ||
                wrapper is not ICharacter created || created.Address != (nint)native ||
                created.EntityId != obj.EntityId) return null;
            var binding = ActorResolver.Snapshot(created);
            var lease = registry.RegisterCreated(binding.ObjectIndex, identity);
            binding.LocalEntityGeneration = lease.Generation;
            var spawn = new ActorRootKeyframe { Position = position, Rotation = facing };
            owned.Add(binding.ObjectIndex, new(binding, allocation, lease, identity)
            {
                Initial = spawn,
                Placement = spawn,
                PendingUpstreamAppearance = pendingAppearance,
                RemotePresentation = remotePresentation,
                DutyHostile = dutyHostile,
                NpcNameplate = kind is MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile,
                StandaloneNpcKind = standalone && !remotePresentation && kind is (MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile)
                    ? kind : MirrorNativeActorKind.None,
                RemoteName = remotePresentation ? name : null,
                RegistrationDeadline = remotePresentation ? Environment.TickCount64 + 5000 : 0,
            });
            keep = true;
            ObserveTargets();
            Status = "原生对象已登记，正在等待模型。";
            return binding;
        }
        catch (Exception error)
        {
            Status = "原生初始化失败。";
            log.Warning(error, "Failed initializing an AAA local entity.");
            return null;
        }
        finally
        {
            if (!keep) QueueFailedAllocation(allocation, localOnly: remotePresentation);
        }
    }

    private static void WriteRemoteName(GameObject* actor, string name)
    {
        var destination = actor->Name;
        Span<byte> desired = stackalloc byte[destination.Length];
        desired.Clear();
        Encoding.UTF8.GetEncoder().Convert(name.AsSpan(), desired[..^1], true, out _, out _, out _);
        if (desired.SequenceEqual(destination)) return;
        desired.CopyTo(destination);
        actor->UpdateFlags |= ObjectUpdateFlags.Name;
    }
}
