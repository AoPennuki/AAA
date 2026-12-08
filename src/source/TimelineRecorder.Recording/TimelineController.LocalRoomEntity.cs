#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using ObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal LocalRoomEntityDriver? LocalRoomEntities { get; set; }
    internal bool OwnsNativeRoomEntity(ActorBinding binding) => LocalRoomEntities?.Owns(binding) == true;
    private long lastNativeRoomTarget;

    internal void UpdateRoomCarrierName(TimelineActorEntity actor, string receivedName)
    {
        LocalRoomEntities?.SetRemoteName(actor.Binding, receivedName);
        string name = LocalRoomEntities?.ReadRemoteName(actor.Binding, receivedName) ?? receivedName;
        if (name != actor.DisplayName) RenameActorWorkspaceEntry(actor.Id, name);
    }

    internal void UpdateRoomCarrierNameplate(TimelineActorEntity actor, ActorBinding binding, LocalRoomEntityDriver.RemoteNameplateEdit edit)
    {
        if (!ActorWorkspaceEntries.Contains(actor) || !SameSceneBinding(binding, actor.Binding) ||
            LocalRoomEntities is not { } native || native.ReadRemoteSourceName(binding) is not { } source) return;
        if (native.SetRemoteNameplate(binding, edit))
            RenameActorWorkspaceEntry(actor.Id, native.ReadRemoteName(binding, source));
    }
    internal Guid? SelectedLocalMirrorRoleId => SelectedActorWorkspaceEntry is { } actor
        ? LocalMirrorSelection.Read(actor)?.RoleId : null;
    private readonly Dictionary<string, LocalMirrorSelection> localMirrorTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActorAppearanceArchive> localSampleAppearances = new(StringComparer.Ordinal);
    internal string? LocalTargetPreviewStatus { get; private set; }

    internal TimelineActorEntity? ReadLocalMirrorTarget(TimelineActorEntity caster)
    {
        if (!localMirrorTargets.TryGetValue(caster.Id, out var role)) return null;
        int index = ResolveLocalMirrorSelection(role);
        return index >= 0 ? ActorWorkspaceEntries[index] : null;
    }

    internal bool RequestLocalRoomTargetVfxPreview(TimelineActorEntity caster, ActorVfxEventKeyframe cue)
    {
        var target = cue.TargetMode == ActorVfxTargetMode.Self ? caster : ReadLocalMirrorTarget(caster);
        if (LocalRoomEntities is not { } driver || target == null ||
            LocalMirrorSelection.Read(caster) is not { } source || LocalMirrorSelection.Read(target) is not { } destination)
        {
            LocalTargetPreviewStatus = "请在 AAA 选择发起者，再用 Shift 单击镜像指定目标。";
            return false;
        }
        var playback = CloneActorVfxFrame(cue);
        driver.RunOnFramework(() =>
        {
            LocalTargetPreviewStatus = TryPlayLocalMirrorVfx(source, destination, playback)
                ? "已提交本地特效预览。" : "本地特效预览未启动，请检查 AVFX 资源和角色模型。";
        });
        return true;
    }

    private bool TryPlayLocalMirrorVfx(LocalMirrorSelection source, LocalMirrorSelection target, ActorVfxEventKeyframe cue,
        bool replace = true, bool preview = false)
    {
        int caster = ResolveLocalMirrorSelection(source), recipient = ResolveLocalMirrorSelection(target);
        if (caster < 0 || recipient < 0 || LocalRoomEntities is not { } driver ||
            actorVfxDriver is not OwnedActorVfxDriver vfx) return false;
        var from = ActorWorkspaceEntries[caster].Binding;
        var to = ActorWorkspaceEntries[recipient].Binding;
        return driver.IsReady(from) && driver.IsReady(to) && vfx.TryPreviewLocalTarget(from, to, cue, replace, preview);
    }

    private bool TryPlayLocalMirrorVfx(ActorBinding binding, ActorVfxEventKeyframe cue, bool preview = false)
    {
        var caster = ActorWorkspaceEntries.FirstOrDefault(actor =>
            actor.UsesLocalPresentation && actor.Binding.LocalEntityGeneration == binding.LocalEntityGeneration);
        if (caster == null || LocalMirrorSelection.Read(caster) is not { } source) return false;
        var target = cue.TargetMode == ActorVfxTargetMode.Self ? source :
            localMirrorTargets.TryGetValue(caster.Id, out var selected) ? selected : (LocalMirrorSelection?)null;
        return target is { } role && TryPlayLocalMirrorVfx(source, role, cue, replace: false, preview: preview);
    }

    internal nint? ReadLocalMirrorObservation()
    {
        if (SelectedActorWorkspaceEntry is not { UsesLocalPresentation: true } actor) return null;
        return LocalMirrorSelection.Read(actor) != null &&
            TryReadModelBounds(actor, out var address, out _, out _, out _) ? address : 0;
    }

    private ActorAppearanceArchive? CaptureLocalPlayerSnapshot(ActorBinding binding)
    {
        if (LocalRoomEntities is not { } native || native.ReadPlayerState(binding) is not { } state ||
            appearanceDriver is not { } appearance || !appearance.IsModelAvailable(binding) ||
            !appearance.TryRead(binding, out var values)) return null;
        var archive = ActorAppearanceArchive.FromAppearance(values);
        if (appearance.TryReadShaders(binding, out var shaders)) archive.Shaders = shaders;
        if (appearance.TryReadDataPath(binding, out var path)) archive.DataPath = path;
        return archive.IsValid && native.ReadPlayerState(binding) == state ? archive : null;
    }

    internal unsafe MirrorNativeNpc? ReadNativeNpc(ActorBinding binding)
    {
        if (actorBindingObjects == null || NativeRoomObjectIdentity.ResolveSlot(actorBindingObjects, binding) is not { } actual)
            return null;
        var character = (Character*)actual.Address;
        return character->GameObject.ObjectKind == ObjectKind.BattleNpc && actual.BaseId != 0 && character->NameId != 0
            ? new(actual.BaseId, character->NameId) : null;
    }

    internal TimelineActorEntity? SpawnLocalRoomEntity(MirrorNativeActorKind kind, MirrorNativeNpc? npc, string name,
        ActorRootKeyframe? initial, Func<TimelineActorEntity, bool> bind, bool standalone = false,
        bool remotePresentation = false, bool dutyHostile = false)
    {
        var driver = LocalRoomEntities;
        if (driver?.Create(kind, npc?.BaseId ?? 0, npc?.NameId ?? 0, name, initial, standalone, remotePresentation,
                dutyHostile) is not { } native)
            return null;
        var actor = entityManager.CreateActor(name, native, select: false);
        bool accepted = false;
        try
        {
            accepted = bind(actor);
            if (!accepted) return null;
            MarkTransientRoomActor(actor);
            RebindWorkspaceGazeRoles();
            SyncActorWorkspaceDuration(normalizeTracks: false);
            return actor;
        }
        finally
        {
            if (!accepted)
            {
                driver.Delete(native);
                driver.Lost(native);
                entityManager.RemoveActor(actor, selectFallback: false);
            }
        }
    }

    internal void SpawnLocalRoomSample(MirrorNativeActorKind kind)
    {
        if (kind == MirrorNativeActorKind.Player)
        {
            if (actorBindingObjects?.LocalPlayer is not { } player ||
                CaptureLocalPlayerSnapshot(ActorResolver.Snapshot(player)) is not { } snapshot)
            {
                LocalRoomEntities?.ReportSampleIssue("当前玩家的原生属性或外观尚不可读。");
                return;
            }
            SpawnLocalRoomEntity(kind, null, "AAA 测试玩家", null, actor =>
            {
                localSampleAppearances.Add(actor.Id, snapshot);
                return true;
            }, standalone: true);
        }
        else if (actorBindingTargets?.Target is Dalamud.Game.ClientState.Objects.Types.ICharacter target &&
            ReadNativeNpc(ActorResolver.Snapshot(target)) is { } npc)
            SpawnLocalRoomEntity(kind, npc, kind == MirrorNativeActorKind.Hostile ? "AAA 测试怪物" : "AAA 测试 NPC",
                null, _ => true, standalone: true);
        else LocalRoomEntities?.ReportSampleIssue("先在游戏中选中一个可登记的战斗 NPC。");
    }

    private TimelineActorEntity? ReadNativeRoomActor(Dalamud.Game.ClientState.Objects.Types.IGameObject? target) =>
        target != null && LocalRoomEntities is { } driver
            ? ActorWorkspaceEntries.FirstOrDefault(actor =>
                actor.Visible && actor.GroupVisible && actor.Binding.LocalEntityGeneration != 0 &&
                actor.Binding.GameObjectId == target.GameObjectId && actor.Binding.NativeAddress == target.Address &&
                actor.Binding.ObjectIndex == target.ObjectIndex && driver.IsReady(actor.Binding))
            : null;

    internal bool IsMouseOverNativeRoomActor => ReadNativeRoomActor(actorBindingTargets?.MouseOverTarget) != null;

    internal void UpdateLocalRoomEntities(bool showOutline = false, bool clickModelToGaze = false)
    {
        var selected = SelectedActorWorkspaceEntry;
        actorSpawnDriver?.UpdateSelectionOutline(showOutline && selected is { Visible: true, GroupVisible: true }
            ? selected.Binding : null);
        if (LocalRoomEntities is not { } driver) return;
        driver.Update(SelectedLocalMirrorRoleId.HasValue ? selected?.Binding : null, showOutline);
        if (driver.RemotePresentationEnabled)
        {
            var targeted = ReadNativeRoomActor(actorBindingTargets?.Target);
            long generation = targeted?.Binding.LocalEntityGeneration ?? 0;
            if (targeted != null && generation != lastNativeRoomTarget && targeted != selected)
            {
                if (clickModelToGaze && selected != null &&
                    ReferenceEquals(targeted, ReadNativeRoomActor(actorBindingTargets?.MouseOverTarget)) &&
                    LocalMirrorSelection.Read(targeted) is { } gazeTarget)
                    FollowLocalMirrorTarget(gazeTarget);
                SelectActorWorkspaceEntry(targeted.Id);
            }
            lastNativeRoomTarget = generation;
        }
        foreach (var actor in ActorWorkspaceEntries.Where(actor => driver.Lost(actor.Binding)).ToArray())
            RemoveActorWorkspaceEntry(actor, stopWorkspacePlayback: HasWorkspacePlaybackContent(actor));
        foreach (var (id, snapshot) in localSampleAppearances.ToArray())
        {
            var actor = ActorWorkspaceEntries.FirstOrDefault(entry => entry.Id == id);
            if (actor == null) localSampleAppearances.Remove(id);
            else if (driver.IsReady(actor.Binding))
            {
                localSampleAppearances.Remove(id);
                if (!ApplyArchivedAppearance(actor, snapshot))
                    driver.ReportSampleIssue("原生载体已显示，外观快照暂未应用。");
            }
        }
    }
}
