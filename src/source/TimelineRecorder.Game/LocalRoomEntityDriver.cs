#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using NativeLayout = FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutWorld;

namespace TimelineRecorder.Game;

// Local allocation adapted from Simulant 04e74fe EntitySpawner and CGF
// 1355bb7 NativeBattleNpc. No receive handler, packet, or server identity is involved.
internal sealed unsafe partial class LocalRoomEntityDriver(IClientState client, IObjectTable objects, ICondition condition,
    IFramework framework, IDataManager data, IPluginLog log, ITargetManager targets,
    IRemoteCarrierInteractions? interactions = null) : IDisposable
{
    private sealed record Entry(ActorBinding Binding, Allocation Allocation, LocalRoomEntityRegistry.Lease Lease,
        LocalRoomEntityRegistry.Observation Identity)
    {
        internal int DrawTicks;
        internal bool DrawRequested;
        internal bool Ready;
        internal bool VisibleReported;
        internal bool RegistrationReported;
        internal bool RemotePresentation;
        internal bool RemoteVisible;
        internal (long Revision, bool Visible)? PresentationReadback;
        internal bool RoomHostilityApplied;
        internal bool DutyHostile;
        internal bool OriginalHostility;
        internal bool ModelNeedsRebind;
        internal long ModelRevision;
        internal bool NpcNameplate;
        internal MirrorNativeActorKind StandaloneNpcKind;
        internal string? RemoteName;
        internal long RegistrationDeadline;
        internal readonly RemoteNameplateState Nameplate = new();
        internal ActorRootKeyframe? Initial;
        internal ActorRootKeyframe? Placement;
        internal nint PlacedDrawObject;
        internal BNpcAppearanceData? PendingUpstreamAppearance;
        internal ModelOutline BodyOutline;
        internal ModelOutline MountOutline;
        internal readonly NativeMountTransition Mount = new();
    }

    private readonly Dictionary<ushort, Entry> owned = [];
    private readonly HashSet<long> retired = [];
    private readonly LocalRoomEntityRegistry registry = new();
    private readonly LocalRoomTargetRecovery targetRecovery = new(targets, slot => slot < objects.Length ? objects[slot] : null);
    private IRemoteCarrierInteractions? remoteInteractions = interactions;
    private long nextRegistrationRead;

    internal string Status { get; private set; } = "等待生成本地原生载体。";
    internal bool CanUseNativeRoomBackend => ReadCreationIssue(remotePresentation: true) == null;
    internal bool RemotePresentationEnabled => remoteInteractions != null;
    internal string? TargetPlacement { get; private set; }
    internal Func<bool>? CanReadDetachedScene { private get; init; }
    internal Func<ActorBinding, bool>? IsRemoteAppearanceRedrawing { private get; set; }
    internal System.Action<ActorBinding>? ReleasePresentation { private get; set; }
    internal System.Action<ActorBinding>? ReleaseRemoteEffects { private get; set; }
    internal void ReportSampleIssue(string issue) => Status = issue;

    internal void EnableRemotePresentation(IGameInteropProvider interop) =>
        remoteInteractions ??= new RemoteCarrierInteractions(interop, data, OwnsRemoteInteractionAddress,
            OwnsRemoteInteractionId);

    internal bool OwnsRemoteInteractionAddress(nint address) => address != 0 && InScene &&
        (owned.Values.Any(entry => entry.Identity.Address == address && Current(entry)) ||
         failedAllocations.Any(pending => pending.Identity is { } identity && identity.Address == address &&
             MatchesPendingInteractionAllocation(pending, identity)));

    internal bool OwnsRemoteInteractionId(ulong id) => id != 0 && InScene &&
        (owned.Values.Any(entry => entry.Identity.ObjectId == id && Current(entry)) ||
         failedAllocations.Any(pending => pending.Identity is { } identity && identity.ObjectId == id &&
             MatchesPendingInteractionAllocation(pending, identity)));

    internal void RunOnFramework(System.Action action)
    {
        if (framework.IsInFrameworkUpdateThread) action();
        else _ = framework.RunOnFrameworkThread(action);
    }

    private string? ReadCreationIssue(bool remotePresentation)
    {
        if (!framework.IsInFrameworkUpdateThread) return "等待游戏更新线程。";
        if (ClientObjectManager.Addresses.Instance.Value == 0 || GameObjectManager.Addresses.Instance.Value == 0 ||
            ClientObjectManager.MemberFunctionPointers.CreateBattleCharacter == null ||
            ClientObjectManager.MemberFunctionPointers.GetObjectByIndex == null ||
            ClientObjectManager.MemberFunctionPointers.DeleteObjectByIndex == null ||
            CharacterSetupContainer.MemberFunctionPointers.CopyFromCharacter == null ||
            !remotePresentation && Character.MemberFunctionPointers.SetMode == null ||
            GameObjectManager.ObjectArrays.MemberFunctionPointers.GetObjectByGameObjectId == null ||
            GameObject.MemberFunctionPointers.IsReadyToDraw == null ||
            GameObject.MemberFunctionPointers.SetPosition == null || GameObject.MemberFunctionPointers.SetRotation == null)
            return "当前 SDK 缺少本地原生创建或移动入口。";
        if (!Stable || Scene() == 0 || objects.LocalPlayer is not { Address: not 0 })
            return "等待普通场景加载完成。";
        if (remotePresentation && remoteInteractions == null) return "原生镜像交互保护尚未连接。";
        return failedAllocations.Count == 0 ? null : "上次生成留下待回收分配。";
    }

    internal string CreationStatus => ReadCreationIssue(remotePresentation: true) ?? Status;

    private bool InScene => framework.IsInFrameworkUpdateThread &&
        !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] &&
        (client.IsLoggedIn || CanReadDetachedScene?.Invoke() == true);
    private bool Stable => InScene && !client.IsGPosing;

    private static nint Scene()
    {
        if (NativeLayout.Addresses.Instance.Value == 0) return 0;
        var world = NativeLayout.Instance();
        return world == null ? 0 : (nint)world->ActiveLayout;
    }

    internal ActorBinding? Create(MirrorNativeActorKind kind, uint baseId, uint nameId, string name, ActorRootKeyframe? initial,
        bool standalone = false, bool remotePresentation = false, bool dutyHostile = false)
    {
        if (ReadCreationIssue(remotePresentation) is { } issue) { Status = issue; return null; }
        nint layout = Scene();
        var player = objects.LocalPlayer!;
        if (kind is not (MirrorNativeActorKind.Player or MirrorNativeActorKind.Npc or MirrorNativeActorKind.Hostile))
        { Status = "原生单位分类不可用。"; return null; }
        bool isPlayer = kind == MirrorNativeActorKind.Player;
        uint expectedModel = 0;
        if (!isPlayer)
        {
            bool hasTemplate = baseId != 0 && nameId != 0 && data.GetExcelSheet<BNpcBase>().TryGetRow(baseId, out var npc) &&
                (expectedModel = npc.ModelChara.RowId) != 0 && data.GetExcelSheet<BNpcName>().HasRow(nameId);
            bool canInitializeNpc = CharacterSetupContainer.MemberFunctionPointers.SetupBNpc != null;
            if (!hasTemplate || !canInitializeNpc)
            {
                if (!remotePresentation)
                {
                    Status = hasTemplate ? "当前 SDK 缺少战斗 NPC 初始化入口。" : "本机没有匹配的原生战斗 NPC 资料。";
                    return null;
                }
                // Scene NPCs and custom templates can use the verified V1.1 player shell.
                // The published appearance and original NPC classification are applied separately.
                isPlayer = true;
            }
        }
        var manager = ClientObjectManager.Instance();
        var table = GameObjectManager.Instance();
        if (manager == null || table == null) return null;
        if (isPlayer && remotePresentation)
        {
            var draw = ((Character*)player.Address)->GameObject.DrawObject;
            if (draw == null || draw->LoadState != 3)
            { Status = "正在等待本机源角色的模型就绪。"; return null; }
        }
        var playerState = isPlayer ? ReadPlayerState(ActorResolver.Snapshot(player)) : null;
        if (isPlayer && playerState == null)
        { Status = "正在等待外观来源玩家登记。"; return null; }
        var position = initial?.Position ?? (player.Position + new Vector3(2, 0, 2));
        float facing = initial?.Rotation ?? player.Rotation;
        if (!ActorRootKeyframe.IsFinitePosition(position) || !float.IsFinite(facing)) return null;
        if (remotePresentation)
        {
            if (remoteInteractions == null) return null;
            name = name.Trim();
            if (name.Length is 0 or > 128 || name.Any(char.IsControl)) name = "AAA 镜像";
        }
        if (remoteInteractions is { } interactionGuard)
        {
            try { interactionGuard.Install(); }
            catch (Exception error)
            {
                Status = "当前客户端未能启用原生镜像交互保护。";
                log.Warning(error, "AAA could not enable the V1.1.0 mirror interaction protections.");
                return null;
            }
        }
        return CreateCharacter(manager, table, player, layout, playerState, kind, baseId, nameId,
            expectedModel, name, position, facing, standalone, remotePresentation, dutyHostile);
    }

    private bool Current(Entry entry) => MatchesAllocation(entry, requireGlobalRegistration: !entry.RemotePresentation);

    private bool MatchesAllocation(Entry entry, bool requireGlobalRegistration) =>
        ReadAllocation(entry.Allocation, out var identity, requireGlobalRegistration) == AllocationState.Present &&
        registry.Matches(entry.Lease, identity);

    private Entry? FindTracked(ActorBinding binding)
    {
        if (!owned.TryGetValue(binding.ObjectIndex, out var entry) ||
            entry.Lease.Generation != binding.LocalEntityGeneration) return null;
        if (entry.RemotePresentation && (binding.NativeAddress != entry.Identity.Address ||
            binding.GameObjectId != entry.Identity.ObjectId || binding.EntityId != entry.Identity.EntityId ||
            binding.DataId != entry.Identity.BaseId)) return null;
        return entry;
    }

    private Entry? Find(ActorBinding binding) => FindTracked(binding) is { } entry && Current(entry) ? entry : null;

    internal bool Owns(ActorBinding binding) => Find(binding) != null;
    internal MirrorNativeActorKind ClassifyStandaloneNpc(ActorBinding binding) =>
        Stable ? Find(binding)?.StandaloneNpcKind ?? MirrorNativeActorKind.None : MirrorNativeActorKind.None;
    internal bool OwnsRemotePresentation(ActorBinding binding) => Find(binding)?.RemotePresentation == true;
    internal ICharacter? ResolveAppearanceCarrier(ActorBinding binding) =>
        Find(binding) is { } entry && (!entry.RemotePresentation || HasRemoteRegistration(entry))
            ? NativeRoomObjectIdentity.ResolveSlot(objects, binding)
            : null;
    internal ICharacter? ResolveRemotePlaybackActor(ActorBinding binding) =>
        OwnsRemotePresentation(binding) && IsReady(binding) && IsRemoteAppearanceRedrawing?.Invoke(binding) != true
            ? NativeRoomObjectIdentity.ResolveSlot(objects, binding)
            : null;

    internal long? ReadRemoteModelRevision(ActorBinding binding) =>
        Stable && Find(binding) is { RemotePresentation: true, Ready: true } entry &&
        HasRemoteRegistration(entry) && IsRemoteAppearanceRedrawing?.Invoke(binding) != true &&
        HasPlacedModel(entry, &((Character*)entry.Allocation.Address)->GameObject)
            ? entry.ModelRevision : null;

    internal ActorBinding? ReadReadyRemoteTarget(ulong id)
    {
        var native = NativeRoomObjectIdentity.Lookup((GameObjectId)id);
        return native != null && owned.TryGetValue(native->ObjectIndex, out var entry) &&
            entry.RemotePresentation && entry.Identity.ObjectId == id && ResolveRemotePlaybackActor(entry.Binding) != null
            ? entry.Binding : null;
    }

    internal bool TracksRemotePresentation(ActorBinding binding)
    {
        if (FindTracked(binding) is not { RemotePresentation: true } entry) return false;
        return ReadAllocation(entry.Allocation, out var identity, requireGlobalRegistration: false) switch
        {
            AllocationState.Pending => true,
            AllocationState.Present => registry.Matches(entry.Lease, identity),
            _ => false
        };
    }

    private bool HasRemoteRegistration(Entry entry)
    {
        if (!MatchesAllocation(entry, requireGlobalRegistration: true)) return false;
        var actor = (GameObject*)entry.Allocation.Address;
        return NativeRoomObjectIdentity.TryReadRegistered(actor, out var id) && id.Id == entry.Identity.ObjectId;
    }

    internal void SetRemotePresentationVisibility(ActorBinding binding, bool visible)
    {
        if (Find(binding) is not { RemotePresentation: true } entry || entry.RemoteVisible == visible) return;
        entry.RemoteVisible = visible;
        var actor = (Character*)entry.Allocation.Address;
        if (entry.Ready && HasRemoteRegistration(entry) && IsRemoteAppearanceRedrawing?.Invoke(binding) != true)
            ApplyPlacedRemoteVisibility(entry, actor);
        else SetRemoteVisibility(actor, false);
        if (!visible) targetRecovery.BeforeDelete(target => target.Address == entry.Allocation.Address);
    }

    private static void SetNativeTargetable(GameObject* actor, bool value)
    {
        const ObjectTargetableFlags targetable = ObjectTargetableFlags.IsTargetable;
        bool current = (actor->TargetableStatus & targetable) != 0;
        if (current == value) return;
        actor->TargetableStatus = value ? actor->TargetableStatus | targetable : actor->TargetableStatus & ~targetable;
        actor->UpdateFlags |= ObjectUpdateFlags.TargetableStatus;
    }

    internal static void SetRemoteVisibility(Character* actor, bool visible)
    {
        var gameObject = &actor->GameObject;
        SetNativeTargetable(gameObject, visible);
        const VisibilityFlags presentation = VisibilityFlags.Model | VisibilityFlags.Nameplate;
        if (visible) gameObject->RenderFlags &= ~presentation;
        else gameObject->RenderFlags |= presentation;
        NativeMountTransition.SetRemoteVisibility(actor, visible);
    }

    private void ApplyPlacedRemoteVisibility(Entry entry, Character* actor)
    {
        SetRemoteVisibility(actor, entry.RemoteVisible);
        var gameObject = &actor->GameObject;
        if (!HasPlacedModel(entry, gameObject)) return;
        var draw = gameObject->DrawObject;
        // The object flags and renderer visibility are independent after a redraw.
        if (draw->IsVisible != entry.RemoteVisible)
            draw->IsVisible = entry.RemoteVisible;
        ObserveRemotePresentation(entry, gameObject);
    }

    private void ObserveRemotePresentation(Entry entry, GameObject* actor)
    {
        if (!entry.RemoteVisible)
        {
            entry.PresentationReadback = null;
            return;
        }
        var draw = actor->DrawObject;
        if (draw == null) return;
        var readback = (entry.ModelRevision, draw->IsVisible);
        if (entry.PresentationReadback == readback) return;
        entry.PresentationReadback = readback;
        log.Information("AAA mirror render readback. Slot={Slot}; Revision={Revision}; LoadState={LoadState}; RenderFlags={RenderFlags}; DrawVisible={DrawVisible}",
            entry.Lease.Slot, entry.ModelRevision, draw->LoadState, actor->RenderFlags, draw->IsVisible);
    }

    internal void SetRemoteName(ActorBinding binding, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl) ||
            FindTracked(binding) is not { RemotePresentation: true } entry) return;
        string fitted = FitRemoteName(name, GameObjectNameCapacity);
        if (entry.RemoteName == fitted) return;
        entry.RemoteName = fitted;
        namePlateGui?.RequestRedraw();
    }
    internal bool Lost(ActorBinding binding) => retired.Remove(binding.LocalEntityGeneration);
    internal bool IsReady(ActorBinding binding) => Stable && Find(binding) is { Ready: true } entry &&
        (!entry.RemotePresentation || HasRemoteRegistration(entry)) &&
        HasPlacedModel(entry, &((Character*)entry.Allocation.Address)->GameObject);

    internal bool IsReadyLinkedTarget(ActorBinding binding) => IsReady(binding) &&
        (FindTracked(binding) is not { RemotePresentation: true } || IsRemoteAppearanceRedrawing?.Invoke(binding) != true);

    internal bool TryApply(ActorBinding binding, ActorRootKeyframe frame)
    {
        if (!Stable || Find(binding) is not { Ready: true } entry ||
            entry.RemotePresentation && !HasRemoteRegistration(entry) ||
            !ActorRootKeyframe.IsFinitePosition(frame.Position) || !float.IsFinite(frame.Rotation)) return false;
        var copy = new ActorRootKeyframe { Position = frame.Position, Rotation = frame.Rotation, ModelRotation = frame.ModelRotation };
        if (!Place(entry, copy)) return false;
        entry.Placement = copy;
        return true;
    }

    internal bool Reset(ActorBinding binding) => Find(binding)?.Initial is { } initial && TryApply(binding, initial);

    internal ushort? ReadMount(ActorBinding binding) =>
        Stable && Find(binding) is { Ready: true } entry
            ? ((Character*)entry.Allocation.Address)->Mount.MountId : null;

    internal ActorMountFrame? ReadMountFrame(ActorBinding binding) =>
        IsReady(binding) && Find(binding) is { } entry
            ? NativeMountTransition.Read((Character*)entry.Allocation.Address, remotePlayback: entry.RemotePresentation) : null;

    internal bool MatchesRemoteMountFrame(ActorBinding binding, ActorMountFrame mount) =>
        ResolveRemotePlaybackActor(binding) is { } actor && FindTracked(binding) is { } entry &&
        entry.Mount.MatchesRemotePlayback((Character*)actor.Address, mount);

    internal bool TryApplyMountFrame(ActorBinding binding, ActorMountFrame mount)
    {
        if (!mount.IsValid || !Stable || Find(binding) is not { Ready: true } entry) return false;
        var actor = (Character*)entry.Allocation.Address;
        if (!HasPlacedModel(entry, &actor->GameObject) ||
            entry.RemotePresentation && ResolveRemotePlaybackActor(binding) == null) return false;
        var child = actor->Mount.MountObject;
        if (actor->Mount.MountId != mount.Id || mount.Id == 0 && child != null)
            UpdateSelectionOutline(entry, actor, false);
        bool applied = entry.Mount.TryApply(actor, mount, remotePlayback: entry.RemotePresentation);
        if (entry.RemotePresentation && Current(entry))
            NativeMountTransition.SetRemoteVisibility(actor, entry.RemoteVisible);
        return applied;
    }

    internal void Update(ActorBinding? selected, bool outlineEnabled = true)
    {
        if (!InScene) { TargetPlacement = null; return; }
        RetryCleanup();
        if (owned.Count == 0) { TargetPlacement = null; return; }
        bool retire = client.IsGPosing;
        bool allowHostility = !retire && hostileRoomActors.Count != 0 && LocalGameTransport.IsDetached();
        bool allowDutyHostility = !retire && owned.Values.Any(entry => entry.DutyHostile) &&
            (LocalGameTransport.IsDetached() || CanReadDetachedScene?.Invoke() == true);
        if (!retire) ObserveTargets();
        foreach (var entry in owned.Values.ToArray())
        {
            if (client.TerritoryType != entry.Allocation.Territory)
            {
                Forget(entry);
                continue;
            }
            var state = ReadAllocation(entry.Allocation, out var identity,
                requireGlobalRegistration: !entry.RemotePresentation && entry.Ready);
            if (state == AllocationState.Pending)
            {
                if (entry.RemotePresentation) WaitForRemoteRegistration(entry);
                continue;
            }
            if (state != AllocationState.Present || !registry.Matches(entry.Lease, identity))
            {
                if (entry.RemotePresentation) ReleaseRemoteEffects?.Invoke(entry.Binding);
                Forget(entry);
                continue;
            }
            if (retire) { Delete(entry.Binding); continue; }
            var actor = (Character*)entry.Allocation.Address;
            bool registered = entry.RemotePresentation && HasRemoteRegistration(entry);
            if (entry.RemotePresentation)
                UpdateRoomHostility(entry, actor, registered && entry.RemoteVisible &&
                    (allowDutyHostility && entry.DutyHostile || allowHostility && hostileRoomActors.Contains(entry.Lease.Generation)));
            if (entry.RemotePresentation && !registered && entry.Ready)
            {
                SetRemoteVisibility(actor, false);
                UpdateSelectionOutline(entry, actor, false);
                WaitForRemoteRegistration(entry);
                continue;
            }
            if (entry.RemotePresentation) WriteRemoteName(&actor->GameObject, DisplayName(entry));
            bool showOutline = outlineEnabled && selected?.LocalEntityGeneration == entry.Lease.Generation;
            bool appearanceRedrawing = entry.RemotePresentation && IsRemoteAppearanceRedrawing?.Invoke(entry.Binding) == true;
            if (appearanceRedrawing) entry.ModelNeedsRebind = true;
            if (entry.Ready && !appearanceRedrawing && HasPlacedModel(entry, &actor->GameObject))
            {
                if (entry.RemotePresentation)
                {
                    ApplyPlacedRemoteVisibility(entry, actor);
                    PublishRemoteNameplate(entry);
                }
                else SetNativeTargetable(&actor->GameObject, remoteInteractions != null && actor->GameObject.DrawObject->IsVisible);
                UpdateSelectionOutline(entry, actor, showOutline);
                continue;
            }
            if (entry.Ready)
            {
                UpdateSelectionOutline(entry, actor, false);
                // A model redraw replaces its renderer. It must inherit the
                // last committed position before becoming a target again.
                entry.Ready = false;
                entry.DrawRequested = actor->GameObject.DrawObject != null;
                entry.DrawTicks = 0;
                SetNativeTargetable(&actor->GameObject, false);
                if (entry.RemotePresentation)
                {
                    entry.ModelNeedsRebind = true;
                    SetRemoteVisibility(actor, false);
                    actor->GameObject.UpdateFlags |= ObjectUpdateFlags.TargetableStatus;
                    entry.RegistrationDeadline = Environment.TickCount64 + 5000;
                    ReleaseRemoteEffects?.Invoke(entry.Binding);
                }
                ReleasePresentation?.Invoke(entry.Binding);
            }
            if (appearanceRedrawing)
            {
                // The existing appearance driver owns DisableDraw/EnableDraw for this model change.
                entry.DrawRequested = true;
                if (Environment.TickCount64 >= entry.RegistrationDeadline) Delete(entry.Binding);
                continue;
            }
            if (entry.DrawTicks < 2) ++entry.DrawTicks;
            if (!entry.DrawRequested && entry.DrawTicks >= 2 &&
                actor->GameObject.VirtualTable != null && actor->GameObject.VirtualTable->EnableDraw != null &&
                actor->GameObject.IsReadyToDraw())
            {
                actor->GameObject.EnableDraw();
                if (entry.RemotePresentation) SetRemoteVisibility(actor, false);
                entry.DrawRequested = true;
                log.Information("AAA native carrier draw requested. Slot={Slot}", entry.Lease.Slot);
            }
            var draw = actor->GameObject.DrawObject;
            bool modelReady = entry.DrawRequested && draw != null && draw->LoadState == 3;
            bool visible = modelReady && draw->IsVisible;
            if (visible && !entry.VisibleReported)
            {
                entry.VisibleReported = true;
                log.Information("AAA native carrier model visible. Slot={Slot}", entry.Lease.Slot);
            }
            if (entry.DrawRequested && !entry.RegistrationReported &&
                (entry.RemotePresentation ? registered : NativeRoomObjectIdentity.TryReadRegistered(&actor->GameObject, out _)))
            {
                entry.RegistrationReported = true;
                log.Information("AAA native carrier global identity resolved. Slot={Slot}", entry.Lease.Slot);
            }
            nint previousDraw = entry.PlacedDrawObject;
            if ((!visible && !(modelReady && entry.RemotePresentation)) ||
                !(entry.RemotePresentation ? registered : entry.RegistrationReported) ||
                entry.Placement is not { } placement || !Place(entry, placement))
            {
                if (entry.RemotePresentation && Environment.TickCount64 >= entry.RegistrationDeadline)
                    Delete(entry.Binding);
                continue;
            }
            if (entry.PendingUpstreamAppearance is { } appearance)
            {
                LoadPendingWeapons(actor, appearance);
                entry.PendingUpstreamAppearance = null;
                if (!Current(entry) || !HasPlacedModel(entry, &actor->GameObject)) continue;
            }
            entry.Ready = true;
            if (entry.RemotePresentation)
            {
                if (entry.ModelNeedsRebind || previousDraw != entry.PlacedDrawObject)
                {
                    entry.ModelRevision++;
                    // The same received mount may need a fresh native request on the new rider model.
                    entry.Mount.ResetRequests();
                }
                entry.ModelNeedsRebind = false;
                entry.RegistrationDeadline = 0;
                ApplyPlacedRemoteVisibility(entry, actor);
                PublishRemoteNameplate(entry);
            }
            else SetNativeTargetable(&actor->GameObject, remoteInteractions != null);
            UpdateSelectionOutline(entry, actor, showOutline);
            Status = entry.RemotePresentation ? "远端原生镜像已就绪。" : "原生载体已就绪。";
        }
        if (owned.Count == 0) TargetPlacement = null;
        else if (Environment.TickCount64 >= nextRegistrationRead)
        {
            nextRegistrationRead = Environment.TickCount64 + 250;
            TargetPlacement = ReadTargetPlacement(selected);
        }
    }

    private void WaitForRemoteRegistration(Entry entry)
    {
        entry.Ready = false;
        entry.RegistrationReported = false;
        long now = Environment.TickCount64;
        if (entry.RegistrationDeadline == 0) entry.RegistrationDeadline = now + 5000;
        else if (now >= entry.RegistrationDeadline) Delete(entry.Binding);
    }

    private bool Place(Entry entry, ActorRootKeyframe frame)
    {
        var obj = &((Character*)entry.Allocation.Address)->GameObject;
        if (obj->DrawObject == null || obj->DrawObject->LoadState != 3 || !Current(entry)) return false;
        // CGF's local source and AAA's drawing path use the SDK setters for
        // the game object and notify the renderer separately.
        obj->SetPosition(frame.Position.X, frame.Position.Y, frame.Position.Z);
        obj->SetRotation(frame.Rotation);
        var draw = obj->DrawObject;
        if (!Current(entry) || draw == null || draw->LoadState != 3 ||
            !(Vector3.DistanceSquared(obj->Position, frame.Position) <= .0001f) ||
            !ActorRootDriver.TryApplyDrawTransform(draw, frame)) return false;
        entry.PlacedDrawObject = (nint)draw;
        return true;
    }

    private static bool HasPlacedModel(Entry entry, GameObject* actor) => actor->DrawObject != null &&
        (nint)actor->DrawObject == entry.PlacedDrawObject && actor->DrawObject->LoadState == 3;

    private void ObserveTargets() => targetRecovery.Observe(target =>
        owned.Values.Any(entry => target.Address == entry.Allocation.Address) ||
        failedAllocations.Any(pending => target.Address == pending.Allocation.Address));

    internal void Delete(ActorBinding binding)
    {
        if (!framework.IsInFrameworkUpdateThread || FindTracked(binding) is not { } entry) return;
        ReleasePresentation?.Invoke(entry.Binding);
        if (entry.RemotePresentation) ReleaseRemoteEffects?.Invoke(entry.Binding);
        if (Current(entry))
        {
            var actor = (Character*)entry.Allocation.Address;
            UpdateRoomHostility(entry, actor, false);
            UpdateSelectionOutline(entry, actor, false);
            SetNativeTargetable(&actor->GameObject, false);
            if (entry.RemotePresentation)
            {
                SetRemoteVisibility(actor, false);
                actor->GameObject.UpdateFlags |= ObjectUpdateFlags.TargetableStatus;
            }
        }
        registry.Retire(entry.Lease);
        QueueFailedAllocation(entry.Allocation, entry.Identity, localOnly: entry.RemotePresentation);
        Forget(entry);
    }

    private string? ReadTargetPlacement(ActorBinding? selected)
    {
        var entry = (selected == null ? null : Find(selected))
            ?? owned.Values.FirstOrDefault();
        if (entry == null || !Current(entry))
            return null;
        var native = &((Character*)entry.Allocation.Address)->GameObject;
        if (native->DrawObject == null) return null;
        Vector3 logic = native->Position;
        Vector3 model = native->DrawObject->Position;
        return ReadNativeRegistration(native, entry.Binding.Name, Vector3.Distance(logic, model));
    }

    private void Forget(Entry entry)
    {
        owned.Remove(entry.Binding.ObjectIndex);
        if (entry.RemotePresentation) remoteNameplateViews.TryRemove(entry.Lease.Generation, out _);
        registry.Forget(entry.Lease);
        retired.Add(entry.Lease.Generation);
    }

    private void ReleaseAll()
    {
        foreach (var entry in owned.Values.ToArray()) Delete(entry.Binding);
    }

    internal bool ReleaseForSceneLoad()
    {
        ReleaseAll();
        RetryCleanup();
        return failedAllocations.Count == 0;
    }

    public void Dispose()
    {
        try { ReleaseAll(); }
        finally
        {
            AttachRemoteNameplates(null);
            remoteInteractions?.Dispose();
        }
    }
}
