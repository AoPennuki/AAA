using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;

internal static unsafe class RoomNativeIdentityProbe
{
    private static GameObject* registered;
    private static GameObjectId registeredId;

    // The SDK callback fixture follows CGF tests/CGF.NativeInputProbe/NativePlayerSdkFixtures.cs.
    internal static void Run()
    {
        var manager = GameObjectManager.Addresses.Instance;
        var lookup = GameObjectManager.ObjectArrays.Addresses.GetObjectByGameObjectId;
        if (manager.Value != 0 || lookup.Value != 0) throw new InvalidOperationException("Expected an unbound SDK.");
        var table = new GameObjectManager();
        var vtable = new GameObject.GameObjectVirtualTable { GetGameObjectId = &Identity };
        var source = new BattleChara();
        var replica = new BattleChara();
        source.Character.GameObject.VirtualTable = replica.Character.GameObject.VirtualTable = &vtable;
        source.Character.GameObject.ObjectIndex = 14;
        source.Character.GameObject.EntityId = 0x10001022;
        replica.Character.GameObject.ObjectIndex = 302;
        replica.Character.GameObject.EntityId = 0xE0000000;
        try
        {
            manager.Value = (nint)(&table);
            lookup.Value = (nint)(delegate* unmanaged<GameObjectManager.ObjectArrays*, GameObjectId, GameObject*>)&Lookup;
            var sourceObject = &source.Character.GameObject;
            var replicaObject = &replica.Character.GameObject;
            registered = sourceObject;
            registeredId = new() { ObjectId = sourceObject->EntityId };
            Check(NativeRoomObjectIdentity.TryReadRegistered(sourceObject, out var first) && first.Id == registeredId.Id,
                "complete player ID resolves through the SDK table");
            registeredId = new() { Type = 2, ObjectId = replicaObject->ObjectIndex };
            Check(!NativeRoomObjectIdentity.TryReadRegistered(replicaObject, out _),
                "replica is rejected when a reused index points at a different address");
            registered = replicaObject;
            Check(NativeRoomObjectIdentity.TryReadRegistered(replicaObject, out var second) &&
                second.Id == registeredId.Id && first.Id != second.Id, "second client's full type-2 ID is distinct");
            registered = null;
            Check(!NativeRoomObjectIdentity.TryReadRegistered(replicaObject, out _), "deleted replica cannot resolve");
            registered = replicaObject;
            replicaObject->ObjectIndex = 303;
            Check(!NativeRoomObjectIdentity.TryReadRegistered(replicaObject, out _), "old type-2 slot cannot bind a replacement");
            sourceObject->ObjectKind = ObjectKind.Pc;
            Check(NativeRoomObjectIdentity.Classify(&source.Character) == MirrorNativeActorKind.Player, "SDK player kind");
            sourceObject->ObjectKind = ObjectKind.BattleNpc;
            sourceObject->BattleNpcSubKind = BattleNpcSubKind.Combatant;
            source.Character.CharacterData.IsHostile = false;
            Check(NativeRoomObjectIdentity.Classify(&source.Character) == MirrorNativeActorKind.Npc, "friendly battle NPC stays NPC");
            source.Character.CharacterData.IsHostile = true;
            Check(NativeRoomObjectIdentity.Classify(&source.Character) == MirrorNativeActorKind.Hostile, "SDK hostility classifies enemy");
        }
        finally { manager.Value = lookup.Value = 0; registered = null; }
    }

    [UnmanagedCallersOnly]
    private static GameObjectId Identity(GameObject* obj) =>
        obj->EntityId == 0xE0000000 ? new() { Type = 2, ObjectId = obj->ObjectIndex } : new() { ObjectId = obj->EntityId };

    [UnmanagedCallersOnly]
    private static GameObject* Lookup(GameObjectManager.ObjectArrays* _, GameObjectId id) =>
        id.Id == registeredId.Id ? registered : null;

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine("PASS SDK " + message);
    }
}
