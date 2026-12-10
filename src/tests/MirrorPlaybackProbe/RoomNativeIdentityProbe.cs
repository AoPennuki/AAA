using System.Runtime.InteropServices;
using System.Reflection;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Game;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using TimelineRecorder.Ui;

internal static unsafe partial class RoomNativeIdentityProbe
{
    private static GameObject* registered;
    private static GameObjectId registeredId;

    // The SDK callback fixture follows CGF tests/CGF.NativeInputProbe/NativePlayerSdkFixtures.cs.
    internal static void Run(string? mountSqpack = null, Uri? lifecycleRelay = null)
    {
        var framework = DispatchProxy.Create<IFramework, TestGame.GameProxy>();
        ((TestGame.GameProxy)framework).Call = (method, _) => method.Name == "get_IsInFrameworkUpdateThread";
        using var driver = new LocalRoomEntityDriver(null!, null!, null!, framework, null!, TestGame.CreateLog(), null!);
        Check(!driver.CanUseNativeRoomBackend && driver.CreationStatus.Contains("原生创建或移动入口"),
            "unresolved SDK entry points block creation without an activation toggle");
        CheckNativeAnimationReadback();
        CheckLocalMirrorSelection();
        CheckLocalMirrorOutline();
        CheckRemoteCarrierRegistration(mountSqpack, lifecycleRelay);

        CheckTargetRecovery();
        CheckLocalTargetPresentation();
        var registry = new LocalRoomEntityRegistry();
        var identity = new LocalRoomEntityRegistry.Observation(0x1234, 35, 45, 55, 1);
        var original = registry.RegisterCreated(200, identity);
        Check(registry.Matches(original, identity), "registered local allocation is active");
        Check(!registry.Matches(original, identity with { Address = 0x1235 }), "different allocation address is rejected");
        registry.Retire(original);
        Check(!registry.Matches(original, identity) && registry.Matches(original, identity, cleanup: true),
            "retired allocation denies playback and permits identity-checked cleanup");
        var reused = registry.RegisterCreated(200, identity);
        registry.Forget(original);
        Check(!registry.Matches(original, identity, cleanup: true) && registry.Matches(reused, identity),
            "exact address and ID reuse creates a new generation");
        registry.Reset();
        Check(!registry.Matches(reused, identity, cleanup: true), "world reset expires old cleanup rights");

        var player = new MirrorActorProfile(Guid.NewGuid(), "test-layout", "rig", [],
            System.Text.Json.JsonSerializer.SerializeToElement(new { })) { NativeKind = MirrorNativeActorKind.Player };
        var npc = player with { NativeKind = MirrorNativeActorKind.Hostile, NativeNpc = new(123, 456) };
        var wire = MirrorActorPackets.Profile(npc);
        Check(wire.GetProperty("nativeNpc").GetProperty("baseId").GetUInt32() == 123 &&
            !wire.TryGetProperty("entityId", out _) && !wire.TryGetProperty("objectIndex", out _),
            "native NPC template contains no sender-side object identity");
        Check(!MirrorActorPackets.Profile(player with { NativeKind = MirrorNativeActorKind.None }).TryGetProperty("nativeNpc", out _),
            "ordinary Brio actor profiles omit the native template");
        bool malformedRejected = false;
        try { MirrorActorPackets.Profile(player with { NativeNpc = npc.NativeNpc }); }
        catch (System.Text.Json.JsonException) { malformedRejected = true; }
        Check(malformedRejected, "native NPC template on player profile is rejected");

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
            Check(NativeRoomObjectIdentity.IsClientCarrierId(replicaObject->EntityId, registeredId, replicaObject->ObjectIndex) &&
                !NativeRoomObjectIdentity.IsClientCarrierId(sourceObject->EntityId, registeredId, replicaObject->ObjectIndex) &&
                !NativeRoomObjectIdentity.IsClientCarrierId(replicaObject->EntityId, registeredId, 303),
                "a local carrier needs the client slot ID and no server entity ID");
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

    private static void CheckLocalMirrorSelection()
    {
        var entities = new TimelineEntityManager();
        var source = new ActorBinding
        {
            LocalEntityGeneration = 41,
            NativeAddress = (nint)0x1234,
        };
        var sample = entities.CreateActor("identical name", source, select: false);
        Check(!sample.LocalMirrorSelectionOnly, "a native workspace actor keeps game selection");
        Check(new[] { sample.Binding, sample.RootTimeline.Binding, sample.AnimationTimeline.Binding }.All(binding =>
                !ReferenceEquals(binding, source) && binding.LocalEntityGeneration == source.LocalEntityGeneration &&
                binding.NativeAddress == source.NativeAddress),
            "workspace registration preserves the native allocation for actor, root and animation bindings");
        var role = Guid.NewGuid();
        sample.MirrorAssignment = new(Guid.NewGuid(), Guid.NewGuid(), role);
        var press = TimelineController.LocalMirrorSelection.Read(sample);
        Check(press is { Generation: 41 } && press.Value.RoleId == role,
            "a natively selected actor retains the assigned role and generation for gaze");
        var other = new TimelineActorEntity(sample.DisplayName);
        Check(TimelineController.LocalMirrorSelection.Read(other) == null,
            "a same-name non-mirror never enters the local selection path");
        other.Binding.LocalEntityGeneration = 42;
        Check(TimelineController.LocalMirrorSelection.Read(other)?.RoleId == Guid.ParseExact(other.Id, "N"),
            "a standalone sample uses its AAA workspace identity");
        sample.Visible = false;
        Check(TimelineController.LocalMirrorSelection.Read(sample) == null, "a hidden mirror cannot complete a press");
        sample.Visible = true;
        sample.Binding.LocalEntityGeneration++;
        Check(TimelineController.LocalMirrorSelection.Read(sample) != press,
            "a mirror replaced during a click cannot reuse the captured press");
    }

    private static void CheckLocalTargetPresentation()
    {
        var game = new TestGame();
        using var editor = game.CreateEditor(useLiveVfx: true);
        var vfx = game.LiveVfx!;
        var caster = new ActorBinding { ObjectIndex = 201, GameObjectId = 201, LocalEntityGeneration = 1 };
        var target = new ActorBinding { ObjectIndex = 202, GameObjectId = 202, LocalEntityGeneration = 2 };
        var cue = new ActorVfxEventKeyframe { ResourcePath = "vfx/fixture/impact.avfx" };
        int dispatched = 0;
        vfx.LocalEffectChanged += _ => ++dispatched;
        Check(vfx.TryPreviewLocalTarget(caster, target, cue) &&
            game.VfxNativeTargets.Values.Single() == target.GameObjectId, "local presentation sends VFX to the explicit simulated recipient");
        vfx.ReadLocalEffects(OwnedActorVfxDriver.ActorLifetime.From(caster), _ => ++dispatched);
        Check(dispatched == 0, "local presentation does not publish events or enter room snapshots");
        var reusedSlot = new ActorBinding { ObjectIndex = 202, GameObjectId = 202, LocalEntityGeneration = 3 };
        vfx.ReleaseLocalTargetPreview(reusedSlot);
        Check(game.SceneFrames.Count == 1, "a new generation cannot retire the previous generation's preview");
        vfx.ReleaseLocalTargetPreview(target);
        Check(game.SceneFrames.Count == 0 && dispatched == 0, "retiring the exact target removes its preview without a room cue");
        cue.TargetMode = ActorVfxTargetMode.CurrentTarget;
        Check(!vfx.TryPlayManual(caster, cue) &&
            vfx.TryPreviewLocalTarget(caster, target, cue, replace: false) &&
            game.SceneFrames.Count == 1 && game.VfxNativeTargets[game.SceneFrames.Keys.Single()] == target.GameObjectId,
            "native VFX needs an explicit AAA target instead of the game target slot");
        vfx.ReleaseEvents(caster);
        Check(game.SceneFrames.Count == 0 && dispatched == 0, "stopping local cue playback removes its effect without publishing");
        target.LocalEntityGeneration = 0;
        Check(!vfx.TryPreviewLocalTarget(caster, target, cue) && game.SceneFrames.Count == 0,
            "local preview refuses a target outside the simulation lifecycle");
    }

    private static void CheckLocalMirrorOutline()
    {
        var preferences = JsonSerializer.Deserialize<UiLayoutPreferences>("{}")!;
        Check(!preferences.ShowVirtualActorOutline, "existing layouts without an outline preference default to off");
        var spawn = DispatchProxy.Create<IActorSpawnDriver, TestGame.GameProxy>();
        ActorBinding? outlineSelection = null;
        ((TestGame.GameProxy)spawn).Call = (method, args) =>
        {
            if (method.Name == nameof(IActorSpawnDriver.UpdateSelectionOutline)) outlineSelection = (ActorBinding?)args[0];
            return method.ReturnType == typeof(bool) ? false : null;
        };
        using (var editor = new TestGame().CreateEditor(spawn: spawn))
        {
            var actor = editor.AddActorWorkspaceEntry(new ActorBinding
            {
                Name = "AAA fixture", ObjectIndex = 203, GameObjectId = 812, NativeAddress = (nint)0x812
            });
            editor.UpdateLocalRoomEntities(preferences.ShowVirtualActorOutline);
            Check(outlineSelection == null, "selection alone does not enable outline for a generated actor");
            preferences.ShowVirtualActorOutline = true;
            editor.UpdateLocalRoomEntities(preferences.ShowVirtualActorOutline);
            Check(ReferenceEquals(outlineSelection, actor.Binding), "enabling outline passes the selected actor to the spawn driver");
            actor.GroupVisible = false;
            editor.UpdateLocalRoomEntities(preferences.ShowVirtualActorOutline);
            Check(outlineSelection == null, "a hidden group clears its actor outline");
            actor.GroupVisible = true;
            editor.UpdateLocalRoomEntities(showOutline: false);
            Check(outlineSelection == null, "turning outline off clears it while an actor remains selected");
        }

        var outline = new LocalRoomEntityDriver.ModelOutline();
        var original = new DrawObject { IsVisible = true, LoadState = 3, OutlineColor = ObjectHighlightColor.Yellow };
        var replacement = new DrawObject { IsVisible = true, LoadState = 3, OutlineColor = ObjectHighlightColor.Green };
        outline.Update(&original, true);
        Check(original.OutlineColor == LocalRoomEntityDriver.ModelOutline.SelectionColor &&
            original.IsVisible && original.LoadState == 3, "selection writes only the outline bits of the ready model");
        outline.Update(&original, false);
        Check(original.OutlineColor == ObjectHighlightColor.Yellow, "deselection restores the game's prior outline");
        outline.Update(&original, true);
        original.OutlineColor = ObjectHighlightColor.Magenta;
        outline.Update(&original, false);
        Check(original.OutlineColor == ObjectHighlightColor.Magenta, "deselection preserves a newer renderer-owned color");
        outline.Update(&original, true);
        outline.Update(&replacement, true);
        outline.Update(&replacement, false);
        Check(replacement.OutlineColor == ObjectHighlightColor.Green &&
            original.OutlineColor == LocalRoomEntityDriver.ModelOutline.SelectionColor,
            "redraw applies the same selection to the new model without touching the detached address");
    }

    private static void CheckTargetRecovery()
    {
        var previous = Actor(9, 43);
        var mirror = Actor(202, 888);
        var table = new Dictionary<ushort, IGameObject> { [previous.ObjectIndex] = previous };
        var targets = new TargetSlots { Target = previous, FocusTarget = previous, SoftTarget = previous };
        var recovery = new LocalRoomTargetRecovery(targets, slot => table.GetValueOrDefault(slot));
        recovery.Observe(actor => ReferenceEquals(actor, mirror));
        targets.Target = targets.FocusTarget = mirror;
        targets.SoftTarget = targets.MouseOverTarget = mirror;
        recovery.BeforeDelete(actor => ReferenceEquals(actor, mirror));
        Check(targets.Target == previous && targets.FocusTarget == previous && targets.SoftTarget == previous &&
            targets.MouseOverTarget == null, "retiring a local unit restores the last valid native target slots");

        targets.Target = targets.FocusTarget = mirror;
        table[previous.ObjectIndex] = Actor(previous.ObjectIndex, 765);
        recovery.BeforeDelete(actor => ReferenceEquals(actor, mirror));
        Check(targets.Target == null && targets.FocusTarget == null,
            "a recycled target slot cannot be restored when an AAA unit is removed");

        static IGameObject Actor(ushort slot, uint identity)
        {
            var actor = DispatchProxy.Create<IGameObject, TestGame.GameProxy>();
            ((TestGame.GameProxy)(object)actor).Call = (method, _) => method.Name switch
            {
                "get_ObjectIndex" => slot,
                "get_Address" => (nint)(slot + 100),
                "get_GameObjectId" => (ulong)identity,
                "get_EntityId" or "get_BaseId" => identity,
                "get_ObjectKind" => Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc,
                _ => throw new InvalidOperationException(method.Name)
            };
            return actor;
        }
    }

    private sealed class TargetSlots : ITargetManager
    {
        private IGameObject? hard;
        public IGameObject? Target
        {
            get => hard;
            set { PreviousTarget = hard; SoftTarget = null; hard = value; }
        }
        public IGameObject? SoftTarget { get; set; }
        public IGameObject? FocusTarget { get; set; }
        public IGameObject? PreviousTarget { get; set; }
        public IGameObject? MouseOverTarget { get; set; }
        public IGameObject? MouseOverNameplateTarget { get; set; }
        public IGameObject? GPoseTarget { get; set; }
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
