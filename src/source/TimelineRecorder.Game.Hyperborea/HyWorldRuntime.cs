#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Ui;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TimelineRecorder.Game.Hyperborea;

// Hyperborea Utils.LoadZone / SwitchTo / Revert and Hyperborea.ApplyFestivals (1279c624,
// BSD-3-Clause). HySceneIsolation owns the HY session; the layout readback checks stay native.
internal sealed unsafe partial class HyWorldRuntime(IFramework framework, IClientState client, IObjectTable objects,
    ICondition conditions, IDataManager data, ISigScanner scanner, IPluginLog log, Func<bool> prepareScene,
    HyDepartingScenePositions? departingPositions = null, HySceneIsolation? isolation = null)
{
    private enum Travel { Idle, Loading, Visiting, Returning, Restoring }
    private readonly record struct LayoutIdentity(uint GameTerritory, uint LayoutTerritory, uint LayoutId, uint Filter,
        uint GameFilter, uint ContentCondition);
    private sealed record Origin(LayoutIdentity Layout, nint Player, ulong PlayerId, Vector3 Position, float Yaw,
        byte Weather, float WeatherTransition, ushort? Bgm, GameMain.Festival[] Festivals);
    private sealed record Phase(byte Weather, GameMain.Festival[] Festivals, ushort? Bgm);
    private readonly record struct InterruptedDraw(int Slot, nint Address, ulong Id, uint Entity, uint BaseId,
        bool EnableRequested = false);

    private readonly Lazy<HyMapCatalog> catalog = new(() => HyMapCatalog.Load(data));
    private HyNativeEntries? native;
    private Origin? origin;
    private HyMap? destination;
    private LayoutIdentity? departure;
    private Travel travel;
    private Phase? phase;
    private Vector3? landing;
    private bool applied, returnSubmitted, restoreApplied;
    private long until, layoutReadyAt;
    private nint interruptedLayout;
    private readonly List<InterruptedDraw> interruptedDraws = [];
    private long nextEntryCheck;
    private long isolationLostAt;

    internal HyMapCatalog Catalog => catalog.Value;
    internal MirrorDutyLayout? ReadDutyViewingLayout(MirrorLayoutSample sample)
    {
        if (sample.Identity == null || !CanControlActor || origin is not { } saved ||
            destination is not { } map || RoomDutySource is not { } source ||
            source.Territory != map.Id ||
            BlockReason(entering: false) != null || !IsOriginalPlayer(saved)) return null;
        var active = ReadLayout();
        if (!OwnsLayoutTerritory(active, map)) return null;
        uint content = ReadDutyContentId(map.Id);
        var gameContent = GameMain.Instance()->CurrentContentFinderConditionId;
        if (content != source.Content || gameContent != 0 && gameContent != content ||
            active.ContentCondition != 0 && active.ContentCondition != content) return null;
        var local = new MirrorDutyLayout(map.Id, (ushort)content)
            { ExplicitLocalFilter = active.LayoutTerritory == 0 };
        return local with { Layers = DutyLayers?.Read(local, (nint)ActiveLayout(), lastRequestedNativeFilter) ?? default };
    }

    private uint ReadDutyContentId(uint territory) =>
        data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().TryGetRow(territory, out var row)
            ? row.ContentFinderCondition.RowId : 0;
    private bool IsOriginalPlayer(Origin saved) => objects.LocalPlayer is { } player &&
        player.Address == saved.Player && player.GameObjectId == saved.PlayerId;
    internal bool Busy => filterTravel != null || travel is Travel.Loading or Travel.Returning or Travel.Restoring;
    internal bool Enabled { get; private set; }
    internal bool CanControlActor => Enabled && travel == Travel.Visiting && filterTravel == null && HasSceneIsolation;
    // HY session state first. A literally detached transport (offline QA) still counts,
    // but the reverse is not true: an online client is a valid HY host.
    internal bool HasSceneIsolation => isolation is { OwnsScene: true } || LocalGameTransport.IsDetached();
    internal bool HasVisit => origin != null;
    internal HyMap? Destination => destination;
    internal uint MapVisitSerial { get; private set; }
    internal string Status { get; private set; } = "";
    internal string? EntryBlockReason { get; private set; }

    private const uint InnIntendedUse = 2;
    private static string InnEntryMessage => UiText.T(
        "公开版请在旅馆客房内开启自由世界。",
        "Open Free World from an inn room in the public build.",
        "公開版の自由世界は宿屋の客室から開始してください。");

    internal static bool AllowsNewVisit(IDataManager data, uint territory)
    {
#if AAA_PUBLIC_BUILD
        return data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().TryGetRow(territory, out var row) &&
            row.TerritoryIntendedUse.RowId == InnIntendedUse;
#else
        return true;
#endif
    }

    internal string? PublicEntryRestriction =>
        HasVisit || AllowsNewVisit(data, client.TerritoryType) ? null : InnEntryMessage;

    internal bool IsCurrentTerritory(uint territory) => client.TerritoryType == territory;

    private string? CheckNewTravel(bool continuing, bool stayInArea)
    {
        if (BlockReason(entering: !continuing && !stayInArea) is { } reason) return reason;
        return continuing || AllowsNewVisit(data, ReadLayout().GameTerritory) ? null : InnEntryMessage;
    }

    internal void RequestEntryCheck()
    {
        long now = Environment.TickCount64;
        if (origin != null || now < nextEntryCheck) return;
        nextEntryCheck = now + 1000;
        _ = framework.RunOnFrameworkThread(() =>
        {
            // Surface the HY session prerequisites before the user picks a map: the live
            // connection needs a pinned client build, not a literal network disconnect.
            EntryBlockReason = PublicEntryRestriction ??
                (LocalGameTransport.IsDetached() ? null : isolation?.CheckAvailability()) ??
                CheckNewTravel(continuing: false, stayInArea: false) ?? CheckMapEntries();
        });
    }

    private string? CheckMapEntries()
    {
        native ??= HyNativeEntries.TryOpen(scanner);
        return native?.LiveEntriesMatch() == true ? null : "当前客户端的普通地图加载或恢复入口不可用。";
    }

    internal void QueueEnter(HyMap map, int stage) =>
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (Busy) return;
            Enter(map, stage, map.ExplorationSpawn);
            if (Busy)
            {
                ClearRoomArea();
                RequestRoomDutyFilter(null);
            }
        });

    internal void QueuePhase(int stage) =>
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (!CanControlActor || destination == null || BlockReason(entering: false) != null ||
                !TryParsePhase(destination, stage, out var selected)) return;
            RestoreRoomDutyPhase();
            phase = selected;
            applied = false;
            landing = null;
            manualPhaseFilter = ReadLayout().GameFilter;
            StartWaiting();
        });

    internal void QueueReturn() => _ = framework.RunOnFrameworkThread(RequestReturn);

    private void Enter(HyMap map, int stage, Vector3 position, bool stayInArea = false)
    {
        bool continuing = travel == Travel.Visiting;
        if (travel != Travel.Idle && !continuing || !ValidPosition(position) ||
            Catalog.Find(map.Id) != map || map.IsHousing ||
            !TryParsePhase(map, stage, out var requested) || !data.FileExists(map.LayoutPath))
        {
            Status = "地图、阶段或出生位置未通过校验。";
            return;
        }

        try
        {
            if ((CheckNewTravel(continuing, stayInArea) ?? CheckMapEntries()) is { } before) { Status = before; return; }
            if (!stayInArea && ReadLayout().GameTerritory == map.Id)
            {
                if (continuing && destination == map) QueuePhase(stage);
                else Status = "已在此区域。";
                return;
            }
            var current = ReadLayout();
            var entry = CaptureOrigin(objects.LocalPlayer!);
            if (!ValidPosition(entry.Position) || !float.IsFinite(entry.Yaw))
            { Status = "等待有效的原地图返场位置。"; return; }
            if (!stayInArea && !prepareScene()) { Status = "等待坐骑、飞行或当前演出结束后加载地图。"; return; }
            // Recheck after director cleanup, before retaining addresses and invoking native code.
            if (CheckNewTravel(continuing, stayInArea) is { } changed) { Status = changed; return; }
            if (!IsOriginalPlayer(entry) || current != ReadLayout() ||
                stayInArea && (current.GameTerritory != map.Id || conditions[ConditionFlag.InCombat] ||
                    conditions[ConditionFlag.OccupiedInEvent] || conditions[ConditionFlag.Unconscious]) ||
                continuing && (origin is not { } saved || !IsOriginalPlayer(saved) ||
                    destination is not { } visited || !OwnsLayoutTerritory(current, visited)))
            {
                Status = "启用自由世界时的角色或地图已变化，已取消加载。";
                return;
            }
            // HY owns its own scene session: the live connection is detached here (outgoing
            // zone traffic suppressed, heartbeat pinned to the origin) instead of asking
            // LocalGameTransport for a literal disconnected game. Offline QA needs nothing.
            if (!continuing || isolation is { OwnsScene: false })
            {
                if (isolation is null && !LocalGameTransport.IsDetached())
                {
                    Status = "HY 场景隔离模块未初始化。";
                    return;
                }
                else if (isolation is not null && !LocalGameTransport.IsDetached())
                {
                    // A lost session is re-pinned to the retained origin, never to the map we
                    // are currently visiting, so the live connection never sees a teleport.
                    var anchor = origin ?? entry;
                    if (isolation.Acquire(anchor.Position, anchor.Yaw) is { } isolationFailure)
                    {
                        Status = isolationFailure;
                        return;
                    }
                }
            }
            if (!stayInArea && !PrepareStandEventDeparture())
            {
                if (!continuing) isolation?.Release();
                return;
            }
            origin ??= entry;
            Enabled = true;
            destination = map;
            if (stayInArea)
            {
                travel = Travel.Visiting;
                Status = "已启用当前区域的自由世界移动。";
                return;
            }
            departure = current;
            landing = position;
            phase = requested;
            manualPhaseFilter = 0;
            applied = false;
            StartWaiting();
            Dispatch(map.Id, 0);
            log.Information("AAA HY dispatched native map {Territory}, starting at {Origin}", map.Id, current);
        }
        catch (Exception e)
        {
            log.Error(e, "AAA HY could not start native map travel.");
            Status = "地图切换启动失败。";
            if (origin != null) RequestReturn();
            else isolation?.Release();
        }
    }

    private void StartWaiting()
    {
        travel = Travel.Loading;
        layoutReadyAt = 0;
        until = Environment.TickCount64 + 60_000;
        Status = "等待原生地图与阶段读回。";
    }

    internal void RequestReturn()
    {
        if (origin == null)
        {
            Clear();
            return;
        }
        if (travel is Travel.Returning or Travel.Restoring) return;
        RestoreRoomDutyEffects();
        RestoreRoomDutyPhase();
        // Retain the exact last selector for validating departure from an explicitly loaded layout.
        filterTravel = null;
        filterOrigin = null;
        filterFollow.Set(null, Environment.TickCount64);
        travel = Travel.Returning;
        Status = "等待安全返场。";
    }

    internal string? BlockReason(bool entering)
    {
        if (GameFramework.Addresses.Instance.Value == 0 || GameMain.Addresses.Instance.Value == 0 ||
            LayoutWorld.Addresses.Instance.Value == 0 || EventFramework.Addresses.Instance.Value == 0 ||
            EnvManager.Addresses.Instance.Value == 0)
            return "当前场景的原生接口尚不可用。";
        if (client.IsGPosing || conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51] ||
            conditions[ConditionFlag.WatchingCutscene] || conditions[ConditionFlag.OccupiedInCutSceneEvent] ||
            objects.LocalPlayer is not { Address: not 0 } || GameMain.Instance() == null ||
            EnvManager.Instance() == null || EventFramework.Instance() == null)
            return "等待本地演员、过场和地图转场就绪。";
        var layout = ActiveLayout();
        var game = GameMain.Instance();
        if (layout == null || layout->InitState != 7 || !FestivalIdle(layout) ||
            game->TerritoryLoadState != 2 || game->TerritoryTransitionState is not (0 or 2))
            return "等待原生布局、筛选层和节庆稳定。";
        if (!entering) return null;

        var identity = ReadLayout();
        // The origin must still be identifiable and reloadable by territory on return.
        if (identity.GameTerritory == 0 || identity.GameTerritory != identity.LayoutTerritory ||
            identity.GameFilter != 0 || identity.ContentCondition != 0)
            return "当前地图布局或副本状态无法确认安全返场。";
        if (conditions[ConditionFlag.InCombat] || conditions[ConditionFlag.OccupiedInEvent])
            return "等待当前战斗或交互结束后接管场景。";
        return null;
    }

    internal void Advance()
    {
        if (!conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51])
            departingPositions?.Prune(objects);
        if (Enabled && origin == null && !HasSceneIsolation) Clear();
        // A transient dispatcher rebuild must not abort a visit; only a sustained loss does.
        if (Enabled && !LocalGameTransport.IsDetached() && isolation is { OwnsScene: false })
        {
            if (isolationLostAt == 0) isolationLostAt = Environment.TickCount64;
            else if (Environment.TickCount64 - isolationLostAt >= 1500)
            {
                log.Warning("AAA HY scene isolation was lost; releasing and returning to the original map.");
                isolation?.Release();
                isolationLostAt = 0;
                RequestReturn();
            }
        }
        else isolationLostAt = 0;
        if (restoreRoomDutyEffects && CanControlActor) RestoreRoomDutyEffects();
        if (restoreRoomPhase && CanControlActor) RestoreRoomDutyPhase();
        if (origin is not { } saved || destination is not { } map) return;
        long now = Environment.TickCount64;
        if (travel == Travel.Loading && now >= until) RequestReturn();
        if (filterTravel is { } stage && now >= stage.Deadline)
        {
            log.Warning("AAA HY did not confirm duty filter {Filter}; returning to the original world.", stage.Target.Raw);
            RequestReturn();
        }
        if (BlockReason(entering: false) is { } reason) { layoutReadyAt = 0; Status = reason; return; }
        if (objects.LocalPlayer is not { } player || player.Address != saved.Player || player.GameObjectId != saved.PlayerId)
        {
            Status = "原生角色生命周期改变，停止写入。";
            return;
        }

        var active = ReadLayout();
        var layout = ActiveLayout();
        var env = EnvManager.Instance();
        if (travel is Travel.Returning or Travel.Restoring)
        {
            if (active != saved.Layout)
            {
                if (returnSubmitted || !OwnsLayoutTerritory(active, map) && active != departure)
                    return;
                if (!prepareScene())
                {
                    Status = "等待坐骑、飞行或当前演出结束后恢复原地图。";
                    return;
                }
                if (BlockReason(entering: false) != null || !PrepareStandEventDeparture()) return;
                Dispatch(saved.Layout.GameTerritory, saved.Layout.GameFilter);
                returnSubmitted = true;
                return;
            }
            if (!restoreApplied)
            {
                if (!prepareScene()) return;
                if (ReadLayout() != saved.Layout || !IsOriginalPlayer(saved)) return;
                var obj = (GameObject*)player.Address;
                obj->SetPosition(saved.Position.X, saved.Position.Y, saved.Position.Z);
                obj->SetRotation(saved.Yaw);
                env->ActiveWeather = saved.Weather;
                env->TransitionTime = saved.WeatherTransition;
                ApplyFestivals(layout, saved.Festivals);
                SetMusic(saved.Bgm);
                restoreApplied = true;
                travel = Travel.Restoring;
                return;
            }
            if (!RestoreInterruptedDraws(layout) || env->ActiveWeather != saved.Weather ||
                !FestivalsMatch(layout, saved.Festivals) || Vector3.DistanceSquared(player.Position, saved.Position) > .25f ||
                MathF.Abs(MathF.IEEERemainder(player.Rotation - saved.Yaw, MathF.Tau)) > .1f ||
                saved.Bgm is ushort oldMusic && ReadMusic() != oldMusic)
                return;
            log.Information("AAA HY read back restored native map {Layout}", active);
            Clear();
            Status = "已读回原地图、出生坐标、朝向与环境。";
            return;
        }
        if (travel == Travel.Visiting)
        {
            AdvanceRoomArrival();
            AdvanceDutyFilter(map, active, player);
            return;
        }
        if (travel != Travel.Loading || !OwnsLayoutTerritory(active, map) || active == departure ||
            active.GameFilter != manualPhaseFilter) { layoutReadyAt = 0; return; }
        if (layoutReadyAt == 0) { layoutReadyAt = Environment.TickCount64; return; }
        if (Environment.TickCount64 - layoutReadyAt < 1000 || !RestoreInterruptedDraws(layout)) return;
        if (!applied)
        {
            if (phase is { } selected) ApplyPhase(layout, env, selected);
            if (landing is { } point)
            {
                var actor = (GameObject*)player.Address;
                actor->SetPosition(point.X, point.Y, point.Z);
                if (Vector3.DistanceSquared(actor->Position, point) > .25f)
                    log.Warning("AAA HY did not confirm the requested spawn on map {Territory}.", map.Id);
            }
            applied = true;
            return;
        }
        if (phase is { } selectedPhase && !PhaseMatches(layout, env, selectedPhase)) return;
        travel = Travel.Visiting;
        if (departure.HasValue) MapVisitSerial++;
        departure = null;
        Status = $"已加载地图 {map.Id}。";
        log.Information("AAA HY read back destination {Layout}", active);
    }

    private bool PrepareDutyFilterTravel(LayoutIdentity before, uint target, ICharacter player)
    {
        var expectedAddress = player.Address;
        var expectedId = player.GameObjectId;
        var layoutAddress = (nint)ActiveLayout();
        if (native?.LiveEntriesMatch() != true || !prepareScene() ||
            BlockReason(entering: false) != null || (nint)ActiveLayout() != layoutAddress ||
            ReadLayout() != before || HasFilterPrefetchConflict(before, target) ||
            objects.LocalPlayer is not { } current || current.Address != expectedAddress ||
            current.GameObjectId != expectedId || !IsGrounded(current) ||
            !ValidPosition(current.Position) || !float.IsFinite(current.Rotation))
            return false;
        return PrepareStandEventDeparture();
    }

    private void LogDutyFilter(uint raw, uint layer, bool restored) =>
        log.Information("AAA HY read back room stage: raw={Raw} layer={Layer} restored={Restored}", raw, layer, restored);

    private bool PrepareStandEventDeparture()
    {
        var manager = StandObjectManager.Addresses.Instance.Value == 0 ? null : StandObjectManager.Instance();
        var world = LayoutWorld.Instance();
        if (native == null || manager == null || world == null ||
            !HyNativeEntries.IsReadable((nint)manager, (nuint)sizeof(StandObjectManager)))
        {
            Status = "当前地图的原生场景对象管理器不可用。";
            return false;
        }

        // Stand-event objects can be absent from Dalamud's object table. Retire
        // their layout-backed attachments while the original layout is still alive.
        var slots = manager->EventObjects;
        Span<int> retiring = stackalloc int[slots.Length];
        Span<nint> groups = stackalloc nint[slots.Length];
        int count = 0;
        for (int i = 0; i < slots.Length; ++i)
        {
            var entry = slots[i].Value;
            if (entry == null) continue;
            long offset = (nint)entry - (nint)manager->EventObjectMemory;
            long stride = manager->EventObjectSize;
            if (manager->EventObjectMemory == null || stride < sizeof(EventObject) ||
                offset < 0 || offset % stride != 0 || offset / stride >= slots.Length ||
                !HyNativeEntries.IsReadable((nint)entry, (nuint)sizeof(EventObject)))
            {
                Status = $"切图前无法核对原生场景对象槽 {i}。";
                return false;
            }
            var actor = &entry->GameObject;
            var group = actor->SharedGroupLayoutInstance;
            if (group == null) continue;
            if (!HyNativeEntries.IsReadable((nint)group, (nuint)sizeof(ILayoutInstance)) ||
                !HyNativeEntries.IsReadable((nint)actor->VirtualTable, 61 * (nuint)sizeof(nint)) ||
                !native.IsGameFunction((nint)actor->VirtualTable->Terminate))
            {
                Status = $"切图前无法确认场景对象槽 {i} 的共享组或清理入口。";
                return false;
            }
            var groupTable = *(nint**)group;
            if (!HyNativeEntries.IsReadable((nint)groupTable, 3 * (nuint)sizeof(nint)) ||
                !native.IsGameFunction(groupTable[0]) || !native.IsGameFunction(groupTable[2]))
            {
                Status = $"切图前发现槽 {i} 的场景共享组已失效。";
                return false;
            }
            var owner = group->Layout;
            if (owner == null) continue;
            if ((owner != world->ActiveLayout && owner != world->GlobalLayout) ||
                !HyNativeEntries.IsReadable((nint)owner, (nuint)sizeof(LayoutManager)) || owner->InitState != 7 ||
                groups[..count].Contains((nint)group))
            {
                Status = $"切图前无法确认槽 {i} 的共享组仍归属当前布局。";
                return false;
            }
            groups[count] = (nint)group;
            retiring[count++] = i;
        }
        if (count == 0) return true;
        if (!native.TryResolveStandEventRetirement(out nint entryPoint))
        {
            Status = "当前客户端的原生场景对象退场入口无法确认。";
            return false;
        }

        var retire = (delegate* unmanaged<StandObjectManager*, int, byte, void>)entryPoint;
        foreach (int slot in retiring[..count])
        {
            retire(manager, manager->Characters.Length + slot, 0);
            if (slots[slot].Value == null) continue;
            Status = $"场景对象槽 {slot} 未完成退场，已暂停切图。";
            return false;
        }
        log.Information("AAA HY retired {Count} stand events before releasing the outgoing layout.", count);
        return true;
    }

    private void Dispatch(uint id, uint filter)
    {
        if (native == null || !native.LiveEntriesMatch() || BlockReason(entering: false) != null)
            throw new InvalidOperationException("HY lost exclusive native map ownership.");
        RestoreRoomDutyEffects();
        departingPositions?.Prepare(objects);
        var events = EventFramework.Instance();
        interruptedDraws.Clear();
        interruptedLayout = (nint)ActiveLayout();
        foreach (var actor in objects)
        {
            if (actor.Address == 0) continue;
            var obj = (GameObject*)actor.Address;
            if (obj->DrawObject == null || obj->SharedGroupLayoutInstance != null ||
                (obj->RenderFlags & VisibilityFlags.Model) != 0) continue;
            interruptedDraws.Add(new(actor.ObjectIndex, actor.Address, actor.GameObjectId, actor.EntityId, actor.BaseId));
            obj->DisableDraw();
        }
        native.Load(GameMain.Instance(), events, checked((ushort)id), filter);
    }

    private bool RestoreInterruptedDraws(LayoutManager* layout)
    {
        for (int i = interruptedDraws.Count - 1; i >= 0; --i)
        {
            var previous = interruptedDraws[i];
            if ((nint)layout != interruptedLayout && objects.LocalPlayer?.Address != previous.Address)
            {
                interruptedDraws.RemoveAt(i);
                continue;
            }
            if (objects[previous.Slot] is not { } actor || actor.Address != previous.Address ||
                actor.GameObjectId != previous.Id || actor.EntityId != previous.Entity || actor.BaseId != previous.BaseId)
            {
                interruptedDraws.RemoveAt(i);
                continue;
            }
            var obj = (GameObject*)actor.Address;
            if (obj->DrawObject != null && (obj->RenderFlags & VisibilityFlags.Model) == 0)
                interruptedDraws.RemoveAt(i);
            else if (!previous.EnableRequested && obj->VirtualTable != null && obj->VirtualTable->EnableDraw != null &&
                GameObject.MemberFunctionPointers.IsReadyToDraw != null && obj->IsReadyToDraw())
            {
                interruptedDraws[i] = previous with { EnableRequested = true };
                obj->EnableDraw();
            }
        }
        return interruptedDraws.Count == 0;
    }

    private static Origin CaptureOrigin(ICharacter player)
    {
        var env = EnvManager.Instance();
        return new(ReadLayout(), player.Address, player.GameObjectId, player.Position, player.Rotation,
            env->ActiveWeather, env->TransitionTime, ReadMusic(), ReadFestivals(ActiveLayout()));
    }

    internal void Clear()
    {
        Enabled = false;
        ClearRoomArea();
        origin = null;
        destination = null;
        departure = null;
        phase = null;
        landing = null;
        interruptedDraws.Clear();
        ForgetRoomDutyPhase();
        dutyEffectLease = null;
        restoreRoomDutyEffects = false;
        ClearDutyFilterVisit();
        returnSubmitted = restoreApplied = applied = false;
        travel = Travel.Idle;
        Status = "";
        isolation?.Release();
    }

    internal void ReleaseAfterLogout()
    {
        isolation?.Release();
        departingPositions?.Reset();
    }

    internal void Dispose()
    {
        isolation?.Release();
        departingPositions?.Dispose();
    }

    private static LayoutManager* ActiveLayout()
    {
        var world = LayoutWorld.Instance();
        return world == null ? null : world->ActiveLayout;
    }

    private static LayoutIdentity ReadLayout()
    {
        var layout = ActiveLayout();
        var game = GameMain.Instance();
        return new(game->CurrentTerritoryTypeId, layout->TerritoryTypeId, layout->Id, layout->LayerFilterKey,
            game->CurrentTerritoryFilterKey, layout->CfcId);
    }

    private static bool TryParsePhase(HyMap map, int stage, out Phase? result)
    {
        result = null;
        if (stage == -1) return true;
        if ((uint)stage >= (uint)map.Phases.Length) return false;
        var row = map.Phases[stage];
        if (row.Weather > byte.MaxValue || row.Festivals.Length > 8) return false;
        var festivals = new List<GameMain.Festival>();
        foreach (var item in row.Festivals)
        {
            string[] fields = item.Split('/');
            if (fields.Length != 2 || !ushort.TryParse(fields[0], out ushort id) || id == 0 ||
                !int.TryParse(fields[1], out int phase) || phase is < -1 or > ushort.MaxValue ||
                festivals.Any(festival => festival.Id == id)) return false;
            festivals.Add(new() { Id = id, Phase = unchecked((ushort)phase) });
        }
        result = new((byte)row.Weather, festivals.ToArray(), row.Bgm);
        return true;
    }

    private static void ApplyPhase(LayoutManager* layout, EnvManager* env, Phase selected)
    {
        env->ActiveWeather = selected.Weather;
        env->TransitionTime = .5f;
        ApplyFestivals(layout, selected.Festivals);
        SetMusic(selected.Bgm);
    }

    private static bool PhaseMatches(LayoutManager* layout, EnvManager* env, Phase selected)
    {
        return env->ActiveWeather == selected.Weather && FestivalsMatch(layout, selected.Festivals) &&
            (selected.Bgm is not ushort music || ReadMusic() == music);
    }

    private static GameMain.Festival[] ReadFestivals(LayoutManager* layout)
    {
        var result = new List<GameMain.Festival>();
        foreach (var item in layout->ActiveFestivals)
            if (item.Id != 0) result.Add(item);
        return result.OrderBy(item => item.Id).ToArray();
    }

    private static bool FestivalsMatch(LayoutManager* layout, GameMain.Festival[] expected) =>
        FestivalIdle(layout) && ReadFestivals(layout).SequenceEqual(expected.OrderBy(item => item.Id));

    private static bool FestivalIdle(LayoutManager* layout) =>
        layout->FestivalStatus is 0 or 5 && !layout->InsideFestivalTransitionLayerUpdate;

    private static void ApplyFestivals(LayoutManager* layout, GameMain.Festival[] festivals)
    {
        Span<GameMain.Festival> values = stackalloc GameMain.Festival[8];
        values.Clear();
        festivals.AsSpan().CopyTo(values);
        fixed (GameMain.Festival* p = values) layout->SetActiveFestivals(p);
    }

    private static ushort? ReadMusic() => NativeDutyEffects.ReadTerritoryMusic();

    private static void SetMusic(ushort? music)
    {
        if (music is ushort value && BGMSystem.MemberFunctionPointers.SetBGM != null)
            BGMSystem.SetBGM(value, 11);
    }

    internal static bool ValidPosition(Vector3 p) =>
        float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) &&
        MathF.Abs(p.X) <= 10000 && MathF.Abs(p.Y) <= 10000 && MathF.Abs(p.Z) <= 10000;
}
