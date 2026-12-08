#nullable enable
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal static unsafe class NativeRoomObjectIdentity
{
    private const uint NoObject = 0xE0000000;
    private const byte ClientObjectByIndexType = 2;

    internal static bool IsClientCarrierId(uint entityId, GameObjectId id, ushort slot) =>
        entityId == NoObject && id.Type == ClientObjectByIndexType && id.ObjectId == slot;

    // Adapted from CGF NativeActionResultAdapter.CheckRegistration (22d801d).
    // The address from the full native ID and from the current slot must agree.
    internal static bool TryReadRegistered(GameObject* actor, out GameObjectId id)
    {
        id = default;
        if (actor == null || actor->VirtualTable == null ||
            actor->VirtualTable->GetGameObjectId == null) return false;
        id = actor->GetGameObjectId();
        if (id.ObjectId is 0 or NoObject ||
            (id.Type == ClientObjectByIndexType && id.ObjectId != actor->ObjectIndex)) return false;
        return Lookup(id) == actor;
    }

    internal static GameObject* Lookup(GameObjectId id)
    {
        if (id.ObjectId is 0 or NoObject || GameObjectManager.Addresses.Instance.Value == 0 ||
            GameObjectManager.ObjectArrays.MemberFunctionPointers.GetObjectByGameObjectId == null) return null;
        var manager = GameObjectManager.Instance();
        return manager == null ? null : manager->Objects.GetObjectByGameObjectId(id);
    }

    internal static ICharacter? ResolveSlot(IObjectTable objects, ActorBinding binding) =>
        binding.ObjectIndex < objects.Length && objects[binding.ObjectIndex] is ICharacter { Address: not 0 } actor &&
        (binding.NativeAddress == 0 || binding.NativeAddress == actor.Address) &&
        actor.GameObjectId == binding.GameObjectId && actor.EntityId == binding.EntityId &&
        actor.BaseId == binding.DataId && actor.ObjectKind.ToString() == binding.ObjectKind ? actor : null;

    internal static MirrorNativeActorKind Classify(IObjectTable objects, ActorBinding binding)
    {
        var actor = ResolveSlot(objects, binding);
        if (actor == null) return MirrorNativeActorKind.None;
        var character = (Character*)actor.Address;
        return Classify(character);
    }

    internal static MirrorNativeActorKind Classify(Character* actor) => actor->GameObject.ObjectKind switch
    {
        ObjectKind.Pc => MirrorNativeActorKind.Player,
        ObjectKind.BattleNpc when actor->CharacterData.IsHostile => MirrorNativeActorKind.Hostile,
        ObjectKind.BattleNpc or ObjectKind.EventNpc => MirrorNativeActorKind.Npc,
        _ => MirrorNativeActorKind.None
    };
}
