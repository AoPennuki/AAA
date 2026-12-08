// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Threading;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Math;
using HMSync.Compatibility;

namespace HMSync.Services;

public unsafe partial class ZoneLoadService
{
    internal enum PhaseResult
    {
        Idle, Loading, Loaded, Restoring, Restored, Busy, ActorUnavailable, ActorMoved, SceneNotReady,
        ScopeChanged, PrefetchConflict, ObjectTableChanged, DrawTeardownInterrupted, CreateSceneMissing, TimedOut
    }

    internal readonly record struct PhaseSelector(uint Territory, string Background, uint RawFilter, uint EffectiveFilter);
    private readonly record struct PhaseActor(ulong Id, Vector3 Position, float Facing);
    private sealed record PhaseVisit(PhaseSelector Origin, PhaseActor Actor, long TravelSerial);
    private sealed record PhaseRequest(PhaseSelector Source, PhaseSelector Target, bool Restore);
    private readonly record struct DrawIdentity(int Slot, ulong Id, uint BaseId, nint Address, ObjectKind Kind, bool WasHidden);
    private sealed class DrawTeardownException(Exception cause) : Exception("Scene draw teardown was interrupted.", cause);
    private long nativeTravelSerial;
    private PhaseVisit? mapPhaseVisit;
    private PhaseRequest? mapPhaseRequest;
    private SceneCreationOverride.Confirmation? mapPhaseConfirmation;
    private PhaseActor settlingActor;
    private bool restoringPhase;
    private bool anchorWasApplied;
    private DrawIdentity[] settlingDraws = [];
    private long settleDeadline;
    private readonly HashSet<int> redrawRequested = [];
    private int interruptedDrawCount;
    private long interruptedDrawTravel;

    internal PhaseResult CurrentPhaseResult { get; private set; }
    internal bool OwnsCurrentMapPhase => mapPhaseVisit != null;
    internal bool HasMapCleanup => mapPhaseVisit != null || interruptedDrawCount != 0;
    internal long NativeTravelSerial => Volatile.Read(ref nativeTravelSerial);

    // LoadZone and Revert, including full upstream sessions, enter the same original loader and
    // CreateScene seam. The caller owns the higher-level actor/room lifecycle.
    private SceneCreationOverride.SceneArguments? InvokeZoneOriginal(GameMain* game, uint territory,
        SceneCreationOverride.Options options, DrawIdentity[]? teardown = null)
    {
        var original = loadZoneHook!.Original;
        return sceneCreation.Invoke(options, () =>
        {
            // Original S320d forward / S311 return ordering: no game tick, await, refusal or
            // other plugin callback between the engine's draw teardown and its zone rebuild.
            if (teardown != null)
            {
                int attempted = 0;
                try
                {
                    foreach (var obj in teardown)
                    {
                        attempted++;
                        ((GameObject*)obj.Address)->DisableDraw();
                    }
                }
                catch (Exception exception)
                {
                    // Original has not been called. Finish restoring only the previously drawable
                    // objects in the attempted prefix that still have the very same lifetime.
                    interruptedDrawCount = attempted;
                    interruptedDrawTravel = NativeTravelSerial;
                    throw new DrawTeardownException(exception);
                }
            }
            original((nint)game, territory, unchecked((int)options.LoadFilter), 0, 1, 1);
        });
    }

    internal PhaseResult LoadCurrentMapPhase(PhaseSelector source, uint nextFilter, Func<bool> prepare)
    {
        if (nextFilter == 0 || interruptedDrawCount != 0 || mapPhaseRequest != null || mapPhaseConfirmation != null || IsZoneLoaded || IsTransitioning)
            return PhaseResult.Busy;
        var check = CheckPhaseSource(source, out var actor, out var territoryBg);
        if (check != PhaseResult.Idle) return CurrentPhaseResult = check;
        var target = source with { RawFilter = nextFilter, EffectiveFilter = nextFilter };
        var options = PhaseOptions(territoryBg!, target);
        if (!PhasePrefetchReady(options.Target!.Value)) return CurrentPhaseResult = PhaseResult.PrefetchConflict;
        if (!prepare()) return CurrentPhaseResult = PhaseResult.Busy;
        bool acquired = mapPhaseVisit == null;
        mapPhaseVisit ??= new(source, actor, NativeTravelSerial);
        mapPhaseRequest = new(source, target, false);
        try
        {
            uint stageTerritory = string.Equals(territoryBg, source.Background, StringComparison.Ordinal) ? source.Territory : 0;
            var stage = new CutsceneStageService.Stage(source.Background, source.Background, false, TerritoryId: stageTerritory);
            CutsceneStageService.LoadStage(stage, source.Territory,
                (territory, bg) => LoadZone(territory, [], stageBg: bg, castKey: nextFilter), log);
        }
        catch (DrawTeardownException exception)
        {
            log.Error(exception, "[HMSync] Native map draw teardown interrupted before LoadZone. Restoring the already processed objects.");
            CurrentPhaseResult = PhaseResult.DrawTeardownInterrupted;
        }
        catch (Exception exception)
        {
            log.Error(exception, "[HMSync] Current-map phase dispatch failed.");
            CurrentPhaseResult = PhaseResult.CreateSceneMissing;
        }
        finally
        {
            mapPhaseRequest = null;
            if (acquired && mapPhaseConfirmation == null && CurrentPhaseResult != PhaseResult.CreateSceneMissing)
                mapPhaseVisit = null;
        }
        return CurrentPhaseResult;
    }

    private static SceneCreationOverride.Options PhaseOptions(string donorBackground, PhaseSelector selector) =>
        new(string.Equals(donorBackground, selector.Background, StringComparison.Ordinal) ? null : selector.Background,
            selector.RawFilter == 0 ? null : selector.RawFilter, donorBackground, selector.Territory, selector.EffectiveFilter);

    private PhaseResult CheckPhaseSource(PhaseSelector source, out PhaseActor actor, out string? donorBackground)
    {
        actor = default;
        donorBackground = null;
        if (!framework.IsInFrameworkUpdateThread || source.Territory is 0 or > ushort.MaxValue || source.EffectiveFilter == 0 ||
            loadZoneHook is not { IsEnabled: true } || createSceneHook is not { IsEnabled: true } ||
            setupTerritoryTypeAddr == 0 || EventFramework.Instance() == null) return PhaseResult.SceneNotReady;
        if (mapPhaseVisit is { } visit && (visit.TravelSerial != NativeTravelSerial ||
            visit.Origin.Territory != source.Territory || visit.Origin.Background != source.Background))
            return PhaseResult.ScopeChanged;
        var expected = new SceneCreationOverride.SceneArguments(source.Background,
            source.RawFilter == 0 ? source.Territory : 0, source.RawFilter);
        var active = ReadActiveScene();
        if (!active.Matches(source.Territory, expected) || active.EffectiveFilter != source.EffectiveFilter)
            return PhaseResult.SceneNotReady;
        donorBackground = TerritoryBg(source.Territory);
        if (string.IsNullOrEmpty(donorBackground)) return PhaseResult.SceneNotReady;
        if (objectTable.LocalPlayer is not { Address: not 0 } player || player.GameObjectId == 0 ||
            mapPhaseVisit is { } owner && owner.Actor.Id != player.GameObjectId)
            return PhaseResult.ActorUnavailable;
        var pc = (Character*)player.Address;
        var pos = player.Position;
        if (pc->MoveController.MovementState != MovementStateOptions.Normal || pc->Mount.MountId != 0 ||
            !float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z) || !float.IsFinite(player.Rotation))
            return PhaseResult.ActorUnavailable;
        actor = new(player.GameObjectId, pos, player.Rotation);
        return PhaseResult.Idle;
    }

    private DrawIdentity[]? SnapshotDraws(bool returningHome)
    {
        var local = objectTable.LocalPlayer;
        if (local == null) return null;
        var objects = new List<DrawIdentity>();
        foreach (var obj in objectTable)
        {
            if (obj == null || obj.Address == 0 || (!returningHome && obj.Address == local.Address)) continue;
            var native = (GameObject*)obj.Address;
            if (native->DrawObject == null) continue;
            var id = new DrawIdentity(obj.ObjectIndex, obj.GameObjectId, obj.BaseId, obj.Address, native->ObjectKind,
                (native->RenderFlags & (VisibilityFlags)0x02) != 0);
            if (!SameDrawOwner(id, objectTable[id.Slot])) return null;
            objects.Add(id);
        }
        return objects.ToArray();
    }

    private static bool SameDrawOwner(DrawIdentity prior, Dalamud.Game.ClientState.Objects.Types.IGameObject? obj) =>
        obj != null && obj.Address != 0 && prior.Address == obj.Address && prior.Slot == obj.ObjectIndex &&
        prior.Id == obj.GameObjectId && prior.BaseId == obj.BaseId && prior.Kind == ((GameObject*)obj.Address)->ObjectKind;

    private bool DrawsReady(int count, bool playersOnly)
    {
        bool ready = true;
        for (int index = 0; index < count; index++)
        {
            var prior = settlingDraws[index];
            // Layout-owned NPCs/fixtures may deliberately not exist in the target phase. The
            // native scene builder owns them. Preserve only already-visible, surviving players.
            if (playersOnly && prior.Kind != ObjectKind.Pc || prior.WasHidden) continue;
            var current = objectTable[prior.Slot];
            if (!SameDrawOwner(prior, current)) continue;
            var native = (GameObject*)current!.Address;
            if (native->DrawObject != null || (native->RenderFlags & (VisibilityFlags)0x02) != 0) continue;
            if (!redrawRequested.Contains(prior.Slot) && native->IsReadyToDraw())
            {
                native->EnableDraw();
                redrawRequested.Add(prior.Slot);
            }
            ready = false;
        }
        return ready;
    }

    private static bool PhasePrefetchReady(SceneCreationOverride.SceneArguments target)
    {
        var world = LayoutWorld.Addresses.Instance.Value == 0 ? null : LayoutWorld.Instance();
        if (world == null) return false;
        var layout = world->PrefetchLayout;
        return layout == null || !target.ConflictsWithPrefetch(layout->Id, layout->TerritoryTypeId, layout->LayerFilterKey);
    }

    private bool DispatchCurrentMapPhase(PhaseRequest request, uint territory, string? background, uint rawFilter)
    {
        var check = CheckPhaseSource(request.Source, out var actor, out var originalBg);
        if (check != PhaseResult.Idle)
        {
            CurrentPhaseResult = check;
            return false;
        }
        var options = PhaseOptions(originalBg!, request.Target);
        if (territory != request.Source.Territory || background != options.Background || rawFilter != options.LoadFilter)
        {
            CurrentPhaseResult = PhaseResult.ScopeChanged;
            return false;
        }
        if (!PhasePrefetchReady(options.Target!.Value))
        {
            CurrentPhaseResult = PhaseResult.PrefetchConflict;
            return false;
        }
        var game = GameMain.Instance();
        if (game == null) { CurrentPhaseResult = PhaseResult.SceneNotReady; return false; }
        var objects = SnapshotDraws(request.Restore);
        if (objects == null) { CurrentPhaseResult = PhaseResult.ObjectTableChanged; return false; }
        var setup = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<SetupTerritoryTypeDelegate>(setupTerritoryTypeAddr);
        restoringPhase = request.Restore;
        settlingActor = request.Restore ? mapPhaseVisit!.Actor : actor;
        anchorWasApplied = false;
        settlingDraws = objects;
        redrawRequested.Clear();
        settleDeadline = Environment.TickCount64 + 15_000;
        // Preserve ownership even if synchronous creation fails after the game accepted LoadZone.
        CurrentPhaseResult = PhaseResult.CreateSceneMissing;
        var delivered = InvokeZoneOriginal(game, territory, options, objects);
        setup(EventFramework.Instance(), (ushort)territory);
        if (!delivered.HasValue) return false;
        mapPhaseConfirmation = new(territory, delivered, settleDeadline, request.Target.EffectiveFilter);
        CurrentPhaseResult = request.Restore ? PhaseResult.Restoring : PhaseResult.Loading;
        log.Information("[HMSync] Dispatched current-map native scene {Path} territory={Territory} raw={Raw} effective={Effective} restore={Restore} drawObjects={Objects}.",
            delivered.Value.Path, territory, rawFilter, request.Target.EffectiveFilter, request.Restore, objects.Length);
        return true;
    }

    private void RestoreCurrentMapPhase()
    {
        if (mapPhaseVisit is not { } visit || !framework.IsInFrameworkUpdateThread || mapPhaseConfirmation != null || interruptedDrawCount != 0)
        {
            CurrentPhaseResult = PhaseResult.Busy;
            return;
        }
        var active = ReadActiveScene();
        if (visit.TravelSerial != NativeTravelSerial || active.Territory != visit.Origin.Territory ||
            active.Layout == 0 || active.EffectiveFilter is not > 0)
        {
            CurrentPhaseResult = PhaseResult.ScopeChanged;
            return;
        }
        var source = visit.Origin with { RawFilter = active.LayoutFilter, EffectiveFilter = active.EffectiveFilter.Value };
        string? donor = TerritoryBg(source.Territory);
        if (donor == null) { CurrentPhaseResult = PhaseResult.SceneNotReady; return; }
        var options = PhaseOptions(donor, visit.Origin);
        var request = new PhaseRequest(source, visit.Origin, true);
        try { DispatchCurrentMapPhase(request, visit.Origin.Territory, options.Background, visit.Origin.RawFilter); }
        catch (DrawTeardownException exception)
        {
            log.Error(exception, "[HMSync] Native map return draw teardown interrupted before LoadZone. Restoring the already processed objects.");
            CurrentPhaseResult = PhaseResult.DrawTeardownInterrupted;
        }
        catch (Exception exception)
        {
            log.Error(exception, "[HMSync] Current-map native restore dispatch failed.");
            CurrentPhaseResult = PhaseResult.CreateSceneMissing;
        }
    }

    internal PhaseResult PollCurrentMapPhase()
    {
        if (interruptedDrawCount != 0)
        {
            if (NativeTravelSerial != interruptedDrawTravel) interruptedDrawCount = 0;
            else if (Environment.TickCount64 >= settleDeadline)
            {
                interruptedDrawCount = 0;
                log.Warning("[HMSync] Could not verify all object redraws after interrupted scene teardown.");
                return CurrentPhaseResult = PhaseResult.TimedOut;
            }
            else if (DrawsReady(interruptedDrawCount, false)) interruptedDrawCount = 0;
        }
        if (mapPhaseVisit is not { } visit) return CurrentPhaseResult;
        if (visit.TravelSerial != NativeTravelSerial)
        {
            ForgetCurrentMapPhase();
            return CurrentPhaseResult = PhaseResult.ScopeChanged;
        }
        if (mapPhaseConfirmation == null) return CurrentPhaseResult;
        var result = mapPhaseConfirmation.Observe(ReadActiveScene(), Environment.TickCount64);
        if (!result.HasValue) return CurrentPhaseResult;
        if (!result.Value)
        {
            mapPhaseConfirmation = null;
            return CurrentPhaseResult = PhaseResult.TimedOut;
        }
        if (!DrawsReady(settlingDraws.Length, true)) return CurrentPhaseResult;
        if (objectTable.LocalPlayer is not { Address: not 0 } player || player.GameObjectId != settlingActor.Id ||
            ((Character*)player.Address)->MoveController.MovementState != MovementStateOptions.Normal)
        {
            mapPhaseConfirmation = null;
            return CurrentPhaseResult = PhaseResult.ActorUnavailable;
        }
        var actual = player.Position;
        float dx = actual.X - settlingActor.Position.X, dy = actual.Y - settlingActor.Position.Y, dz = actual.Z - settlingActor.Position.Z;
        bool aligned = dx * dx + dy * dy + dz * dz <= .0025f &&
            MathF.Abs(MathF.IEEERemainder(player.Rotation - settlingActor.Facing, MathF.Tau)) <= .025f;
        if (!aligned && !anchorWasApplied)
        {
            anchorWasApplied = true;
            var native = (GameObject*)player.Address;
            native->SetPosition(settlingActor.Position.X, settlingActor.Position.Y, settlingActor.Position.Z);
            native->SetRotation(settlingActor.Facing);
            return CurrentPhaseResult;
        }
        mapPhaseConfirmation = null;
        if (!aligned) return CurrentPhaseResult = PhaseResult.ActorMoved;
        return CurrentPhaseResult = restoringPhase ? PhaseResult.Restored : PhaseResult.Loaded;
    }

    internal void ForgetCurrentMapPhase()
    {
        mapPhaseVisit = null;
        mapPhaseConfirmation = null;
        mapPhaseRequest = null;
        settlingDraws = [];
        interruptedDrawCount = 0;
        redrawRequested.Clear();
        CurrentPhaseResult = PhaseResult.Idle;
    }
}
