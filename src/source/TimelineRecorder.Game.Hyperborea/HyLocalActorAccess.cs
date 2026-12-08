#nullable enable
using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game.Hyperborea;

// The map loader, motion controller and mount manager operate independently.
// Motion and mounts share this transport and actor lifetime check.
internal sealed unsafe class HyLocalActorAccess(IFramework framework, IClientState client, ICondition conditions,
    IObjectTable objects, Func<bool> canControlActor, Func<bool>? ownsScene = null)
{
    internal sealed record Lease(ActorBinding Actor, nint Layout, uint Territory, uint Filter);
    internal string Status { get; private set; } = "";

    internal bool Activate(out ICharacter? player, out Lease? lease)
    {
        player = null;
        lease = null;

        Status = Read(out player, out lease) ?? "";
        return lease != null;
    }

    internal ICharacter? Resolve(Lease lease, bool restoring = false)
    {
        Status = Read(out var player, out var observed, lease, restoring: restoring) ?? "";
        return observed != null ? player : null;
    }

    // This read-only check depends on the actual native scene. It does not require
    // a HY visit, a selected phase or an active movement or mount mode.
    internal bool CanReadScene() => framework.IsInFrameworkUpdateThread &&
        objects.LocalPlayer is { Address: not 0 } &&
        Read(out _, out _, captureOnly: true) == null;

    // Mutating callers additionally need an independent scene: a HY session or a literally
    // detached transport. Read-only callers never touch live actors and stay session-free.
    internal bool CanWriteScene() => CanReadScene() &&
        (ownsScene?.Invoke() ?? LocalGameTransport.IsDetached());

    private string? Read(out ICharacter? player, out Lease? lease, Lease? expected = null, bool captureOnly = false,
        bool restoring = false)
    {
        player = null;
        lease = null;
        if (!framework.IsInFrameworkUpdateThread || GameMain.Addresses.Instance.Value == 0 ||
            LayoutWorld.Addresses.Instance.Value == 0)
            return "当前场景的原生接口尚不可用。";
        if (!captureOnly && !(ownsScene?.Invoke() ?? LocalGameTransport.IsDetached()))
            return "自由行动需要已隔离的本地场景。";
        if (!captureOnly && !restoring && !canControlActor()) return "请先启用自由世界并等待地图就绪。";
        if (conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51] ||
            objects.LocalPlayer is not { Address: not 0 } local)
            return "等待可用的本地演员及稳定场景。";
        if (!captureOnly && (client.IsGPosing || conditions[ConditionFlag.WatchingCutscene] ||
            conditions[ConditionFlag.OccupiedInCutSceneEvent] || conditions[ConditionFlag.InCombat] ||
            conditions[ConditionFlag.Unconscious]))
            return "等待可用的本地演员及稳定场景。";
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        var game = GameMain.Instance();
        if (layout == null || layout->InitState != 7 || game == null || game->TerritoryLoadState != 2 ||
            game->TerritoryTransitionState is not (0 or 2))
            return "等待原生地图完成加载。";
        if (expected != null && ((nint)layout != expected.Layout || game->CurrentTerritoryTypeId != expected.Territory ||
            layout->LayerFilterKey != expected.Filter || expected.Actor.NativeAddress != local.Address ||
            !ActorResolver.SameLifetime(expected.Actor, local)))
            return "原演员或布局已更换。";
        player = local;
        if (!captureOnly)
            lease = expected ?? new(ActorResolver.Snapshot(local), (nint)layout, game->CurrentTerritoryTypeId, layout->LayerFilterKey);
        return null;
    }
}
