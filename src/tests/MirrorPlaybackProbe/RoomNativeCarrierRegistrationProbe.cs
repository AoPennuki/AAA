extern alias TimelineRecorderGame;

using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using Gaze = TimelineRecorderGame::Ktisis.Structs.Actors.Gaze;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Entities;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using NpcBaseSheet = Lumina.Excel.Sheets.BNpcBase;
using NpcNameSheet = Lumina.Excel.Sheets.BNpcName;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

internal static unsafe partial class RoomNativeIdentityProbe
{
    private static BattleChara* testCarriers;
    private static GameObjectManager* testTable;
    private const int FixtureSourceSlot = 3;
    private static int allocations, deletes, copies;
    private static ObjectKind lastDrawKind;
    private static bool deferCarrierDeletion;
    private static int gazeWrites;
    private static readonly Dictionary<uint, int> fixtureNpcModels = [];
    private static readonly List<(uint BaseId, uint NameId)> fixtureNpcSetups = [];

    private sealed class ManualVfxClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private sealed class FixtureInteractions : IRemoteCarrierInteractions
    {
        internal bool Ready;
        public void Install()
        {
            if (!Ready) throw new InvalidOperationException("SDK fixture interaction activation failed.");
        }
        public void Dispose() { }
    }

    private sealed class FixtureDataManager(Lumina.GameData data) : IDataManager
    {
        public Dalamud.Game.ClientLanguage Language => Dalamud.Game.ClientLanguage.ChineseSimplified;
        public Lumina.GameData GameData => data;
        public Lumina.Excel.ExcelModule Excel => data.Excel;
        public bool HasModifiedGameDataFiles => false;
        public Lumina.Excel.ExcelSheet<T> GetExcelSheet<T>(Dalamud.Game.ClientLanguage? language = null, string? name = null)
            where T : struct, Lumina.Excel.IExcelRow<T> => Excel.GetSheet<T>(name: name)!;
        public Lumina.Excel.SubrowExcelSheet<T> GetSubrowExcelSheet<T>(Dalamud.Game.ClientLanguage? language = null, string? name = null)
            where T : struct, Lumina.Excel.IExcelSubrow<T> => Excel.GetSubrowSheet<T>(name: name)!;
        public Lumina.Data.FileResource? GetFile(string path) => data.GetFile(path);
        public T? GetFile<T>(string path) where T : Lumina.Data.FileResource => data.GetFile<T>(path);
        public Task<T?> GetFileAsync<T>(string path, CancellationToken cancellationToken = default) where T : Lumina.Data.FileResource =>
            Task.FromResult(GetFile<T>(path));
        public bool FileExists(string path) => data.FileExists(path);
    }

    private static void CheckNativeAnimationReadback()
    {
        Character actor = default;
        DrawObject draw = default;
        actor.GameObject.ObjectKind = ObjectKind.BattleNpc;
        actor.GameObject.DrawObject = &draw;
        actor.Timeline.BaseOverride = 10;
        var getSlot = ActionTimelineSequencer.Addresses.GetSlotTimeline;
        nint saved = getSlot.Value;
        getSlot.Value = (nint)(delegate* unmanaged<ActionTimelineSequencer*, uint, ushort>)&ReadFixtureAnimationSlot;
        try
        {
            Check(ActorAnimationDriver.ReadObservedTimeline(&actor, 0) == 10,
                "a loading monster avoids the native getter and keeps the existing base override");
            draw.LoadState = 3;
            Check(ActorAnimationDriver.ReadObservedTimeline(&actor, 0) == 53,
                "a ready monster reads its live native base slot when the slot array is empty");
            actor.Timeline.TimelineSequencer.TimelineIds[0] = 54;
            Check(ActorAnimationDriver.ReadObservedTimeline(&actor, 0) == 54,
                "the current native slot takes priority over the fallback");
            actor.GameObject.ObjectKind = ObjectKind.Pc;
            actor.Timeline.TimelineSequencer.TimelineIds[0] = 0;
            Check(ActorAnimationDriver.ReadObservedTimeline(&actor, 0) == 10,
                "the existing player base fallback is preserved");
        }
        finally { getSlot.Value = saved; }
    }

    [UnmanagedCallersOnly]
    private static ushort ReadFixtureAnimationSlot(ActionTimelineSequencer* _, uint slot) => slot == 0 ? (ushort)53 : (ushort)0;

    private static void CheckRemoteCarrierRegistration(string? mountSqpack, Uri? lifecycleRelay)
    {
        const ushort slot = 200;
        var open = BindingFlags.Instance | BindingFlags.NonPublic;
        GameFramework game = default;
        GameFramework* gameInstance = &game;
        var scene = new LayoutWorld { ActiveLayout = (LayoutManager*)0x4000 };
        LayoutWorld* sceneAddress = &scene;
        ClientObjectManager allocator = default;
        GameObjectManager table = default;
        var vtable = new GameObject.GameObjectVirtualTable { GetGameObjectId = &Identity, EnableDraw = &Draw };
        var renderer = new DrawObject.DrawObjectVirtualTable
        {
            UpdateTransforms = (delegate* unmanaged<DrawObject*, bool, void>)(delegate* unmanaged<DrawObject*, byte, void>)&UpdateTransforms
        };
        DrawObject* draw = stackalloc DrawObject[3];
        BattleChara* actors = stackalloc BattleChara[2];
        var source = new BattleChara();
        for (int i = 0; i < 3; i++)
            draw[i] = new() { LoadState = 3, IsVisible = true, VirtualTable = &renderer };
        source.Character.GameObject.ObjectKind = ObjectKind.Pc;
        source.Character.GameObject.ObjectIndex = FixtureSourceSlot;
        source.Character.GameObject.EntityId = 121;
        source.Character.GameObject.VirtualTable = &vtable;
        source.Character.GameObject.DrawObject = &draw[2];
        table.Objects.IndexSorted[FixtureSourceSlot] = &source.Character.GameObject;
        for (int i = 0; i < 2; i++)
        {
            actors[i] = default;
            var actor = &actors[i].Character.GameObject;
            actor->ObjectIndex = (ushort)(slot + i);
            actor->EntityId = 0xE0000000;
            actor->VirtualTable = &vtable;
            actor->DrawObject = &draw[i];
        }
        int frameworkThread = Environment.CurrentManagedThreadId;
        var framework = Service<IFramework>((method, _) => method == "get_IsInFrameworkUpdateThread" &&
            Environment.CurrentManagedThreadId == frameworkThread);
        var client = Service<IClientState>((method, _) => method switch
        {
            "get_IsLoggedIn" => true,
            "get_IsGPosing" => false,
            "get_TerritoryType" => 133u,
            _ => throw new InvalidOperationException(method)
        });
        var sourceUser = Wrap((nint)(&source.Character));
        var objects = Service<IObjectTable>((method, args) => method switch
        {
            "get_LocalPlayer" => sourceUser,
            "get_Length" => testTable->Objects.IndexSorted.Length,
            "get_Item" => ReadObject((int)args[0]!),
            "GetEnumerator" => Enumerable.Range(0, testTable->Objects.IndexSorted.Length)
                .Select(ReadObject).OfType<IGameObject>().GetEnumerator(),
            "CreateObjectReference" => Wrap((nint)args[0]!),
            _ => throw new InvalidOperationException(method)
        });
        var conditions = Service<ICondition>((_, _) => false);
        var entries = new (InteropGenerator.Runtime.Address Address, nint Value)[]
        {
            (GameFramework.Addresses.Instance, (nint)(&gameInstance)),
            (LayoutWorld.Addresses.Instance, (nint)(&sceneAddress)),
            (ClientObjectManager.Addresses.Instance, (nint)(&allocator)),
            (GameObjectManager.Addresses.Instance, (nint)(&table)),
            (ClientObjectManager.Addresses.CreateBattleCharacter, (nint)(delegate* unmanaged<ClientObjectManager*, uint, byte, uint>)&Allocate),
            (ClientObjectManager.Addresses.GetObjectByIndex, (nint)(delegate* unmanaged<ClientObjectManager*, ushort, Character*>)&ReadLocal),
            (ClientObjectManager.Addresses.DeleteObjectByIndex, (nint)(delegate* unmanaged<ClientObjectManager*, ushort, byte, void>)&Delete),
            (GameObjectManager.ObjectArrays.Addresses.GetObjectByGameObjectId,
                (nint)(delegate* unmanaged<GameObjectManager.ObjectArrays*, GameObjectId, GameObject*>)&LookupFixture),
            (CharacterSetupContainer.Addresses.CopyFromCharacter,
                (nint)(delegate* unmanaged<CharacterSetupContainer*, Character*, CharacterSetupContainer.CopyFlags, ulong>)&Copy),
            (GameObject.Addresses.SetPosition, (nint)(delegate* unmanaged<GameObject*, float, float, float, void>)&SetPosition),
            (GameObject.Addresses.SetRotation, (nint)(delegate* unmanaged<GameObject*, float, void>)&SetRotation),
            (GameObject.Addresses.IsReadyToDraw, (nint)(delegate* unmanaged<GameObject*, byte>)&ReadyToDraw),
        };
        Check(entries.All(entry => entry.Address.Value == 0), "remote fixture starts with unbound SDK callbacks");
        foreach (var entry in entries) entry.Address.Value = entry.Value;
        testCarriers = actors;
        testTable = &table;
        allocations = copies = deletes = 0;
        try
        {
            using var driver = new LocalRoomEntityDriver(client, objects, conditions, framework, null!, TestGame.CreateLog(),
                new TargetSlots(), new FixtureInteractions { Ready = true });
            using var nativeAppearance = new BrioActorAppearanceDriver(client, objects, TestGame.CreateLog())
            {
                ResolveAppearanceCarrier = driver.ResolveAppearanceCarrier,
            };
            using var nativeParameters = new ActorParameterDriver(client, TestGame.CreateLog(), objects)
            {
                ReadRemoteModelRevision = driver.ReadRemoteModelRevision,
            };
            // The test supplies SDK memory and invokes the allocation path after the game-only input hook installation.
            typeof(LocalRoomEntityDriver).GetField("nextRegistrationRead", open)!.SetValue(driver, long.MaxValue);
            var create = typeof(LocalRoomEntityDriver).GetMethod("CreateCharacter", open)!;
            ActorBinding AllocateMirror(Vector3 position) => (ActorBinding?)create.Invoke(driver,
            [
                Pointer.Box(ClientObjectManager.Instance(), typeof(ClientObjectManager*)),
                Pointer.Box(GameObjectManager.Instance(), typeof(GameObjectManager*)),
                sourceUser, (nint)0x4000, new LocalRoomEntityDriver.PlayerState("Local", 1, 90, 4, 0, 0),
                MirrorNativeActorKind.Player, 0u, 0u, 0u, "同名镜像", position, 0f, false, true, false
            ]) ?? throw new InvalidOperationException(driver.Status);

            var first = AllocateMirror(new(2, 3, 4));
            var second = AllocateMirror(new(5, 6, 7));
            Check(copies == 4 && first.EntityId == second.EntityId && first.GameObjectId != second.GameObjectId &&
                !driver.IsReady(first) && driver.TracksRemotePresentation(first), "V1.1 allocation registers two local leases before global visibility");
            const VisibilityFlags hiddenPresentation = VisibilityFlags.Model | VisibilityFlags.Nameplate;
            Check((actors[0].Character.GameObject.RenderFlags & hiddenPresentation) == hiddenPresentation &&
                (actors[1].Character.GameObject.RenderFlags & hiddenPresentation) == hiddenPresentation,
                "unregistered remote carriers hide their copied source model and nameplate");
            table.Objects.IndexSorted[slot] = &actors[0].Character.GameObject;
            table.Objects.IndexSorted[slot + 1] = &actors[1].Character.GameObject;
            driver.Update(null);
            driver.Update(null);
            Check((actors[0].Character.GameObject.RenderFlags & hiddenPresentation) == hiddenPresentation &&
                (actors[1].Character.GameObject.RenderFlags & hiddenPresentation) == hiddenPresentation &&
                !IsSelectable(actors) && !IsSelectable(actors + 1) && driver.IsReady(first) && driver.IsReady(second),
                "a model can become ready while unpublished remote models and nameplates remain hidden");
            draw[0].IsVisible = false;
            Check(BrioActorAppearanceDriver.IsRedrawModelReady(&draw[0], remote: true) &&
                !BrioActorAppearanceDriver.IsRedrawModelReady(&draw[0], remote: false),
                "a loaded hidden model is ready only for an explicitly gated remote redraw");
            driver.SetRemotePresentationVisibility(first, true);
            driver.SetRemotePresentationVisibility(second, true);
            Check(driver.IsReady(first) && driver.IsReady(second) && IsSelectable(actors) && IsSelectable(actors + 1),
                "two registered carriers become independently selectable");
            Check((actors[0].Character.GameObject.RenderFlags & hiddenPresentation) == 0 &&
                (actors[1].Character.GameObject.RenderFlags & hiddenPresentation) == 0 &&
                (source.Character.GameObject.RenderFlags & hiddenPresentation) == 0 &&
                draw[0].IsVisible && draw[1].IsVisible,
                "publishing the first visible frame reveals both loaded models, including a hidden draw object");
            draw[0].IsVisible = false;
            driver.Update(null);
            Check(draw[0].IsVisible && draw[1].IsVisible,
                "the owned placed renderer recovers visibility with unchanged actor flags and room state");
            driver.SetHostileRoomActors([first.LocalEntityGeneration]);
            driver.Update(null);
            Check(actors[0].Character.CharacterData.IsHostile && !actors[1].Character.CharacterData.IsHostile &&
                !source.Character.CharacterData.IsHostile && IsSelectable(actors),
                "isolated faction update affects only the selected owned generation and keeps targetability");
            game.IsNetworkModuleInitialized = true;
            driver.Update(null);
            Check(!actors[0].Character.CharacterData.IsHostile && !source.Character.CharacterData.IsHostile,
                "attaching game transport restores the owned carrier immediately");
            game.IsNetworkModuleInitialized = false;
            driver.SetHostileRoomActors([second.LocalEntityGeneration]);
            driver.Update(null);
            Check(!actors[0].Character.CharacterData.IsHostile && actors[1].Character.CharacterData.IsHostile &&
                driver.IsReady(first) && driver.IsReady(second), "switching factions keeps both native leases and their models");
            driver.SetHostileRoomActors([]);
            driver.Update(null);
            Check(!actors[1].Character.CharacterData.IsHostile, "clearing room factions restores the original hostility");
            Check(nativeAppearance.TryRead(first, out _), "the real appearance reader resolves a registered remote generation");
            BrioActorAppearanceDriver.EnableRedraw(&source.Character, remote: false, useNpcPath: true);
            Check(lastDrawKind == ObjectKind.EventNpc && source.Character.GameObject.ObjectKind == ObjectKind.Pc,
                "the local NPC draw path restores the player's original kind before the frame ends");
            bool redrawsStable = true;
            for (int i = 0; i < 12; i++)
            {
                BrioActorAppearanceDriver.EnableRedraw(&actors[0].Character, remote: true, useNpcPath: true);
                driver.Update(null);
                redrawsStable &= lastDrawKind == ObjectKind.Pc && driver.IsReady(first) && draw[0].IsVisible &&
                    allocations == 2 && deletes == 0 && driver.IsReady(second);
            }
            Check(redrawsStable, "repeated human redraws keep a ready, visible mirror in its original slot");
            int originalModel = actors[0].Character.ModelContainer.ModelCharaId;
            using (var editedAppearance = new BrioActorAppearanceDriver(client, objects, TestGame.CreateLog(),
                resolve: binding => driver.ResolveAppearanceCarrier(binding)?.Address ?? 0))
            {
                actors[0].Character.ModelContainer.ModelCharaId = 17;
                Check(editedAppearance.TryRead(first, out var edited), "read the editing baseline for model zero");
                edited.ModelCharaId = 0;
                edited.Customize.Race = Races.Hyur;
                edited.Customize.Tribe = Tribes.Midlander;
                Check(editedAppearance.TryApply(first, edited, AppearanceImportOptions.Customize) &&
                    actors[0].Character.ModelContainer.ModelCharaId == 0 && driver.IsReady(first),
                    "model zero writes a valid human appearance without losing the native lease");
            }
            actors[0].Character.ModelContainer.ModelCharaId = originalModel;
            CheckRemotePlayback(driver, first, second);
            CheckRemoteRendererRecovery(driver, first, second, actors, &draw[2]);
            CheckNativeAnimationVfxMatching(driver, first, second);
            CheckShortImpactReadiness(driver, first, second);
            CheckRemoteNameplates(driver, first, second, actors);
            if (mountSqpack != null) CheckRemoteMountPlayback(driver, first, second, &table, mountSqpack);
            CheckRemoteParameterPlayback(driver, client, objects, first, &table, &actors[0].Character);
            var root = new ActorRootKeyframe { Position = new(19, 4, -8), Rotation = .75f };
            Check(driver.TryApply(first, root) && (Vector3)actors[0].Character.GameObject.Position == root.Position &&
                (Vector3)actors[1].Character.GameObject.Position == new Vector3(5, 6, 7), "one remote root cannot write another carrier");
            actors[0].Character.Alpha = .85f;
            actors[1].Character.Alpha = .72f;
            Check(Opacity(first, .35f) && Opacity(second, .45f) && actors[0].Character.Alpha == .35f &&
                actors[1].Character.Alpha == .45f, "both remote leases receive independent native opacity");
            Check(driver.SetRemoteNameplate(first, new("现场改名", false, false, false)), "accept an alias for the exact remote lease");
            table.Objects.IndexSorted[slot] = default;
            driver.Update(null);
            Check(driver.TracksRemotePresentation(first) && !driver.IsReady(first) && !driver.TryApply(first, root) &&
                deletes == 0 && !IsSelectable(actors) && IsSelectable(actors + 1), "temporary global registration loss suspends only the affected carrier");
            Check(!nativeAppearance.TryRead(first, out _) && nativeAppearance.TryRead(second, out _),
                "appearance access waits for global registration of the exact carrier");
            actors[0].Character.Alpha = .6f;
            nativeParameters.Update();
            Check(!Opacity(first, .35f) && !nativeParameters.HasRemoteValue(first, ActorParameterChannel.Opacity) &&
                actors[0].Character.Alpha == .6f && actors[1].Character.Alpha == .45f,
                "missing registration stops parameter writes without touching the other carrier");
            driver.SetRemoteName(first, "模型切换后的名称");
            actors[0].Character.GameObject.DrawObject = &draw[2];
            table.Objects.IndexSorted[slot] = &actors[0].Character.GameObject;
            driver.Update(null);
            Check(driver.IsReady(first) && IsSelectable(actors) && (Vector3)draw[2].Position == root.Position &&
                driver.ReadRemoteName(first, "模型切换后的名称") == "现场改名" && deletes == 0,
                "a replacement model restores the same lease, alias, root, and targetability");
            Check(Opacity(first, .35f), "the recovered carrier can receive opacity again");
            driver.IsRemoteAppearanceRedrawing = binding => binding.GameObjectId == first.GameObjectId;
            driver.Update(null);
            driver.IsRemoteAppearanceRedrawing = null;
            driver.Update(null);
            // The new renderer happens to contain the same value at the same address.
            nativeParameters.Update();
            Check(actors[0].Character.Alpha == .35f && !nativeParameters.HasRemoteValue(first, ActorParameterChannel.Opacity) &&
                Opacity(first, .2f), "a same-pointer redraw drops the old opacity owner without restoring its baseline");
            nativeParameters.Reset(first, ActorParameterChannel.Opacity);
            Check(actors[0].Character.Alpha == .35f, "reset restores only the current renderer's own baseline");
            Check(Opacity(first, .3f), "the refreshed renderer remains editable before retirement");
            allocator.BattleCharas[0].BattleChara = null;
            driver.Update(null);
            Check(driver.TracksRemotePresentation(first) && !driver.IsReady(first) && !driver.TryApply(first, root),
                "temporary local-index loss preserves the binding without permitting writes");
            allocator.BattleCharas[0].BattleChara = &actors[0];
            driver.Update(null);
            bool sceneAvailable = true;
            using var gaze = new GposeActorGazeDriver(null!, client, Service<ITargetManager>((_, _) => null), objects,
                TestGame.CreateLog(), null!, () => null, modelReadyFixture: address => address != 0)
            {
                ReadReadyRemoteTarget = driver.ReadReadyRemoteTarget,
                IsSceneAvailable = () => sceneAvailable,
            };
            var setter = typeof(GposeActorGazeDriver).GetField("applyLookAt", open)!;
            setter.SetValue(gaze, typeof(RoomNativeIdentityProbe).GetMethod(nameof(WriteFixtureGaze),
                BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate(setter.FieldType));
            gazeWrites = 0;
            var gazePose = new ActorGazePose
            {
                Channels = 2, HeadEnabled = true, HeadNativeMode = 1, HeadNativeTargetId = second.GameObjectId,
            };
            Check(gaze.TryApplyRemote(first, gazePose, driver.ResolveRemotePlaybackActor, rebindTargets: false) && gazeWrites == 1,
                "remote gaze resolves the exact ready caster and linked target");
            table.Objects.IndexSorted[slot] = default;
            gaze.Update();
            Check(gazeWrites == 1, "a missing global registration suspends gaze without a replacement write");
            table.Objects.IndexSorted[slot] = &actors[0].Character.GameObject;
            gaze.Update();
            Check(gazeWrites == 2, "the same manifest resumes gaze after registration");
            sceneAvailable = false;
            gaze.Update();
            Check(!gaze.TryRead(first, out _) &&
                !gaze.TryApplyRemote(first, gazePose, driver.ResolveRemotePlaybackActor, rebindTargets: false) &&
                gazeWrites == 2, "loading blocks capture and writes through the native controller");
            sceneAvailable = true;

            var effects = new TestGame();
            using var effectEditor = effects.CreateEditor(useLiveVfx: true);
            var effectDriver = effects.LiveVfx!;
            driver.ReleaseRemoteEffects = effectDriver.ReleaseRemotePresentationEffects;
            var cue = new ActorVfxEventKeyframe
            {
                Id = "linked-fixture", ResourcePath = "vfx/eff/test.avfx", TargetMode = ActorVfxTargetMode.CurrentTarget,
            };
            Check(effectDriver.TryPlayMirror(first, second, cue) && effectDriver.TryPlayMirror(second, first, cue) &&
                effectDriver.TryPlayMirror(second, second, cue) && effects.SceneFrames.Count == 3,
                "mirror VFX are independent for each caster and recipient");
            driver.Delete(first);
            Check(deletes == 1 && !driver.TracksRemotePresentation(first) && driver.IsReady(second),
                "removal reclaims only its exact allocation and preserves the other role");
            Check(effects.SceneFrames.Count == 1, "retiring a remote carrier removes its incoming and outgoing VFX");
            var replacement = AllocateMirror(new(7, 8, 9));
            table.Objects.IndexSorted[slot] = &actors[0].Character.GameObject;
            driver.Update(null);
            driver.Update(null);
            Check(allocations == 3 && driver.IsReady(replacement) && replacement.NativeAddress == first.NativeAddress &&
                replacement.GameObjectId == first.GameObjectId && replacement.LocalEntityGeneration != first.LocalEntityGeneration,
                "SDK reuses the address and full ID with a separate carrier generation");
            Check(!nativeAppearance.TryRead(first, out _) && nativeAppearance.TryRead(replacement, out _) &&
                driver.ReadRemoteNameplate(first) == null, "retired appearance jobs and nameplate controls cannot resolve a reused slot");
            actors[0].Character.Alpha = .3f;
            nativeParameters.Update();
            Check(actors[0].Character.Alpha == .3f && !Opacity(first, .8f),
                "the old generation cannot restore or write opacity into a reused native slot");
            actors[0].Character.Alpha = .65f;
            Check(Opacity(replacement, .5f), "the replacement generation owns its own parameter baseline");
            nativeParameters.Reset(first, ActorParameterChannel.Opacity);
            Check(actors[0].Character.Alpha == .5f, "a stale explicit reset cannot remove the replacement's override");
            nativeParameters.ResetAllExcept([first, second]);
            Check(actors[0].Character.Alpha == .65f && actors[1].Character.Alpha == .45f,
                "bulk preservation is generation-aware while the unrelated carrier keeps its opacity");
            gaze.Update();
            gaze.Reset(first);
            Check(gazeWrites == 2, "a stale gaze update and reset cannot write into the reused caster");
            Check(gaze.TryApplyRemote(replacement, gazePose, driver.ResolveRemotePlaybackActor, rebindTargets: false) &&
                gazeWrites == 3, "the new generation gets its own gaze state");
            Check(effectDriver.TryPlayMirror(second, replacement, cue), "the new generation accepts its own linked VFX");
            effectDriver.ReleaseRemotePresentationEffects(first);
            Check(effects.SceneFrames.Count == 2, "retiring an old generation cannot remove the new recipient's VFX");
            driver.Delete(second);
            var targetReplacement = AllocateMirror(new(12, 3, 5));
            table.Objects.IndexSorted[slot + 1] = &actors[1].Character.GameObject;
            driver.Update(null);
            driver.Update(null);
            Check(driver.IsReady(targetReplacement) && targetReplacement.GameObjectId == second.GameObjectId &&
                !gaze.TryApplyRemote(replacement, gazePose, driver.ResolveRemotePlaybackActor, rebindTargets: false),
                "a native target reusing a room role's old ID is refused until the room rebinds");
            Check(gaze.TryApplyRemote(replacement, gazePose, driver.ResolveRemotePlaybackActor, rebindTargets: true),
                "a validated room target change reactivates gaze at the new generation");
            gaze.Reset(replacement);
            targetReplacement = CheckAbsoluteGazePlayback(gaze, replacement, targetReplacement);
            CheckNativeMirrorGazeCapture(ActorResolver.Snapshot(sourceUser));

            Check(driver.OwnsRemoteInteractionAddress(replacement.NativeAddress) &&
                driver.OwnsRemoteInteractionId(replacement.GameObjectId) &&
                !driver.OwnsRemoteInteractionAddress(sourceUser.Address) &&
                !driver.OwnsRemoteInteractionId(sourceUser.GameObjectId), "interaction ownership excludes the local player");
            driver.ReleaseRemoteEffects = null;
            gaze.Reset(replacement);
            deferCarrierDeletion = true;
            try { driver.Delete(replacement); }
            finally { deferCarrierDeletion = false; }
            Check(!driver.TracksRemotePresentation(replacement) &&
                driver.OwnsRemoteInteractionAddress(replacement.NativeAddress) &&
                driver.OwnsRemoteInteractionId(replacement.GameObjectId) && driver.IsReady(targetReplacement),
                "a retiring carrier still registered by the game stays protected without keeping the playback lease");

            var retiring = &actors[0].Character.GameObject;
            var oldBase = retiring->BaseId;
            ++retiring->BaseId;
            Check(retiring->GetGameObjectId().Id == replacement.GameObjectId &&
                !driver.OwnsRemoteInteractionAddress(replacement.NativeAddress) &&
                !driver.OwnsRemoteInteractionId(replacement.GameObjectId) &&
                driver.OwnsRemoteInteractionId(targetReplacement.GameObjectId),
                "a different occupant at the same address and full ID does not inherit the retiring actor's protection");
            retiring->BaseId = oldBase;
            Check(driver.ReleaseForSceneLoad() && !driver.OwnsRemoteInteractionId(replacement.GameObjectId) &&
                !driver.OwnsRemoteInteractionAddress(replacement.NativeAddress),
                "confirmed deletion clears the retiring carrier's protection");
            if (lifecycleRelay != null)
            {
                CheckRemoteRoomLifecycle(lifecycleRelay, driver, AllocateMirror);
                CheckBidirectionalNativeRoom(lifecycleRelay, driver);
                if (mountSqpack != null)
                {
                    using var gameData = new Lumina.GameData(mountSqpack, new()
                    {
                        CacheFileResources = false,
                        DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified,
                    });
                    var interaction = new FixtureInteractions();
                    using var automatic = new LocalRoomEntityDriver(client, objects, conditions, framework, new FixtureDataManager(gameData),
                        TestGame.CreateLog(), new TargetSlots(), interaction);
                    typeof(LocalRoomEntityDriver).GetField("nextRegistrationRead", open)!.SetValue(automatic, long.MaxValue);
                    CheckAutomaticNativeRoom(lifecycleRelay, automatic, interaction, &source.Character, gameData);
                }
            }

            bool Opacity(ActorBinding binding, float amount) => nativeParameters.TryApplyRemote(binding,
                new() { Channel = ActorParameterChannel.Opacity, Value = new(amount, 0, 0) });

            void CheckNativeMirrorGazeCapture(ActorBinding caster)
            {
                using var native = new GposeActorGazeDriver(null!, client, Service<ITargetManager>((_, _) => null), objects,
                    TestGame.CreateLog(), null!, () => null, modelReadyFixture: address => address != 0)
                { ReadReadyRemoteTarget = driver.ReadReadyRemoteTarget };
                setter.SetValue(native, typeof(RoomNativeIdentityProbe).GetMethod(nameof(WriteFixtureGaze),
                    BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate(setter.FieldType));
                var game = new TestGame();
                game.Roots[caster.GameObjectId] = Vector3.Zero;
                game.Rotations[caster.GameObjectId] = 0f;
                using var editor = game.CreateEditor(gaze: native);
                var actor = editor.AddActorWorkspaceEntry(caster);
                editor.LocalMirrorPlayerSource = actor;
                using var source = new AaaMirrorActorSource(editor, actor,
                    _ => throw new InvalidOperationException("Applied native mirror XYZ must not bind a role."));
                var profile = AaaMirrorPayloads.Profile(Guid.NewGuid(), "fixture-layout", "rig", [],
                    new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
                var request = new ActorGazePose
                {
                    TorsoEnabled = true, TorsoNativeMode = 3, TorsoTarget = new(1, 2, 3),
                    HeadEnabled = true, HeadNativeMode = 3, HeadTarget = new(4, 5, 6),
                    EyesEnabled = true, EyesNativeMode = 3, EyesTarget = new(7, 8, 9),
                };
                try
                {
                    Check(native.TryApplyLive(caster, request), "the existing panel driver applies all three native mirror channels");
                    Check(source.TryCaptureFrame(profile, poseMode: false, out var frame) &&
                        frame.Bones.Count == 0 && frame.IkTargets.Count == 0,
                        "ordinary native mirror gaze has no shared bone or IK data");
                    Check(frame!.Effects.GetProperty("Gaze").EnumerateArray().All(channel =>
                        !channel.TryGetProperty("TargetRole", out _) && !channel.TryGetProperty("FallbackPosition", out _)),
                        "live gaze omits target identities and fallback coordinates");
                    var channels = AaaMirrorPayloads.ReadFrame(profile, frame, profile.RigId).Gaze;
                    var controller = &((Character*)caster.NativeAddress)->LookAt.Controller;
                    Check(channels.Count == 3 && channels.All(channel =>
                    {
                        var applied = Unsafe.As<CharacterLookAtTargetParam, Gaze>(
                            ref controller->Params[(int)channel.Channel].TargetParam);
                        return channel.Enabled && channel.NativeMode == 3 && channel.NativeTargetId == 0 &&
                            channel.Target == applied.Pos;
                    }), "every transmitted native mirror XYZ exactly matches the existing setter readback");
                }
                finally { native.Reset(caster); }
            }

            ActorBinding CheckAbsoluteGazePlayback(GposeActorGazeDriver nativeGaze, ActorBinding caster, ActorBinding recipient)
            {
                // The allocator fixture reuses its buffers without the game's native LookAt initialization.
                ((Character*)caster.NativeAddress)->LookAt.Controller.Params[1].TargetParam = default;
                var game = new TestGame { ModelsReady = true, NetworkFixture = true };
                game.OwnForNetworkTest(caster.GameObjectId);
                using var editor = game.CreateEditor(gaze: nativeGaze);
                editor.LocalRoomEntities = driver;
                var actor = editor.AddActorWorkspaceEntry(caster);
                var target = new AaaMirrorActorTarget(editor, actor, () => "rig",
                    _ => throw new InvalidOperationException("Gaze playback must not bind a role."));
                var profile = AaaMirrorPayloads.Profile(Guid.NewGuid(), "fixture-layout", "rig", [],
                    new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
                var torso = new AaaGaze(ActorGazeChannel.Torso, true, new(15, 16, 17), 3, null, false);
                var headPoint = new Vector3(12, 9, 8);
                var head = new AaaGaze(ActorGazeChannel.Head, true, Vector3.Zero, 1, Guid.NewGuid(), false)
                    { FallbackPosition = headPoint };
                try
                {
                    var numericHead = new AaaGaze(ActorGazeChannel.Head, true, headPoint, 3, null, false);
                    Check(target.TryBeginProfile(profile, 1) && Apply(1, torso, numericHead) &&
                        Read(1).Pos == headPoint && (uint)Read(1).Mode == 3 && Read(0).Pos == torso.Position,
                        "the native receiver uses the panel head point alongside the independent torso");
                    Check(Apply(2, torso) && (uint)Read(1).Mode == 0 && Read(0).Pos == torso.Position,
                        "dropping the head channel leaves the independent torso in control");

                    driver.Delete(recipient);
                    Check(Apply(3, torso, numericHead) && Read(1).Pos == headPoint && Read(0).Pos == torso.Position,
                        "deleting a local actor does not change the transmitted coordinates");
                    Check(Apply(4, torso, head) && (uint)Read(1).Mode == 0,
                        "a legacy object request releases the head even when it advertises an estimated point");
                    var newRecipient = AllocateMirror(new(23, 3, 5));
                    testTable->Objects.IndexSorted[newRecipient.ObjectIndex] = &actors[1].Character.GameObject;
                    driver.Update(null);
                    driver.Update(null);
                    Check(newRecipient.GameObjectId == recipient.GameObjectId && newRecipient.NativeAddress == recipient.NativeAddress &&
                        newRecipient.LocalEntityGeneration != recipient.LocalEntityGeneration &&
                        Apply(5, torso, new(ActorGazeChannel.Head, true, headPoint, 3, null, false)) &&
                        Read(1).Pos == headPoint && Read(0).Pos == torso.Position,
                        "a new snapshot retains the same head and torso values after the object slot is reused");
                    return newRecipient;
                }
                finally { target.Release(); }

                bool Apply(long sequence, params AaaGaze[] channels) => target.TryApplyBufferedFrame(
                    AaaMirrorPayloads.Frame(profile, new() { Position = new(7, 8, 9) }, [], new(true, [], null, null, channels)),
                    null, 0, sequence);

                Gaze Read(int index)
                {
                    var native = (Character*)caster.NativeAddress;
                    return Unsafe.As<CharacterLookAtTargetParam, Gaze>(ref native->LookAt.Controller.Params[index].TargetParam);
                }
            }
        }
        finally
        {
            testCarriers = null;
            testTable = null;
            foreach (var entry in entries) entry.Address.Value = 0;
        }

        static bool IsSelectable(BattleChara* actor) =>
            (actor->Character.GameObject.TargetableStatus & ObjectTargetableFlags.IsTargetable) != 0;

        static ICharacter? ReadObject(int index)
        {
            var native = testTable->Objects.IndexSorted[index].Value;
            return native == null ? null : Wrap((nint)native);
        }

        static void CheckRemoteNameplates(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second, BattleChara* actors)
        {
            var monster = &actors[1].Character;
            monster->ModelContainer.ModelCharaId = 999;
            NamePlateNumberArray number = default;
            number.ActiveNamePlateCount = 4;
            for (int index = 0; index < number.ActiveNamePlateCount; index++)
            {
                number.ObjectData[index].NamePlateObjectIndex = index;
                number.ObjectData[index].DrawFlags = 0x60;
                number.ObjectData[index].VisibilityFlags = 0x3;
                number.ObjectData[index].GaugeFillPercentage = 76;
            }
            var other = new BattleChara();
            other.Character.GameObject.ObjectIndex = 199;
            other.Character.GameObject.EntityId = monster->GameObject.EntityId;
            other.Character.GameObject.VirtualTable = monster->GameObject.VirtualTable;

            var amount = (nint)(&number);
            var context = Service<INamePlateUpdateContext>((method, _) => method switch
            {
                "get_NumberArrayDataEntryAddress" => (object)amount,
                "get_ActiveNamePlateCount" => 4,
                _ => throw new InvalidOperationException(method)
            });
            INamePlateGui.OnPlateUpdateDelegate? update = null;
            int redraws = 0;
            var gui = Service<INamePlateGui>((method, args) =>
            {
                if (method == "add_OnDataUpdate") update += (INamePlateGui.OnPlateUpdateDelegate)args[0]!;
                else if (method == "remove_OnDataUpdate") update -= (INamePlateGui.OnPlateUpdateDelegate)args[0]!;
                else if (method == "RequestRedraw") redraws++;
                else throw new InvalidOperationException(method);
                return null;
            });
            driver.AttachRemoteNameplates(gui);
            var stockLevel = new SeString(new TextPayload("Lv. 31"));
            var playerPlate = Plate(0, Wrap(first.NativeAddress), first.GameObjectId);
            var monsterPlate = Plate(1, Wrap(second.NativeAddress), second.GameObjectId);
            var sameEntity = Plate(2, Wrap((nint)(&other.Character)), other.Character.GameObject.GetGameObjectId().Id);
            var stale = Plate(3, Wrap(second.NativeAddress), first.GameObjectId);
            var handlers = new[] { playerPlate, monsterPlate, sameEntity, stale };
            update!(context, handlers);
            Check(monsterPlate.GetFieldAsString(NamePlateStringField.Name) == "同名镜像" &&
                monsterPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == "" &&
                monsterPlate.NameIconId == -1 && (number.ObjectData[1].DrawFlags & 0x20) == 0 &&
                (number.ObjectData[1].VisibilityFlags & 0x2) == 0 && number.ObjectData[1].UpdateFlags == 1,
                "default monster plate displays the mirror name with level, icon, and HP hidden");
            Check(playerPlate.NameIconId == -1 && playerPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == "" &&
                (number.ObjectData[0].DrawFlags & 0x20) == 0 && (number.ObjectData[0].VisibilityFlags & 0x2) == 0 &&
                sameEntity.NameIconId == 104 && stale.NameIconId == 104 &&
                number.ObjectData[2].UpdateFlags == 0 && number.ObjectData[3].UpdateFlags == 0 &&
                sameEntity.GetFieldAsString(NamePlateStringField.Name) == "原版铭牌",
                "full identity keeps ordinary units, shared-EntityId rows, and stale handlers untouched");
            Check(monsterPlate.MarkerIconId == 300 && (number.ObjectData[1].DrawFlags & 0x40) != 0 &&
                number.ObjectData[1].GaugeFillPercentage == 76,
                "monster overrides preserve marker, attack cursor, and gauge value");

            const uint stockColor = 0xFFEEEEEE, red = 0xFF4646FF;
            number.ObjectData[0].NameTextColor = stockColor;
            number.ObjectData[1].NameTextColor = stockColor;
            number.ObjectData[2].NameTextColor = stockColor;
            int redrawsBeforeMark = redraws;
            driver.SetRoomPeerRedNames([first.LocalEntityGeneration]);
            driver.SetRoomPeerRedNames([first.LocalEntityGeneration]);
            Check(redraws == redrawsBeforeMark + 1, "changed peer status requests exactly one nameplate refresh");
            update!(context, handlers);
            Check(number.ObjectData[0].NameTextColor == red && (number.ObjectData[0].UpdateFlags & 2) != 0 &&
                number.ObjectData[1].NameTextColor == stockColor && number.ObjectData[2].NameTextColor == stockColor &&
                !actors[0].Character.CharacterData.IsHostile, "peer red name applies only to the named presentation, without native hostility");
            driver.SetRoomPeerRedNames([]);
            update!(context, handlers);
            Check(number.ObjectData[0].NameTextColor == stockColor, "clearing peer status restores the renderer's name color");

            Check(driver.SetRemoteNameplate(first, new(Alias: "换模别名")) &&
                driver.SetRemoteNameplate(first, new(ShowHp: true)), "rename and HP can be edited independently");
            Check(Task.Run(() => driver.ReadRemoteNameplate(first)).GetAwaiter().GetResult() is
                { Alias: "换模别名", ShowLevel: false, ShowIcon: false, ShowHp: true },
                "the ImGui thread can read a nameplate snapshot without native memory access");
            actors[0].Character.ModelContainer.ModelCharaId = 998;
            driver.Update(null);
            update(context, handlers);
            Check(driver.ReadRemoteNameplate(first) is { Alias: "换模别名", ShowLevel: false, ShowIcon: false, ShowHp: true } &&
                playerPlate.GetFieldAsString(NamePlateStringField.Name) == "换模别名" && playerPlate.NameIconId == -1 &&
                playerPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == "",
                "player-to-monster keeps level and icon hidden and preserves the alias and explicit HP choice");
            actors[0].Character.ModelContainer.ModelCharaId = 0;
            driver.Update(null);
            playerPlate.NameIconId = 105;
            update(context, handlers);
            Check(driver.ReadRemoteNameplate(first) is { Alias: "换模别名", ShowLevel: false, ShowIcon: false, ShowHp: true } &&
                playerPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == "" &&
                playerPlate.NameIconId == -1 && playerPlate.GetFieldAsString(NamePlateStringField.Name) == "换模别名",
                "monster-to-player keeps level and icon hidden without changing the retained alias or HP choice");

            var utf8Alias = string.Concat(Enumerable.Repeat("魔🦋", 14));
            Check(driver.SetRemoteNameplate(second, new(utf8Alias, true, true, true)), "apply remote nameplate settings");
            update(context, handlers);
            string alias = driver.ReadRemoteName(second, "");
            string nativeName = Encoding.UTF8.GetString(monster->GameObject.Name[..monster->GameObject.Name.IndexOf((byte)0)]);
            Check(alias == nativeName && alias == monsterPlate.GetFieldAsString(NamePlateStringField.Name) &&
                Encoding.UTF8.GetByteCount(alias) <= 63 && !alias.Contains('\uFFFD') &&
                monsterPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == stockLevel.TextValue &&
                monsterPlate.NameIconId == 104 && (number.ObjectData[1].DrawFlags & 0x20) != 0 &&
                (number.ObjectData[1].VisibilityFlags & 0x2) != 0,
                "custom alias fits the native name and level, icon, and HP can independently return");
            Check(driver.SetRemoteNameplate(second, new(alias, false, false, true)), "hide level and icon again");
            update(context, handlers);
            monster->ModelContainer.ModelCharaId = 1001;
            stockLevel = new SeString(new TextPayload("Lv. 56"));
            Check(driver.SetRemoteNameplate(second, new(alias, true, true, true)), "show settings after model change");
            update(context, handlers);
            Check(monsterPlate.GetFieldAsString(NamePlateStringField.LevelPrefix) == "Lv. 56" &&
                monsterPlate.NameIconId == -1 && monsterPlate.GetFieldAsString(NamePlateStringField.Name) == alias,
                "model change keeps the alias and restores the new level without borrowing the old icon");
            monsterPlate.NameIconId = 107;
            Check(driver.SetRemoteNameplate(second, new(ShowIcon: false)), "hide the current renderer's icon");
            update(context, handlers);
            long? priorRevision = driver.ReadRemoteModelRevision(second);
            driver.IsRemoteAppearanceRedrawing = binding => binding.LocalEntityGeneration == second.LocalEntityGeneration;
            driver.Update(null);
            driver.IsRemoteAppearanceRedrawing = null;
            driver.Update(null);
            Check(driver.ReadRemoteModelRevision(second) == priorRevision + 1 &&
                driver.SetRemoteNameplate(second, new(ShowIcon: true)), "restore icon visibility on the same-pointer renderer redraw");
            update(context, handlers);
            Check(monsterPlate.NameIconId == -1 && monsterPlate.GetFieldAsString(NamePlateStringField.Name) == alias,
                "a same-pointer redraw does not restore the previous renderer's cached icon");
            monsterPlate.NameIconId = 108;
            update(context, handlers);
            Check(monsterPlate.NameIconId == 108, "the new renderer's native icon remains visible when it arrives");
            driver.SetRemoteName(second, "来源名称改动");
            driver.SetRemotePresentationVisibility(second, false);
            number.ObjectData[1].UpdateFlags = 0;
            update(context, handlers);
            Check((monster->GameObject.RenderFlags & VisibilityFlags.Nameplate) != 0 &&
                number.ObjectData[1].UpdateFlags == 0, "hiding the remote mirror also suppresses its native nameplate");
            driver.SetRemotePresentationVisibility(second, true);
            driver.SetRemoteNameplate(second, new("", false, false, false));
            update(context, handlers);
            Check(monsterPlate.GetFieldAsString(NamePlateStringField.Name) == "来源名称改动",
                "clearing the alias restores the latest room name");
            driver.AttachRemoteNameplates(null);

            INamePlateUpdateHandler Plate(int index, IGameObject actor, ulong id)
            {
                string name = "原版铭牌", level = "Lv. 31";
                int icon = 104;
                var info = Service<INamePlateInfoView>((method, _) =>
                    method == "get_LevelText" ? stockLevel : throw new InvalidOperationException(method));
                return Service<INamePlateUpdateHandler>((method, args) =>
                {
                    switch (method)
                    {
                        case "get_ArrayIndex": return index;
                        case "get_NamePlateIndex": return index;
                        case "get_GameObject": return actor;
                        case "get_GameObjectId": return id;
                        case "get_InfoView": return info;
                        case "get_NameIconId": return icon;
                        case "get_MarkerIconId": return 300;
                        case "set_NameIconId": icon = (int)args[0]!; return null;
                        case "GetFieldAsString": return (NamePlateStringField)args[0]! == NamePlateStringField.Name ? name : level;
                        case "RemoveLevelPrefix": level = ""; return null;
                        case "SetField":
                            if (args[0] is NamePlateStringField.Name) name = (string)args[1]!;
                            else level = ((SeString)args[1]!).TextValue;
                            return null;
                        default: throw new InvalidOperationException(method);
                    }
                });
            }

        }

        static T Service<T>(Func<string, object?[], object?> call) where T : class
        {
            var proxy = DispatchProxy.Create<T, TestGame.GameProxy>();
            ((TestGame.GameProxy)(object)proxy).Call = (method, args) => call(method.Name, args);
            return proxy;
        }

        static void CheckRemotePlayback(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second)
        {
            var game = new TestGame();
            game.OwnForNetworkTest(first.GameObjectId);
            game.OwnForNetworkTest(second.GameObjectId);
            var applied = new Dictionary<ulong, int>();
            ulong redrawing = 0;
            int appearanceResets = 0;
            var appearance = Service<IActorAppearanceDriver>((method, args) =>
            {
                switch (method)
                {
                    case "TryApply":
                        var id = ((ActorBinding)args[0]!).GameObjectId;
                        if (applied.ContainsKey(id)) redrawing = id;
                        applied[id] = ((ActorAppearance)args[1]!).ModelCharaId;
                        return true;
                    case "IsRedrawing":
                        return ((ActorBinding)args[0]!).GameObjectId == redrawing;
                    case "IsModelAvailable":
                    case "TrySetVisible":
                        return true;
                    case "Reset":
                        appearanceResets++;
                        return null;
                    default:
                        return method.StartsWith("Try", StringComparison.Ordinal) ? false : null;
                }
            });
            using var editor = game.CreateEditor(spawn: Service<IActorSpawnDriver>((method, _) =>
                method.StartsWith("get_", StringComparison.Ordinal) || method is "Owns" or "IsReady" ? false : null),
                appearance: appearance);
            editor.LocalRoomEntities = driver;
            var firstActor = editor.AddActorWorkspaceEntry(first);
            var secondActor = editor.AddActorWorkspaceEntry(second);
            var body = new ActorBoneId("j_kubi", 0, ActorBoneSlot.Character);
            var jaw = new ActorBoneId("j_f_ago", 1, ActorBoneSlot.Character);
            var hip = new ActorBoneId("n_hara", 0, ActorBoneSlot.Character);
            var neutral = new ActorBoneAdjustment(Vector3.Zero, Quaternion.Identity, Vector3.One);
            var targetAxes = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
            bool replacementRig = false, mismatchedAncestry = false;
            long firstRigInstance = 1;
            ActorBonePreview[] published = [];
            bool remoteWorld = false;
            var skeleton = Service<IActorBoneDriver>((method, args) =>
            {
                switch (method)
                {
                    case "TryRead":
                    case "TryReadUnmodified":
                        args[2] = neutral;
                        return true;
                    case "TryReadRest":
                        args[2] = args[1];
                        args[3] = neutral;
                        return true;
                    case "TryReadBoneRigIdentity":
                        args[2] = new ActorBoneRigIdentity(new IntPtr(90), new IntPtr(92))
                        {
                            Instance = ((ActorBinding)args[0]!).LocalEntityGeneration == first.LocalEntityGeneration
                                ? firstRigInstance : 1
                        };
                        return true;
                    case "ReadRemoteBoneRest":
                        if (args[1] is not ActorBoneId requested || requested != body) return null;
                        bool changed = replacementRig &&
                            ((ActorBinding)args[0]!).LocalEntityGeneration == first.LocalEntityGeneration;
                        var rest = new ActorBoneAdjustment(changed ? new Vector3(0, 2, 0) : Vector3.UnitY,
                            changed ? targetAxes : Quaternion.Identity, Vector3.One);
                        return new RemoteBoneRest(body, rest, rest,
                            [body.Name, changed && mismatchedAncestry ? "different-parent" : hip.Name], changed ? 2 : 1);
                    case "TryReadFaceExpressionRace":
                    case "get_AllowWorldPreview":
                    case "get_IsGPose":
                    case "get_ReportsEvaluatedPoseSamples":
                        return false;
                    case "get_SceneTerritory":
                        return 133u;
                    case "ListBones":
                        return new[] { body, jaw };
                    case "ReadPositionIkRig":
                        return new BodyIkRig(
                            [new(hip, -1, Vector3.Zero, Quaternion.Identity, Vector3.One, 1.5f),
                                new(body, 0, Vector3.UnitY, Quaternion.Identity, Vector3.One, 1.5f)],
                            new Dictionary<BodyEffector, int> { [new(body.Name)] = 1 }, 0, Matrix4x4.Identity);
                    case "PublishWorldRemotePose":
                    case "Publish":
                        remoteWorld = method == "PublishWorldRemotePose";
                        published = (ActorBonePreview[])args[0]!;
                        return null;
                    default:
                        return null;
                }
            });
            editor.AttachActorBoneDriver(skeleton);
            Check(!editor.OwnsMirrorVirtualActor(firstActor) && !editor.OwnsMirrorVirtualActor(secondActor),
                "native pose regression fixture cannot use Brio actor ownership");
            var root = new ActorRootKeyframe { Position = new(8, 2, 3), Rotation = .5f };
            var effects = new AaaLiveEffects(true, [], null, null, [])
            {
                FaceControls = [new(ActorFaceControl.JawOpen, .6f)]
            };
            var boneEdit = new ActorBoneAdjustment(new Vector3(.01f, .02f, 0), null, null);
            var pose = new AaaPoseEdits(new Dictionary<ActorBoneId, ActorBoneAdjustment> { [body] = boneEdit },
                new Dictionary<ActorBoneId, Vector3>());
            var firstRole = Guid.NewGuid();
            var secondRole = Guid.NewGuid();
            const string rig = "fixture-rig";
            string readyRig = "";
            var firstTarget = new AaaMirrorActorTarget(editor, firstActor, () => readyRig, _ => null);
            var secondTarget = new AaaMirrorActorTarget(editor, secondActor, () => rig, _ => null);
            MirrorActorProfile Profile(Guid role, uint model, Races race = Races.Hyur) =>
                AaaMirrorPayloads.Profile(role, "fixture-layout", rig, [body],
                    new() { Character = new AnamnesisCharaFile { Race = race, ModelType = model } });
            MirrorActorFrame Frame(MirrorActorProfile profile) =>
                AaaMirrorPayloads.Frame(profile, root, [], effects, poseMode: true, hasBoneEdits: true, () => pose);

            var profile = Profile(firstRole, 0);
            var otherProfile = Profile(secondRole, 17);
            Check(firstTarget.TryBeginProfile(profile, 1) && secondTarget.TryBeginProfile(otherProfile, 1),
                "two native actors accept independent appearances");
            var frame = Frame(profile);
            Check(firstTarget.TryApplyBufferedFrame(frame, null, 0, 1) && !published.Any(item => item.Bone == body),
                "an unavailable native rig does not receive unmatched transforms");
            readyRig = rig;
            Check(firstTarget.TryApplyBufferedFrame(frame, null, 0, 1) &&
                secondTarget.TryApplyBufferedFrame(Frame(otherProfile), null, 0, 1) &&
                remoteWorld && published.Count(item => item.Bone == body) == 2 &&
                published.Count(item => item.Bone == jaw) == 2 &&
                published.Where(item => item.Bone == body).All(item => item.Value == boneEdit),
                "the same frame retries after the rig is ready and delivers world bone and face overrides per role");
            Check(published.Select(item => item.Actor.LocalEntityGeneration).Distinct().Count() == 2,
                "same-name carriers preserve separate pose ownership");
            var ikPose = pose with { IkTargets = new Dictionary<ActorBoneId, Vector3> { [body] = new(.12f, .98f, 0) } };
            var ikFrame = AaaMirrorPayloads.Frame(profile, root, [], effects, poseMode: true, hasBoneEdits: true, () => ikPose);
            Check(firstTarget.TryApplyBufferedFrame(ikFrame, null, 0, 2) &&
                published.Any(item => item.Actor.LocalEntityGeneration == first.LocalEntityGeneration &&
                    item.Bone == hip && item.Value.Rotation.HasValue) &&
                !published.Any(item => item.Actor.LocalEntityGeneration == second.LocalEntityGeneration && item.Bone == hip),
                "native role IK is solved and published only for its own carrier");
            replacementRig = true;
            readyRig = "replacement-local-rig";
            firstRigInstance++;
            var expectedFk = new Vector3(0, 2, 0) + Vector3.Transform((boneEdit.Position!.Value - Vector3.UnitY) * 2, targetAxes);
            var expectedIk = new Vector3(0, 2, 0) + Vector3.Transform((ikPose.IkTargets[body] - Vector3.UnitY) * 2, targetAxes);
            Check(firstTarget.TryApplyBufferedFrame(ikFrame, null, 0, 3) &&
                editor.ReadRoomActorFrame(firstActor) is { } retargeted && retargeted.RigMatches &&
                Vector3.Distance(retargeted.Bones[body].Position!.Value, expectedFk) < .0001f &&
                Vector3.Distance(retargeted.IkTargets[body], expectedIk) < .0001f &&
                editor.ReadRoomActorFrame(secondActor)?.Bones[body] == boneEdit,
                "a renderer replacement remaps FK and IK from verified reference poses without changing another role");
            var offsetFrame = AaaMirrorPayloads.Frame(profile, root, [], effects, poseMode: true, hasBoneEdits: true,
                () => pose with { BoneOffsets = true });
            Check(firstTarget.TryApplyBufferedFrame(offsetFrame, null, 0, 4) &&
                editor.ReadRoomActorFrame(firstActor) is { BoneOffsets: true } offsets &&
                Vector3.Distance(offsets.Bones[body].Position!.Value, Vector3.Transform(boneEdit.Position.Value * 2, targetAxes)) < .0001f,
                "retargeted additive input remains a relative offset over destination animation");
            readyRig = rig;
            firstRigInstance++;
            Check(firstTarget.TryApplyBufferedFrame(ikFrame, null, 0, 5) &&
                editor.ReadRoomActorFrame(firstActor) is { RigMatches: true } sameSchema &&
                Vector3.Distance(sameSchema.Bones[body].Position!.Value, expectedFk) < .0001f &&
                Vector3.Distance(sameSchema.IkTargets[body], expectedIk) < .0001f,
                "a replacement with the same schema still uses the verified original rest proportions");
            mismatchedAncestry = true;
            firstRigInstance++;
            Check(firstTarget.TryApplyBufferedFrame(ikFrame, null, 0, 6) &&
                editor.ReadRoomActorFrame(firstActor) is { RigMatches: false } incompatible &&
                incompatible.Bones.Count == 0 && incompatible.IkTargets.Count == 0 &&
                incompatible.Root.Position == root.Position && incompatible.FaceControls.Count == 1,
                "incompatible bone ancestry drops FK and IK while preserving root and face");

            long revision = 1;
            mismatchedAncestry = false;
            readyRig = "replacement-local-rig";
            firstRigInstance++;
            profile = profile with { Bones = [new(hip.Name, hip.Partial, (MirrorBoneSlot)hip.Slot), profile.Bones[0]] };
            Check(firstTarget.TryBeginProfile(profile, ++revision) && firstTarget.IsModelReady(revision),
                "a remote wire bone index change does not redraw an unchanged appearance");
            Check(ApplyReindexedPose() && HasRetargetedPose(),
                "a new wire bone index map preserves verified rest transforms for FK and IK");

            profile = AaaMirrorPayloads.Profile(firstRole, "fixture-layout", rig, [hip, body], new()
            {
                Character = new AnamnesisCharaFile { Race = Races.Hyur },
                Shaders = new ModelShaderOverride { HairColor = Vector3.One }
            });
            Check(firstTarget.TryBeginProfile(profile, ++revision), "accept a shader-only appearance revision");
            redrawing = 0;
            firstRigInstance++;
            Check(ApplyReindexedPose() && HasRetargetedPose(),
                "a shader-only revision preserves the original reference proportions when the destination differs");

            profile = Profile(firstRole, 0, Races.Elezen);
            Check(firstTarget.TryBeginProfile(profile, ++revision), "accept a source race revision with the same wire schema");
            redrawing = 0;
            firstRigInstance++;
            Check(ApplyReindexedPose() && editor.ReadRoomActorFrame(firstActor) is { RigMatches: false } unverified &&
                unverified.Bones.Count == 0 && unverified.IkTargets.Count == 0 && unverified.FaceControls.Count == 1,
                "a source race change cannot reuse references from different proportions with the same wire schema");

            bool ApplyReindexedPose() => firstTarget.IsModelReady(revision) && firstTarget.TryApplyBufferedFrame(
                AaaMirrorPayloads.Frame(profile, root, [], effects, poseMode: true, hasBoneEdits: true, () => ikPose), null, 0, revision);

            bool HasRetargetedPose() => editor.ReadRoomActorFrame(firstActor) is { RigMatches: true } poseFrame &&
                poseFrame.Bones.TryGetValue(body, out var edit) && edit.Position is { } position &&
                Vector3.Distance(position, expectedFk) < .0001f &&
                poseFrame.IkTargets.TryGetValue(body, out var target) && Vector3.Distance(target, expectedIk) < .0001f;

            replacementRig = mismatchedAncestry = false;
            readyRig = rig;
            firstRigInstance++;
            foreach (var (model, race) in new[] { (0u, Races.Hyur), (17u, Races.Hyur), (19u, Races.Hyur), (0u, Races.Hyur) })
            {
                profile = Profile(firstRole, model, race);
                Check(firstTarget.TryBeginProfile(profile, ++revision) && !firstTarget.IsModelReady(revision) &&
                    game.Roots.GetValueOrDefault(first.GameObjectId) == root.Position &&
                    firstTarget.RootWrite.Count != 0 && appearanceResets == 0 &&
                    game.Roots.GetValueOrDefault(second.GameObjectId) == root.Position,
                    "in-place model replacement preserves root and other carriers during redraw");
                redrawing = 0;
                Check(firstTarget.IsModelReady(revision) && firstTarget.TryApplyBufferedFrame(Frame(profile), null, 0, revision) &&
                    applied[first.GameObjectId] == model && applied[second.GameObjectId] == 17 &&
                    published.Any(item => item.Actor.LocalEntityGeneration == first.LocalEntityGeneration && item.Bone == body),
                    "replacement appearance reacquires the existing role's pose");
            }
            firstTarget.Release();
            Check(published.All(item => item.Actor.LocalEntityGeneration == second.LocalEntityGeneration),
                "releasing a native mirror clears only its pose");
            secondTarget.Release();
        }

        static void CheckNativeAnimationVfxMatching(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second)
        {
            const string asset = "vfx/eff/shared_motion_self.avfx";
            var clock = new ManualVfxClock();
            var matcher = new NativeMirrorAnimationVfx(clock);
            var owner = new NativeMirrorAnimationVfx.Owner(first.NativeAddress, first.LocalEntityGeneration,
                driver.ReadRemoteModelRevision(first) ?? throw new InvalidOperationException("No ready mirror renderer"));
            using (matcher.Observe(owner, 100))
            {
                matcher.Created(1, second.NativeAddress, second.NativeAddress, asset);
                matcher.Created(2, first.NativeAddress, second.NativeAddress, asset);
                Check(matcher.MatchEffect(owner, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch, "the native effect scope rejects other casters and linked targets");
                matcher.Created(3, first.NativeAddress, first.NativeAddress, asset);
                matcher.Created(4, first.NativeAddress, first.NativeAddress, asset);
                Check(matcher.MatchEffect(owner, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch, "two indistinguishable native instances are not matched by path");
                matcher.Removed(4);
                Check(matcher.MatchEffect(owner with { RendererRevision = owner.RendererRevision + 1 }, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch &&
                    matcher.MatchEffect(owner with { Generation = owner.Generation + 1 }, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch &&
                    matcher.MatchEffect(owner, asset, 150) == NativeMirrorAnimationVfx.Match.NoMatch,
                    "renderer revision, actor lifetime and source time must all agree");
                Check(matcher.MatchEffect(owner, asset, 110, _ => false) == NativeMirrorAnimationVfx.Match.AwaitingNativeResource,
                    "a unique native effect waits for its resource to activate");
                Check(matcher.MatchEffect(owner, asset, 110, handle => handle == 3) == NativeMirrorAnimationVfx.Match.ReuseNative && matcher.MatchEffect(owner, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch,
                    "an exact observed instance can satisfy one recorded effect");
            }
            matcher.Created(5, first.NativeAddress, first.NativeAddress, asset);
            Check(matcher.MatchEffect(owner, asset, 110) == NativeMirrorAnimationVfx.Match.NoMatch, "native effects outside the mirror animation scope are untouched");
            using (matcher.Observe(owner, 500))
                matcher.Created(5, first.NativeAddress, first.NativeAddress, asset);
            clock.Milliseconds += 101;
            Check(matcher.MatchEffect(owner, asset, 510, _ => false) == NativeMirrorAnimationVfx.Match.NoMatch,
                "an inactive native resource falls back to independent playback after the short wait");

            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            game.OwnForNetworkTest(first.GameObjectId);
            using var editor = game.CreateEditor(useLiveVfx: true);
            editor.LocalRoomEntities = driver;
            game.LiveVfx!.MirrorAnimationVfxFixture = matcher;
            var live = editor.AddActorWorkspaceEntry(first);
            var role = Guid.NewGuid();
            var linkedRole = Guid.NewGuid();
            var target = new AaaMirrorActorTarget(editor, live, () => "rig", id => id == linkedRole ? second : null, id => id == 42);
            game.OnAnimationApplied = (actor, id) =>
            {
                if (id == 42) matcher.Created(6, actor.NativeAddress, actor.NativeAddress, asset);
            };
            var profile = AaaMirrorPayloads.Profile(role, "fixture-layout", "rig", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
            var matched = new AaaActiveVfx("native-self", 0, asset, null) { NativeSelfStartedAtMs = 125 };
            var later = matched with { Instance = "later", NativeSelfStartedAtMs = 250 };
            var linked = new AaaActiveVfx("linked", 0, asset, linkedRole);

            MirrorActorFrame Frame(params AaaActiveVfx[] active) => AaaMirrorPayloads.Frame(profile,
                new() { Position = new(2, 3, 4) }, [new() { ActionTimelineId = 42, Speed = 1 }],
                new AaaLiveEffects(true, [], null, null, []) { ActiveVfx = active },
                animationPhases: [new(0, 42, .04f, false) { NativeStartedAtMs = 100 }]) with { SampleTimeMs = 400 };
            try
            {
                Check(target.TryBeginProfile(profile, 1) && target.TryApplyFrame(Frame(matched), 1),
                    "a finite mirrored animation and its recorded native VFX reach the same snapshot");
                var start = AaaMirrorPayloads.VfxCue(role, 1, matched, true, 1) with { SampleTimeMs = 125 };
                Check(AaaMirrorPayloads.ReadVfxChange(start).Effect.NativeSelfStartedAtMs == 125 &&
                    target.TryApplyCue(start, 1), "a reliable VFX start carries the same native observation time");
                target.Advance();
                target.Advance();
                Check(game.ActionCues.Count == 1 && game.VfxPreviews.Count == 0,
                    "the matched native self effect avoids a second independent preview");
                Check(target.TryApplyFrame(Frame(later, linked), 2), "later and linked uses of the same asset reach the receiver");
                target.Advance();
                Check(game.VfxPreviews.Count == 2 && game.SceneFrames.Count == 2,
                    "later self use and linked target use still create independent effects");
                Check(target.TryApplyFrame(Frame(linked), 3), "the later self effect ends");
                target.Advance();
                Check(game.SceneFrames.Count == 1 && game.VfxNativeTargets.Values.Contains(second.GameObjectId),
                    "ending one independent instance cannot stop the other actor's effect");
            }
            finally { target.Release(); }
        }

        static void CheckShortImpactReadiness(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second)
        {
            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            game.OwnForNetworkTest(first.GameObjectId);
            using var editor = game.CreateEditor(useLiveVfx: true);
            editor.LocalRoomEntities = driver;
            var actor = editor.AddActorWorkspaceEntry(first);
            var role = Guid.NewGuid();
            var targetRole = Guid.NewGuid();
            var clock = new ManualVfxClock();
            bool targetReady = false;
            var target = new AaaMirrorActorTarget(editor, actor, () => "rig", id => id == targetRole && targetReady ? second : null,
                clock: clock);
            var profile = AaaMirrorPayloads.Profile(role, "fixture-layout", "rig", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
            var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(2, 3, 4) }, [],
                new AaaLiveEffects(true, [], null, null, []) { ActiveVfx = [] });
            try
            {
                Check(target.TryBeginProfile(profile, 1) && target.TryApplyFrame(frame, 2), "impact receiver is ready after its empty snapshot");
                var effect = new AaaActiveVfx("delayed-hit", 0, "vfx/eff/delayed_hit.avfx", targetRole);
                Cue(effect);
                target.Advance();
                Check(game.VfxPreviews.Count == 0, "short impact waits for its exact remote target");
                targetReady = true;
                clock.Milliseconds += 200;
                target.Advance();
                string id = game.VfxPreviewIds[(effect.Asset, first.GameObjectId)];
                Check(game.VfxNativeTargets[id] == second.GameObjectId, "short impact uses the recipient carrier rather than the caster");
                game.VfxStages[id] = SceneVfxStage.WaitingResource;
                clock.Milliseconds += 350;
                target.Advance();
                Check(game.SceneFrames.ContainsKey(id), "short impact survives resource loading longer than its visible window");
                game.VfxStages[id] = SceneVfxStage.WaitingStart;
                clock.Milliseconds += 50;
                target.Advance();
                game.VfxStages[id] = SceneVfxStage.Running;
                clock.Milliseconds += 50;
                target.Advance();
                clock.Milliseconds += 99;
                target.Advance();
                Check(game.SceneFrames.ContainsKey(id), "the impact window begins at native playback");
                clock.Milliseconds += 2;
                target.Advance();
                Check(!game.SceneFrames.ContainsKey(id), "a short impact retires after its visible window");

                var expired = effect with { Instance = "expired", Asset = "vfx/eff/expired_hit.avfx" };
                Cue(expired);
                target.Advance();
                string expiredId = game.VfxPreviewIds[(expired.Asset, first.GameObjectId)];
                game.VfxStages[expiredId] = SceneVfxStage.WaitingResource;
                clock.Milliseconds += 1501;
                target.Advance();
                Check(!game.SceneFrames.ContainsKey(expiredId), "an impact that never starts is destroyed once");

                var retired = effect with { Instance = "retired", Asset = "vfx/eff/retired_hit.avfx" };
                Cue(retired);
                target.Advance();
                string retiredId = game.VfxPreviewIds[(retired.Asset, first.GameObjectId)];
                game.VfxStages[retiredId] = SceneVfxStage.WaitingResource;
                targetReady = false;
                target.Advance();
                Check(!game.SceneFrames.ContainsKey(retiredId), "target loss cancels a loading impact without retargeting");

                targetReady = true;
                target.ResetTransientRecovery(100);
                var recorded = effect with { Instance = "recorded-length", Asset = "vfx/eff/recorded_hit.avfx", NativeStartedAtMs = 125 };
                var start = AaaMirrorPayloads.VfxCue(role, 1, recorded, true, 3) with { SampleTimeMs = 125 };
                var stop = AaaMirrorPayloads.VfxCue(role, 1, recorded, false, 4) with { SampleTimeMs = 285 };
                var activeFrame = AaaMirrorPayloads.Frame(profile, new() { Position = new(2, 3, 4) }, [],
                    new AaaLiveEffects(true, [], null, null, []) { ActiveVfx = [recorded] });
                Check(target.TryApplyFrame(activeFrame, 3) && target.TryApplyCue(start, 1),
                    "the target starts a recorded native impact from the active frame");
                target.Advance();
                string recordedId = game.VfxPreviewIds[(recorded.Asset, first.GameObjectId)];
                game.VfxStages[recordedId] = SceneVfxStage.WaitingResource;
                Check(target.TryApplyFrame(frame, 4) && target.TryApplyCue(stop, 2),
                    "the native end event retains its original start and end timestamps");
                clock.Milliseconds += 200;
                target.Advance();
                Check(game.SceneFrames.ContainsKey(recordedId) && game.VfxNativeTargets[recordedId] == second.GameObjectId,
                    "the effect stays on the exact target while the replacement renderer loads");
                game.VfxStages[recordedId] = SceneVfxStage.Running;
                target.Advance();
                clock.Milliseconds += 159;
                target.Advance();
                Check(game.SceneFrames.ContainsKey(recordedId), "the locally visible effect keeps its recorded 160 ms lifetime");
                clock.Milliseconds += 2;
                target.Advance();
                Check(!game.SceneFrames.ContainsKey(recordedId), "the native instance clears after the recorded duration");

                var brief = recorded with { Instance = "recorded-brief", Asset = "vfx/eff/recorded_brief.avfx", NativeStartedAtMs = 400 };
                Check(target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 1, brief, true, 4) with { SampleTimeMs = 400 }, 1) &&
                      target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 1, brief, false, 4) with { SampleTimeMs = 443 }, 2),
                    "a recorded 43 ms native impact can arrive entirely as events");
                target.Advance();
                string briefId = game.VfxPreviewIds[(brief.Asset, first.GameObjectId)];
                game.VfxStages[briefId] = SceneVfxStage.Running;
                target.Advance();
                clock.Milliseconds += 42;
                target.Advance();
                Check(game.SceneFrames.ContainsKey(briefId), "the events-only native pulse is still visible before its recorded end");
                clock.Milliseconds += 2;
                target.Advance();
                Check(!game.SceneFrames.ContainsKey(briefId), "the events-only native pulse ends on its own recorded duration");
            }
            finally { target.Release(); }

            void Cue(AaaActiveVfx effect)
            {
                if (!target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 1, effect, true, 2), 1) ||
                    !target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 1, effect, false, 2), 1))
                    throw new InvalidOperationException("Start and stop of the same impact were not accepted.");
            }
        }

        static void CheckRemoteRendererRecovery(LocalRoomEntityDriver driver, ActorBinding first, ActorBinding second,
            BattleChara* actors, DrawObject* spareDraw)
        {
            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            game.OwnForNetworkTest(first.GameObjectId);
            var weapon = new ActorWeaponVisibility(false, true, true, false);
            var weaponWrites = new List<ActorWeaponVisibility>();
            var parameterWrites = new List<ActorParameterChannel>();
            var appearance = Service<IActorAppearanceDriver>((method, args) =>
            {
                if (method == "TryReadWeaponVisibility") args[1] = default(ActorWeaponVisibility);
                if (method == "TryApplyCopiedWeaponVisibility") weaponWrites.Add((ActorWeaponVisibility)args[1]!);
                return method.StartsWith("Try", StringComparison.Ordinal) || method == "IsModelAvailable";
            });
            var parameters = Service<IActorParameterDriver>((method, args) =>
            {
                if (method != "TryApply") return null;
                parameterWrites.Add(((ActorParameterKeyframe)args[1]!).Channel);
                return true;
            });
            using var editor = game.CreateEditor(useLiveVfx: true, appearance: appearance, parameters: parameters);
            editor.LocalRoomEntities = driver;
            driver.ReleaseRemoteEffects = game.LiveVfx!.ReleaseRemotePresentationEffects;
            var live = editor.AddActorWorkspaceEntry(first);
            var role = Guid.NewGuid();
            var recipient = Guid.NewGuid();
            bool sameOwner = true;
            var target = new AaaMirrorActorTarget(editor, live, () => "rig", id => id == recipient ? second : null, id => id == 42)
            {
                VerifyRemoteRole = () => sameOwner,
            };
            var profile = AaaMirrorPayloads.Profile(role, "fixture-layout", "rig", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
            const string livePath = "vfx/eff/rebind_active.avfx", shortPath = "vfx/eff/rebind_short.avfx";
            var active = new AaaActiveVfx("persistent", 0, livePath, recipient);
            var shortEffect = new ActorVfxEventKeyframe { Id = "one-shot", ResourcePath = shortPath, TargetMode = ActorVfxTargetMode.CurrentTarget };
            var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(2, 3, 4) },
                [new() { ActionTimelineId = 42, Speed = 1 }],
                new AaaLiveEffects(true, [new() { Channel = ActorParameterChannel.Wetness, Value = new(.4f, 0, 0) }],
                    weapon, null, []) { ActiveVfx = [active] },
                animationPhases: [new(0, 42, .3f, false) { NativeStartedAtMs = 50 }]) with { SampleTimeMs = 400 };
            var oldTargetDraw = actors[1].Character.GameObject.DrawObject;
            try
            {
                Check(target.TryBeginProfile(profile, 1) && target.TryApplyFrame(frame, 1) &&
                    target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 1, shortEffect.Id, shortEffect, recipient, start: true), 1),
                    "native renderer recovery fixture applies a snapshot and a linked one-shot");
                target.Advance();
                Check(weaponWrites.SequenceEqual([weapon]) && parameterWrites.Count == 1 &&
                    game.StartedAnimations.GetValueOrDefault(first.GameObjectId) == 1 &&
                    game.ActionCues.Count == 1 &&
                    game.VfxPreviews.Count == 2 && game.SceneFrames.Count == 2,
                    $"the original renderer receives each channel once (weapon={weaponWrites.Count}, parameters={parameterWrites.Count}, " +
                    $"actions={game.StartedAnimations.GetValueOrDefault(first.GameObjectId)}, cues={game.ActionCues.Count}, " +
                    $"previews={game.VfxPreviews.Count}, effects={game.SceneFrames.Count})");

                var priorCaster = driver.ReadRemoteModelRevision(first);
                driver.IsRemoteAppearanceRedrawing = binding => binding.GameObjectId == first.GameObjectId;
                driver.Update(null);
                Check(game.SceneFrames.Count == 0,
                    "the carrier detaches existing effect handles as its renderer becomes unavailable");
                target.Advance();
                Check(driver.ReadRemoteModelRevision(first) == null && game.VfxPreviews.Count == 2 && weaponWrites.Count == 1,
                    "no effects or state are reapplied while a redraw is pending");
                driver.IsRemoteAppearanceRedrawing = null;
                driver.Update(null);
                var newCaster = driver.ReadRemoteModelRevision(first);
                target.Advance();
                target.Advance();
                Check(newCaster == priorCaster + 1 && live.Binding.LocalEntityGeneration == first.LocalEntityGeneration &&
                    weaponWrites.SequenceEqual([weapon, weapon]) && parameterWrites.Count == 2 &&
                    game.StartedAnimations[first.GameObjectId] == 2 && game.ActionCues.Count == 2,
                    "same-pointer redraw restores the native action as a one-shot, weapon flags and parameters without a new snapshot");
                Check(game.VfxPreviews.Count(item => item.Path == livePath) == 2 &&
                    game.VfxPreviews.Count(item => item.Path == shortPath) == 1 && game.SceneFrames.Count == 1,
                    "caster redraw rebinds the active linked effect without replaying the one-shot");

                var priorTarget = driver.ReadRemoteModelRevision(second);
                driver.IsRemoteAppearanceRedrawing = binding => binding.GameObjectId == second.GameObjectId;
                target.Advance();
                Check(game.SceneFrames.Count == 0 && game.VfxPreviews.Count == 3,
                    "a recipient awaiting redraw cannot receive a linked effect while still registered in the old slot");
                actors[1].Character.GameObject.DrawObject = spareDraw;
                driver.Update(null);
                target.Advance();
                driver.IsRemoteAppearanceRedrawing = null;
                driver.Update(null);
                target.Advance();
                target.Advance();
                Check(driver.ReadRemoteModelRevision(second) == priorTarget + 1 &&
                    game.VfxPreviews.Count(item => item.Path == livePath) == 3 && game.SceneFrames.Count == 1 &&
                    game.VfxNativeTargets[game.VfxPreviewIds[(livePath, first.GameObjectId)]] == second.GameObjectId &&
                    game.StartedAnimations[first.GameObjectId] == 2,
                    "target renderer replacement rebinds only the effect at the exact same remote recipient");
                sameOwner = false;
                Check(!target.TryBeginProfile(profile, 2) && !target.TryApplyFrame(frame, 2) &&
                    !target.TryApplyCue(AaaMirrorPayloads.VfxCue(role, 2, shortEffect.Id, shortEffect, recipient, start: true), 2),
                    "a retained output refuses an appearance, frame and cue after its owner no longer matches");
            }
            finally
            {
                driver.IsRemoteAppearanceRedrawing = null;
                driver.ReleaseRemoteEffects = null;
                target.Release();
                actors[1].Character.GameObject.DrawObject = oldTargetDraw;
                driver.Update(null);
            }
        }

        static void CheckRemoteParameterPlayback(LocalRoomEntityDriver driver, IClientState client, IObjectTable objects,
            ActorBinding first, GameObjectManager* table, Character* actor)
        {
            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            game.OwnForNetworkTest(first.GameObjectId);
            var parameters = new ActorParameterDriver(client, TestGame.CreateLog(), objects)
            {
                ReadRemoteModelRevision = driver.ReadRemoteModelRevision,
            };
            using var editor = game.CreateEditor(parameters: parameters);
            editor.LocalRoomEntities = driver;
            var row = editor.AddActorWorkspaceEntry(first);
            var target = new AaaMirrorActorTarget(editor, row, () => "rig", _ => null);
            var profile = AaaMirrorPayloads.Profile(Guid.NewGuid(), "fixture-layout", "rig", [],
                new() { Character = new AnamnesisCharaFile { Race = Races.Hyur } });
            var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(2, 3, 4) }, [],
                new(true, [new() { Channel = ActorParameterChannel.Opacity, Value = new(.48f, 0, 0) }], null, null, []));
            actor->Alpha = .9f;
            var model = driver.ReadRemoteModelRevision(first);
            try
            {
                Check(target.TryBeginProfile(profile, 1) && target.TryApplyFrame(frame, 1) && actor->Alpha == .48f,
                    "the production receive target drives the real parameter driver");
                table->Objects.IndexSorted[first.ObjectIndex] = default;
                driver.Update(null);
                parameters.Update();
                actor->Alpha = .73f;
                table->Objects.IndexSorted[first.ObjectIndex] = &actor->GameObject;
                driver.Update(null);
                Check(driver.ReadRemoteModelRevision(first) == model && target.TryApplyFrame(frame, 2) && actor->Alpha == .48f,
                    "the next identical sample reacquires parameters after transient registration loss on the same renderer");
            }
            finally { target.Release(); }
            Check(actor->Alpha == .73f, "receiver release restores the baseline read after registration recovered");
        }

        static IPlayerCharacter Wrap(nint address) => Service<IPlayerCharacter>((method, _) =>
        {
            var actor = (GameObject*)address;
            return method switch
            {
                "get_Address" => address,
                "get_ObjectIndex" => actor->ObjectIndex,
                "get_EntityId" => actor->EntityId,
                "get_GameObjectId" => actor->GetGameObjectId().Id,
                "get_BaseId" => actor->BaseId,
                "get_ObjectKind" => (Dalamud.Game.ClientState.Objects.Enums.ObjectKind)actor->ObjectKind,
                "get_Name" => new Dalamud.Game.Text.SeStringHandling.SeString(),
                "get_Position" => (Vector3)actor->Position,
                _ => throw new InvalidOperationException(method)
            };
        });
    }

    [UnmanagedCallersOnly]
    private static uint Allocate(ClientObjectManager* manager, uint _, byte nativeVariant)
    {
        if (nativeVariant != 1) return uint.MaxValue;
        for (int index = 0; index < 2; index++)
        {
            if (manager->BattleCharas[index].BattleChara != null) continue;
            ++allocations;
            manager->BattleCharas[index].BattleChara = &testCarriers[index];
            return (uint)index;
        }
        return uint.MaxValue;
    }

    private static sbyte WriteFixtureGaze(nint controller, ref Gaze gaze, int index, nint _)
    {
        ref var target = ref ((CharacterLookAtController*)controller)->Params[index].TargetParam;
        Unsafe.As<CharacterLookAtTargetParam, Gaze>(ref target) = gaze;
        ++gazeWrites;
        return 1;
    }

    [UnmanagedCallersOnly]
    private static Character* ReadLocal(ClientObjectManager* manager, ushort index) =>
        (Character*)manager->BattleCharas[index].BattleChara;

    [UnmanagedCallersOnly]
    private static void Delete(ClientObjectManager* manager, ushort index, byte _)
    {
        ++deletes;
        if (deferCarrierDeletion) return;
        manager->BattleCharas[index].BattleChara = null;
        testTable->Objects.IndexSorted[200 + index] = default;
    }

    [UnmanagedCallersOnly]
    private static GameObject* LookupFixture(GameObjectManager.ObjectArrays* arrays, GameObjectId id)
    {
        if (id.Type == 2 && id.ObjectId < arrays->IndexSorted.Length)
            return arrays->IndexSorted[(int)id.ObjectId].Value;
        var source = (GameObject*)arrays->IndexSorted[FixtureSourceSlot];
        return id.Type == 0 && source != null && id.ObjectId == source->EntityId ? source : null;
    }

    [UnmanagedCallersOnly]
    private static ulong Copy(CharacterSetupContainer* _, Character* source, CharacterSetupContainer.CopyFlags flags)
    {
        ++copies;
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void SetupFixtureNpc(CharacterSetupContainer* setup, uint baseId, uint nameId)
    {
        for (var index = 0; index < 2; ++index)
        {
            var actor = &testCarriers[index].Character;
            if (&actor->CharacterSetup != setup || !fixtureNpcModels.TryGetValue(baseId, out int model)) continue;
            fixtureNpcSetups.Add((baseId, nameId));
            actor->ModelContainer.ModelCharaId = model;
            actor->AccountId = 555;
            actor->ContentId = 999;
            actor->CharacterData.Battalion = 7;
            actor->CharacterData.IsHostile = true;
        }
    }

    [UnmanagedCallersOnly] private static void Draw(GameObject* actor) => lastDrawKind = actor->ObjectKind;
    [UnmanagedCallersOnly] private static void UpdateTransforms(DrawObject* _, byte update) { }
    [UnmanagedCallersOnly] private static byte ReadyToDraw(GameObject* _) => 1;
    [UnmanagedCallersOnly] private static void SetPosition(GameObject* actor, float x, float y, float z) => actor->Position = new(x, y, z);
    [UnmanagedCallersOnly] private static void SetRotation(GameObject* actor, float rotation) => actor->Rotation = rotation;

    private static void CheckRemoteRoomLifecycle(Uri relay, LocalRoomEntityDriver driver, Func<Vector3, ActorBinding> allocate)
    {
        if (!relay.IsLoopback) throw new ArgumentException("The SDK memory fixture requires a loopback relay.", nameof(relay));
        const string sameLayout = "qa/remote-carrier.lvb";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var proxy = new NetworkDropProxy(relay);
        var host = MirrorActorPublisherSession.OpenRoomAsync(relay, token).GetAwaiter().GetResult();
        try
        {
            var room = host.RoomAccess!;
            var guest = new MirrorRoomMember(proxy.Endpoint, room.Code, "Native carrier QA");
            Check(guest.RequestJoinAsync(token).GetAwaiter().GetResult() &&
                room.DecideJoinAsync(guest.Id, true, token).GetAwaiter().GetResult(),
                "native carrier receiver joins a real v3 room with per-role grants");
            var first = MakeProfile();
            var second = MakeProfile();
            Publish(first, 2);
            Publish(second, 5);
            Grant(first.RoleId);
            Grant(second.RoleId);
            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            using var editor = game.CreateEditor();
            editor.LocalRoomEntities = driver;
            var receiver = AaaMirrorActorReceiver.OpenRoomAsync(editor, guest, [first.RoleId, second.RoleId], cancellation: token)
                .GetAwaiter().GetResult();
            try
            {
                Wait(() => receiver.View.Actors.Count == 2 && receiver.View.Actors.Values.All(role => role.State != null),
                    "both remote roles and their first frames reach the consumer");
                var a = Bind(first);
                var b = Bind(second);
                var firstGeneration = a.Binding.LocalEntityGeneration;
                var firstNativeId = a.Binding.GameObjectId;
                var defaultNameplate = driver.ReadRemoteNameplate(a.Binding);
                var secondNameplate = driver.ReadRemoteNameplate(b.Binding);
                Check(editor.ActorWorkspaceEntries.Count == 2 && receiver.GetBinding(first.RoleId)?.Actor == a &&
                    receiver.GetBinding(second.RoleId)?.Actor == b, "the two remote roles have separate timeline bindings");

                Check(driver.SetRemoteNameplate(a.Binding, new(Alias: "场景演员", ShowIcon: false, ShowHp: true)),
                    "a received role accepts local nameplate overrides");
                foreach (uint model in new uint[] { 17, 999, 0 })
                {
                    first = MakeProfile(first.RoleId, model) with { DisplayName = $"Source {model}" };
                    Publish(first, 2);
                    Wait(() => game.AppliedModel.TryGetValue(firstNativeId, out int applied) && applied == model &&
                        a.DisplayName == "场景演员" && receiver.View.Actors[first.RoleId] is { State: { } state } role &&
                        state.ProfileRevision == role.Profile.Revision,
                        $"the active v3 role applies model {model} and keeps its alias");
                    Check(receiver.GetBinding(first.RoleId)?.Actor == a && a.Binding.LocalEntityGeneration == firstGeneration &&
                        receiver.GetBinding(second.RoleId)?.Actor == b, "an appearance update keeps both role and carrier identities");
                }

                proxy.Disconnect();
                long priorSequence = receiver.View.Actors[first.RoleId].State!.Sequence;
                Publish(first, 3);
                Wait(() => receiver.View.Actors.GetValueOrDefault(first.RoleId)?.State?.Sequence > priorSequence,
                    "the existing subscription resumes after the TCP link drops");
                Check(receiver.GetBinding(first.RoleId)?.Actor == a && editor.ActorWorkspaceEntries.Count == 2,
                    "recoverable link loss does not duplicate the still-authorized carriers");

                Publish(first with { LayoutId = "qa/other-layout.lvb" }, 4);
                Wait(() => !editor.ActorWorkspaceEntries.Contains(a),
                    "a remote layout change removes the incompatible carrier and its editor row");
                Check(!driver.TracksRemotePresentation(a.Binding) && receiver.GetBinding(second.RoleId)?.Actor == b,
                    "a mismatched role retires without changing the other native mirror");
                Publish(first, 2);
                Wait(() => receiver.View.Actors[first.RoleId].Profile.Data.GetProperty("layoutId").GetString() == sameLayout,
                    "the same logical role returns to a compatible layout");
                a = Bind(first);
                Check(a.Binding.LocalEntityGeneration != firstGeneration && a.Binding.GameObjectId == firstNativeId,
                    "returning to the same layout reuses the slot only under a new generation");
                var restoredNameplate = driver.ReadRemoteNameplate(a.Binding);
                Check(a.DisplayName == "场景演员" && restoredNameplate is
                    { Alias: "场景演员", ShowIcon: false, ShowHp: true } &&
                    driver.ReadRemoteNameplate(b.Binding) == secondNameplate,
                    $"same-owner role reconstruction keeps the explicit preferences and does not affect a second carrier ({a.DisplayName}: {restoredNameplate})");

                Check(room.SetRoleAccessAsync(guest.Id, first.RoleId, false, token).GetAwaiter().GetResult(), "the host revokes role access");
                Wait(() => !editor.ActorWorkspaceEntries.Contains(a) && !receiver.View.Actors.ContainsKey(first.RoleId),
                    "the revoked role drops both its row and subscription");
                Check(!driver.TracksRemotePresentation(a.Binding) && receiver.GetBinding(second.RoleId)?.Actor == b,
                    "revocation cannot touch the other native mirror");

                Check(host.RemoveActorAsync(second.RoleId, token).GetAwaiter().GetResult().Accepted, "the host withdraws the other actor");
                Wait(() => !editor.ActorWorkspaceEntries.Contains(b) && !receiver.View.Actors.ContainsKey(second.RoleId),
                    "withdrawal deletes the exact remote carrier");
                Check(!driver.TracksRemotePresentation(b.Binding), "no native allocation survives withdrawal");

                Grant(first.RoleId);
                Check(receiver.FollowApprovedRolesAsync(previous: null, cancellation: token).GetAwaiter().GetResult() != null,
                    "the owner may grant the previously revoked role again");
                Wait(() => receiver.View.Actors.GetValueOrDefault(first.RoleId)?.State != null,
                    "the new grant sends the first role again");
                var regranted = Bind(first);
                Check(regranted.DisplayName == first.DisplayName && driver.ReadRemoteNameplate(regranted.Binding) == defaultNameplate,
                    "a new authorized binding starts clean after revocation");
                Check(receiver.Unbind(first.RoleId), "retire the regranted carrier before continuing the lifecycle test");

                var third = MakeProfile();
                Publish(third, 6);
                Grant(third.RoleId);
                Check(receiver.FollowApprovedRolesAsync(previous: null, cancellation: token).GetAwaiter().GetResult() != null,
                    "the existing receiver subscribes to a newly shared role");
                Wait(() => receiver.View.Actors.ContainsKey(third.RoleId), "a new role reaches the existing subscriber");
                var final = Bind(third);
                Check(guest.LeaveAsync(token).GetAwaiter().GetResult(), "the guest leaves the v3 room");
                receiver.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Check(editor.ActorWorkspaceEntries.Count == 0 && !driver.TracksRemotePresentation(final.Binding),
                    "disposing the receiver on room exit cleans the last native mirror");
            }
            finally { receiver.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

            TimelineActorEntity Bind(MirrorActorProfile profile)
            {
                var binding = allocate(new(1, 2, 3));
                game.OwnForNetworkTest(binding.GameObjectId);
                testTable->Objects.IndexSorted[binding.ObjectIndex] = (GameObject*)binding.NativeAddress;
                driver.Update(null);
                driver.Update(null);
                var actor = editor.AddActorWorkspaceEntry(binding);
                editor.MarkTransientRoomActor(actor);
                Check(receiver.TryBind(profile.RoleId, actor, () => profile.RigId), "the real receiver binds a registered SDK carrier");
                return actor;
            }

            MirrorActorProfile MakeProfile(Guid? role = null, uint model = 0) =>
                AaaMirrorPayloads.Profile(role ?? Guid.NewGuid(), sameLayout, "fixture", [],
                    new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = model } });

            void Grant(Guid role)
            {
                var code = room.GetRoleCodeAsync(role, token).GetAwaiter().GetResult();
                Check(code != null && guest.RequestPairAsync(code, token).GetAwaiter().GetResult() &&
                    room.DecidePairAsync(guest.Id, role, true, token).GetAwaiter().GetResult(),
                    "the room grants this role to the receiving member");
            }

            void Publish(MirrorActorProfile profile, float x)
            {
                var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(x, 2, 3) }, [], new(true, [], null, null, []));
                var receipt = host.PublishAsync(profile, frame, token).GetAwaiter().GetResult();
                Check(receipt.Accepted, "the real room accepted actor data");
            }

            void Wait(Func<bool> predicate, string description)
            {
                while (!predicate())
                {
                    if (token.IsCancellationRequested) throw new TimeoutException(description);
                    receiver.Advance(DateTimeOffset.UtcNow, sameLayout);
                    if (receiver.Fault is { } fault) throw new InvalidOperationException(description, fault);
                    Thread.Sleep(10);
                }
                Console.WriteLine("PASS " + description);
            }
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void CheckBidirectionalNativeRoom(Uri relay, LocalRoomEntityDriver driver)
    {
        const string layout = "qa/native-duplex.lvb";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        using var hostWriter = MirrorPublisher.ConnectRoomAsync(relay, token).GetAwaiter().GetResult();
        var host = hostWriter.RoomAccess!.Member;
        var ticket = host.OpenNetworkRoomAsync(token).GetAwaiter().GetResult();
        var guest = new MirrorRoomMember(relay, ticket.RoomCode, "Native duplex guest");
        Check(guest.EnterNetworkRoomAsync(ticket, token).GetAwaiter().GetResult(), "guest enters the production-style v3 room");
        using var guestWriter = MirrorPublisher.ConnectMemberAsync(guest, token).GetAwaiter().GetResult();

        var hostRole = Guid.NewGuid();
        var guestRole = Guid.NewGuid();
        var hostProfile = Profile(hostRole, "Host", 0);
        var guestProfile = Profile(guestRole, "Guest", 17);
        var hostInitial = Publish(hostWriter, hostProfile, 2);
        Publish(guestWriter, guestProfile, 12);
        host.ReadRosterAsync(token).GetAwaiter().GetResult();
        guest.ReadRosterAsync(token).GetAwaiter().GetResult();

        var gameAtHost = new TestGame { ModelsReady = true, NetworkFixture = true };
        var gameAtGuest = new TestGame { ModelsReady = true, NetworkFixture = true };
        using var hostEditor = gameAtHost.CreateEditor();
        using var guestEditor = gameAtGuest.CreateEditor();
        hostEditor.LocalRoomEntities = guestEditor.LocalRoomEntities = driver;
        var hostReceiver = AaaMirrorActorReceiver.OpenRoomAsync(hostEditor, host, [hostRole, guestRole], cancellation: token)
            .GetAwaiter().GetResult();
        try
        {
            var guestReceiver = AaaMirrorActorReceiver.OpenRoomAsync(guestEditor, guest, [hostRole, guestRole], cancellation: token)
                .GetAwaiter().GetResult();
            try
            {
                Wait(() => hostReceiver.View.Actors.GetValueOrDefault(guestRole)?.State != null &&
                    guestReceiver.View.Actors.GetValueOrDefault(hostRole)?.State != null,
                    "both independent subscriptions receive the other publisher's state");
                Check(hostReceiver.RequiresNativeCarrier(hostReceiver.View.Actors[guestRole].Profile) &&
                    guestReceiver.RequiresNativeCarrier(guestReceiver.View.Actors[hostRole].Profile) &&
                    !hostReceiver.RequiresNativeCarrier(hostReceiver.View.Actors[hostRole].Profile) &&
                    !guestReceiver.RequiresNativeCarrier(guestReceiver.View.Actors[guestRole].Profile),
                    "both clients classify by source owner and keep native mirrors separate from their own roles");

                int beforeImport = allocations;
                var guestAtHost = Attach(hostReceiver, gameAtHost, guestRole, "the host automatically creates the guest's native carrier");
                var hostAtGuest = Attach(guestReceiver, gameAtGuest, hostRole, "the guest automatically creates the host's native carrier");
                Check(allocations == beforeImport + 2 &&
                    Import(hostReceiver, guestRole) is { Status: AaaMirrorImportStatus.Reused } hostRetry && hostRetry.Actor == guestAtHost &&
                    Import(guestReceiver, hostRole) is { Status: AaaMirrorImportStatus.Reused } guestRetry && guestRetry.Actor == hostAtGuest &&
                    gameAtHost.Spawns == 0 && gameAtGuest.Spawns == 0,
                    "both automatic imports reuse the same carrier on retry without allocating a Brio replica");
                var guestId = guestAtHost.Binding.GameObjectId;
                var hostId = hostAtGuest.Binding.GameObjectId;
                var guestGeneration = guestAtHost.Binding.LocalEntityGeneration;
                var hostGeneration = hostAtGuest.Binding.LocalEntityGeneration;
                Check(guestId != hostId && hostAtGuest.Binding.EntityId == guestAtHost.Binding.EntityId &&
                    !hostEditor.TryReserveMirrorSource(guestAtHost) && !guestEditor.TryReserveMirrorSource(hostAtGuest),
                    "the two client-only identities remain independent and cannot be recaptured as publication sources");
                Wait(() => Displays(17, 12, 0, 2), "both sides apply the other actor's appearance and root");

                hostProfile = Profile(hostRole, "Host monster", 999);
                guestProfile = Profile(guestRole, "Guest human", 0);
                hostInitial = Publish(hostWriter, hostProfile, 3);
                Publish(guestWriter, guestProfile, 13);
                Wait(() => Displays(0, 13, 999, 3) && ExactBindings(),
                    "simultaneous human-to-monster and monster-to-human updates retain both role allocations");

                Check(host.AssignControllerAsync(hostRole, guest.Id, token).GetAwaiter().GetResult(), "host delegates its role to the connected member");
                var delegated = RosterRole(guest, hostRole);
                Check(delegated.Owner == host.Id && delegated.Controller == guest.Id && delegated.ControlEpoch > 0,
                    "delegated control does not change the actor's owner");
                RejectStale(hostWriter, hostProfile, hostInitial, 0);
                hostProfile = Profile(hostRole, "Delegated monster", 19);
                long delegatedProfile = Publish(guestWriter, hostProfile, 4);
                Wait(() => Displays(0, 13, 19, 4) && ExactBindings(),
                    "a delegated model swap updates the existing native carrier without replacing its role or owner");
                var afterSwap = RosterRole(guest, hostRole);
                Check(afterSwap.Controller == guest.Id && afterSwap.Owner == host.Id && afterSwap.ControlEpoch == delegated.ControlEpoch &&
                    afterSwap.ProfileRevision > delegated.ControlEpoch, "new appearance revision preserves the existing authority epoch");

                Check(host.AssignControllerAsync(hostRole, host.Id, token).GetAwaiter().GetResult(), "host reclaims its role");
                var returned = RosterRole(guest, hostRole);
                Check(returned.Controller == host.Id && returned.ControlEpoch > delegated.ControlEpoch,
                    "revocation fences the delegate with a fresh epoch");
                RejectStale(guestWriter, hostProfile, delegatedProfile, delegated.ControlEpoch);
                hostProfile = Profile(hostRole, "Original host", 0);
                Publish(hostWriter, hostProfile, 5);
                Wait(() => Displays(0, 13, 0, 5) && ExactBindings(),
                    "the owner resumes the same remote role while the other direction remains unchanged");

                Check(guest.LeaveAsync(token).GetAwaiter().GetResult(), "guest leaves the production-style room");
                Wait(() => hostReceiver.GetBinding(guestRole) == null && !hostEditor.ActorWorkspaceEntries.Contains(guestAtHost),
                    "member departure withdraws its native carrier from the host subscriber");

                bool ExactBindings() => hostReceiver.GetBinding(guestRole)?.Actor == guestAtHost &&
                    guestReceiver.GetBinding(hostRole)?.Actor == hostAtGuest &&
                    guestAtHost.Binding.LocalEntityGeneration == guestGeneration && hostAtGuest.Binding.LocalEntityGeneration == hostGeneration &&
                    guestAtHost.MirrorAssignment?.Matches(hostReceiver.RoomId!.Value, guest.Id, guestRole) == true &&
                    hostAtGuest.MirrorAssignment?.Matches(guestReceiver.RoomId!.Value, host.Id, hostRole) == true &&
                    hostEditor.ActorWorkspaceEntries.Count == 1 && guestEditor.ActorWorkspaceEntries.Count == 1;

                bool Displays(int guestModel, int guestX, int hostModel, int hostX) =>
                    gameAtHost.AppliedModel.TryGetValue(guestId, out int remoteGuest) && remoteGuest == guestModel &&
                    gameAtGuest.AppliedModel.TryGetValue(hostId, out int remoteHost) && remoteHost == hostModel &&
                    gameAtHost.Roots.GetValueOrDefault(guestId).X == guestX && gameAtGuest.Roots.GetValueOrDefault(hostId).X == hostX;

                void Wait(Func<bool> predicate, string description)
                {
                    while (!predicate())
                    {
                        if (token.IsCancellationRequested) throw new TimeoutException(description);
                        hostReceiver.Advance(DateTimeOffset.UtcNow, layout);
                        if (!guestReceiver.Completion.IsCompleted) guestReceiver.Advance(DateTimeOffset.UtcNow, layout);
                        if (hostReceiver.Fault is { } fault) throw new InvalidOperationException(description, fault);
                        Thread.Sleep(10);
                    }
                    Console.WriteLine("PASS " + description);
                }
            }
            finally { guestReceiver.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        finally { hostReceiver.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Check(hostEditor.ActorWorkspaceEntries.Count == 0 && guestEditor.ActorWorkspaceEntries.Count == 0,
            "both native presentation rows are gone after leaving the room");
        hostWriter.EndAsync(token).GetAwaiter().GetResult();

        TimelineActorEntity Attach(AaaMirrorActorReceiver receiver, TestGame game, Guid role, string description)
        {
            var result = Import(receiver, role);
            Check(result.Status == AaaMirrorImportStatus.Created && result.Actor != null,
                $"{description} ({result.Status}: {result.Detail})");
            var actor = result.Actor!;
            var native = actor.Binding;
            game.OwnForNetworkTest(native.GameObjectId);
            testTable->Objects.IndexSorted[native.ObjectIndex] = (GameObject*)native.NativeAddress;
            driver.Update(null);
            driver.Update(null);
            return actor;
        }

        AaaMirrorImportResult Import(AaaMirrorActorReceiver receiver, Guid role) =>
            receiver.ImportApprovedRoles([role], layout, _ => "fixture", preferredActor: null, transient: true)[0];

        MirrorActorProfile Profile(Guid role, string name, uint model) => AaaMirrorPayloads.Profile(role, layout, "fixture", [],
            new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = model } }) with { DisplayName = name };

        MirrorActorFrame Frame(MirrorActorProfile profile, int x) =>
            AaaMirrorPayloads.Frame(profile, new() { Position = new(x, 2, 3) }, [], new(true, [], null, null, []));

        long Publish(MirrorPublisher writer, MirrorActorProfile profile, int x)
        {
            var declaration = writer.PublishActorProfileAsync(profile, token).GetAwaiter().GetResult();
            Check(declaration.Accepted && writer.PublishActorStateAsync(profile, Frame(profile, x), declaration.Revision, token)
                .GetAwaiter().GetResult().Accepted, "the current authority can publish the new appearance and pose");
            return declaration.Revision;
        }

        NetworkRole RosterRole(MirrorRoomMember member, Guid id) =>
            member.ReadRosterAsync(token).GetAwaiter().GetResult().Roles.Single(role => role.Id == id);

        void RejectStale(MirrorPublisher writer, MirrorActorProfile profile, long revision, long epoch)
        {
            var rejected = writer.PublishActorStateAsync(profile.RoleId, MirrorActorPackets.Frame(Frame(profile, 99), profile),
                revision, token, capturedEpoch: epoch).GetAwaiter().GetResult();
            Check(!rejected.Accepted && rejected.Reason == ActorAuthority.EpochChanged,
                "the real relay rejects the former controller's stale frame");
        }
    }

    private static void CheckAutomaticNativeRoom(Uri relay, LocalRoomEntityDriver driver, FixtureInteractions interaction,
        Character* source, Lumina.GameData data)
    {
        const string layout = "qa/native-auto-import.lvb";
        var bases = data.Excel.GetSheet<NpcBaseSheet>()!;
        var names = data.Excel.GetSheet<NpcNameSheet>()!;
        var humanoid = bases.First(row => row.RowId != 0 && row.ModelChara.ValueNullable is { Type: 1 or 2, Model: not 0 });
        var monster = bases.First(row => row.RowId != 0 && row.ModelChara.ValueNullable is { Type: 3, Model: not 0 });
        uint name = names.First(row => row.RowId != 0).RowId;
        fixtureNpcModels[humanoid.RowId] = (int)humanoid.ModelChara.RowId;
        fixtureNpcModels[monster.RowId] = (int)monster.ModelChara.RowId;
        fixtureNpcSetups.Clear();
        var initialSetup = CharacterSetupContainer.Addresses.SetupBNpc.Value;
        var sourceModel = source->GameObject.DrawObject;
        CharacterSetupContainer.Addresses.SetupBNpc.Value =
            (nint)(delegate* unmanaged<CharacterSetupContainer*, uint, uint, void>)&SetupFixtureNpc;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        try
        {
            using var publisher = MirrorPublisher.ConnectRoomAsync(relay, token).GetAwaiter().GetResult();
            var room = publisher.RoomAccess!;
            var ticket = room.Member.OpenNetworkRoomAsync(token).GetAwaiter().GetResult();
            var guest = new MirrorRoomMember(relay, ticket.RoomCode, "Automatic native QA");
            Check(guest.EnterNetworkRoomAsync(ticket, token).GetAwaiter().GetResult(), "automatic receiver admitted to the v3 room");
            var humanProfile = Profile(humanoid, MirrorNativeActorKind.Npc, "人形 NPC");
            var monsterProfile = Profile(monster, MirrorNativeActorKind.Hostile, "怪物");
            var humanRevision = PublishProfile(humanProfile);
            var monsterRevision = PublishProfile(monsterProfile);
            guest.ReadRosterAsync(token).GetAwaiter().GetResult();

            var game = new TestGame { ModelsReady = true, NetworkFixture = true };
            var brio = DispatchProxy.Create<IActorSpawnDriver, TestGame.GameProxy>();
            ((TestGame.GameProxy)(object)brio).Call = (method, _) => method.Name is "TryClone" or "TryCloneNamed"
                ? throw new InvalidOperationException("An automatic native import contacted the Brio allocator.")
                : method.ReturnType == typeof(bool) ? false : null;
            using var editor = game.CreateEditor(spawn: brio);
            editor.LocalRoomEntities = driver;
            var receiver = AaaMirrorActorReceiver.OpenRoomAsync(editor, guest, [humanProfile.RoleId, monsterProfile.RoleId], cancellation: token)
                .GetAwaiter().GetResult();
            try
            {
                Wait(() => receiver.View.Actors.Count == 2, "both NPC profiles arrive before either initial frame");
                int before = allocations;
                Check(Import(humanProfile).Status == AaaMirrorImportStatus.RoleUnavailable && allocations == before,
                    "profile-only data does not allocate a carrier before the matching initial frame");
                Check(driver.CanUseNativeRoomBackend && Character.MemberFunctionPointers.SetMode == null,
                    "remote initialization only requires native entry points its execution path uses");
                Frame(humanProfile, humanRevision, 9);
                Frame(monsterProfile, monsterRevision, 18, visible: false);
                Wait(() => receiver.View.Actors.Values.All(item => item.State != null), "both NPC initial frames arrive");
                Check(Import(humanProfile, "qa/unrelated-layout.lvb").Status == AaaMirrorImportStatus.WaitingForLayout &&
                    allocations == before, "the receiver does not initialize the actor in an unrelated layout");
                Check(Import(humanProfile).Status == AaaMirrorImportStatus.NativeBackendUnavailable && allocations == before,
                    "a failed interaction guard stops automatic creation before native allocation");
                interaction.Ready = true;
                var npc = Register(Import(humanProfile), "automatically import the humanoid NPC from a real resource template");
                var enemy = Register(Import(monsterProfile), "automatically import the monster from a real resource template");
                Check(allocations == before + 2 && fixtureNpcSetups.SequenceEqual([(humanoid.RowId, name), (monster.RowId, name)]) &&
                    npc.Binding.DataId == humanoid.RowId && enemy.Binding.DataId == monster.RowId &&
                    npc.Binding.ObjectKind == nameof(ObjectKind.BattleNpc) && enemy.Binding.ObjectKind == nameof(ObjectKind.BattleNpc),
                    "the automatic NPC and monster paths both pass the verified template to the native initializer");
                var nativeMonster = (Character*)enemy.Binding.NativeAddress;
                var nativeNpc = (Character*)npc.Binding.NativeAddress;
                const VisibilityFlags presentation = VisibilityFlags.Model | VisibilityFlags.Nameplate;
                Check((nativeNpc->GameObject.RenderFlags & presentation) == presentation &&
                    (nativeMonster->GameObject.RenderFlags & presentation) == presentation,
                    "automatic v3 imports stay hidden until their first frame is applied");
                Check(nativeMonster->AccountId == 0 && nativeMonster->ContentId == 0 &&
                    nativeMonster->CharacterData.Battalion == 0 && !nativeMonster->CharacterData.IsHostile &&
                    NativeRoomObjectIdentity.IsClientCarrierId(nativeMonster->GameObject.EntityId,
                        nativeMonster->GameObject.GetGameObjectId(), nativeMonster->GameObject.ObjectIndex),
                    "the monster retains its local carrier ID without account or combat allegiance");
                Wait(() => game.Roots.GetValueOrDefault(npc.Binding.GameObjectId).X == 9 &&
                    game.Roots.GetValueOrDefault(enemy.Binding.GameObjectId).X == 18,
                    "both automatically imported roles receive the wire roots");
                Check((nativeNpc->GameObject.RenderFlags & presentation) == 0 &&
                    (nativeMonster->GameObject.RenderFlags & presentation) == presentation &&
                    !IsCarrierSelectable(nativeMonster), "a hidden first wire frame does not reveal or activate its native carrier");
                Frame(monsterProfile, monsterRevision, 18);
                Wait(() => (nativeMonster->GameObject.RenderFlags & presentation) == 0 && IsCarrierSelectable(nativeMonster),
                    "the next visible wire frame reveals the same native carrier");
                Check(Import(humanProfile) is { Status: AaaMirrorImportStatus.Reused } reuse && reuse.Actor == npc &&
                    editor.ActorWorkspaceEntries.Count == 2 && !editor.OwnsMirrorVirtualActor(npc) && !editor.OwnsMirrorVirtualActor(enemy),
                    "retry reuses the same native actor without spawning a Brio replica");

                Check(publisher.RemoveActorAsync(humanProfile.RoleId, token).GetAwaiter().GetResult().Accepted,
                    "the source withdraws the humanoid role to free its slot");
                Wait(() => !editor.ActorWorkspaceEntries.Contains(npc), "automatic receiver retires the withdrawn humanoid");
                var fallback = Profile(humanoid, MirrorNativeActorKind.Npc, "本地玩家载体 NPC");
                Frame(fallback, PublishProfile(fallback), 28);
                guest.ReadRosterAsync(token).GetAwaiter().GetResult();
                Check(receiver.FollowApprovedRolesAsync(null, token).GetAwaiter().GetResult() != null,
                    "the same room subscribes to the replacement role");
                Wait(() => receiver.View.Actors.GetValueOrDefault(fallback.RoleId)?.State != null, "replacement state reaches the automatic receiver");
                CharacterSetupContainer.Addresses.SetupBNpc.Value = 0;
                source->GameObject.DrawObject = null;
                int started = allocations;
                Check(Import(fallback).Status == AaaMirrorImportStatus.NativeBackendUnavailable && allocations == started,
                    "player-shell fallback waits for a ready local source model before allocation");
                source->GameObject.DrawObject = sourceModel;
                var alternate = Register(Import(fallback), "a missing NPC initializer uses the V1.1 native player shell");
                Check(fixtureNpcSetups.Count == 2 && alternate.Binding.ObjectKind == nameof(ObjectKind.Pc) &&
                    driver.ReadRemoteNameplate(alternate.Binding) is { ShowLevel: false, ShowIcon: false, ShowHp: false },
                    "the fallback keeps NPC nameplate defaults while using a player shell");
                Wait(() => game.AppliedModel.GetValueOrDefault(alternate.Binding.GameObjectId) == humanoid.ModelChara.RowId &&
                    game.Roots.GetValueOrDefault(alternate.Binding.GameObjectId).X == 28,
                    "the original room appearance and root drive the fallback carrier");
                Check(receiver.GetBinding(monsterProfile.RoleId)?.Actor == enemy, "the unaffected monster stays bound to its original native slot");

                void Wait(Func<bool> predicate, string description)
                {
                    while (!predicate())
                    {
                        if (token.IsCancellationRequested) throw new TimeoutException(description);
                        receiver.Advance(DateTimeOffset.UtcNow, layout);
                        if (receiver.Fault is { } fault) throw new InvalidOperationException(description, fault);
                        Thread.Sleep(10);
                    }
                    Console.WriteLine("PASS " + description);
                }

                AaaMirrorImportResult Import(MirrorActorProfile profile, string loadedLayout = layout) =>
                    receiver.ImportApprovedRoles([profile.RoleId], loadedLayout, _ => profile.RigId)[0];

                TimelineActorEntity Register(AaaMirrorImportResult result, string description)
                {
                    Check(result.Status == AaaMirrorImportStatus.Created && result.Actor != null,
                        $"{description} ({result.Status}: {result.Detail})");
                    var row = result.Actor!;
                    var native = row.Binding;
                    game.OwnForNetworkTest(native.GameObjectId);
                    testTable->Objects.IndexSorted[native.ObjectIndex] = (GameObject*)native.NativeAddress;
                    driver.Update(null);
                    driver.Update(null);
                    return row;
                }
            }
            finally { receiver.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Check(editor.ActorWorkspaceEntries.Count == 0, "automatic native imports are removed when the receiver closes");
            publisher.EndAsync(token).GetAwaiter().GetResult();

            long PublishProfile(MirrorActorProfile profile)
            {
                var write = publisher.PublishActorProfileAsync(profile, token).GetAwaiter().GetResult();
                Check(write.Accepted, "the v3 relay accepts the NPC descriptor without source-side pointers");
                return write.Revision;
            }

            void Frame(MirrorActorProfile profile, long revision, float x, bool visible = true)
            {
                var frame = AaaMirrorPayloads.Frame(profile, new() { Position = new(x, 2, 3) }, [], new(visible, [], null, null, []));
                Check(publisher.PublishActorStateAsync(profile, frame, revision, token).GetAwaiter().GetResult().Accepted,
                    "the relay accepts the matching NPC snapshot");
            }
        }
        finally
        {
            CharacterSetupContainer.Addresses.SetupBNpc.Value = initialSetup;
            source->GameObject.DrawObject = sourceModel;
            fixtureNpcModels.Clear();
            fixtureNpcSetups.Clear();
        }

        MirrorActorProfile Profile(NpcBaseSheet template, MirrorNativeActorKind kind, string label) =>
            AaaMirrorPayloads.Profile(Guid.NewGuid(), layout, "fixture", [], new()
            {
                Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = template.ModelChara.RowId },
            }) with { DisplayName = label, NativeKind = kind, NativeNpc = new(template.RowId, name) };

        static bool IsCarrierSelectable(Character* actor) =>
            (actor->GameObject.TargetableStatus & ObjectTargetableFlags.IsTargetable) != 0;
    }
}
