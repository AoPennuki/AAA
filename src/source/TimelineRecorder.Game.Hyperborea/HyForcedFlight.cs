#nullable enable
using System;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Control.MoveControl;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using HMSync.Services;
using TimelineRecorder.Ui;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TimelineRecorder.Game.Hyperborea;

// Hyperborea permits flight through IsFlightProhibited (1279c624, BSD-3-Clause).
// Use the native local controller transition, below the game command/transport wrapper.
internal sealed unsafe class HyForcedFlight(HyLocalActorAccess access, IGameInteropProvider interop,
    ISigScanner scanner, IPluginLog log) : IDisposable
{
    internal const string PermissionSignature =
        "40 53 48 83 EC 20 48 8B 1D ?? ?? ?? ?? 48 85 DB 0F 84 ?? ?? ?? ?? 80 3D";
    internal const string EnterSignature =
        "40 57 48 83 EC 20 0F B6 81 10 04 00 00 48 8B F9 FE C8 3C 02 76 ?? 48 89 5C 24 30 E8 ?? ?? ?? ?? 48 8B C8 48 8B D8 E8 ?? ?? ?? ?? 48 8B CB C6 87 10 04 00 00 01";
    internal const string LeaveSignature =
        "40 53 48 83 EC 20 80 B9 10 04 00 00 01 48 8B D9 75 ?? E8 ?? ?? ?? ?? 48 8B C8 48 8B 10 FF 52 10 C6 83 10 04 00 00 00";

    private Hook<GameControl.Delegates.GetFlightAllowedStatus>? hook;
    private nint enter, leave;
    private HyLocalActorAccess.Lease? owner;
    private bool attempted, spaceHeld, ownsFlight;
    private long? firstPress;
    private uint arrival;

    internal string Status { get; private set; } = "";

    internal void Advance(bool enabled, uint mapVisit, bool acceptKeys, bool refresh = false)
    {
        if (!enabled)
        {
            StopForTravel();
            arrival = mapVisit;
            return;
        }
        if (owner != null && access.Resolve(owner) == null) Reset();
        if (owner == null)
        {
            if (!access.Activate(out _, out var lease) || lease == null || !Initialize()) return;
            owner = lease;
            hook!.Enable();
            spaceHeld = DirectorInput.IsNativeKeyDown(0x20);
        }
        if (access.Resolve(owner) is not { } player) return;
        var actor = (Character*)player.Address;
        var controller = &actor->MoveController;
        if ((nint)controller->OwnerObject != player.Address) return;
        bool landed = controller->MovementState == MovementStateOptions.Normal;
        if (landed) ownsFlight = false;
        bool newMap = arrival != mapVisit;
        arrival = mapVisit;
        if ((newMap || refresh) && landed && IsAboveFloor(player.Position))
        {
            TakeOff(actor);
            return;
        }
        if (refresh && GameObject.MemberFunctionPointers.IsReadyToDraw != null && actor->GameObject.IsReadyToDraw() &&
            (actor->GameObject.DrawObject == null || (actor->GameObject.RenderFlags & VisibilityFlags.Model) != 0))
            actor->GameObject.EnableDraw();
        bool down = DirectorInput.IsNativeKeyDown(0x20);
        bool pressed = down && !spaceHeld;
        spaceHeld = down;
        if (!acceptKeys || !landed) { firstPress = null; return; }
        if (!pressed) return;
        long now = Environment.TickCount64;
        if (IsSecondPress(firstPress, now)) TakeOff(actor);
        else firstPress = now;
    }

    internal static bool IsSecondPress(long? first, long now) =>
        first is { } started && now - started is > 0 and <= 450;

    private void TakeOff(Character* actor)
    {
        firstPress = null;
        var controller = &actor->MoveController;
        ((delegate* unmanaged<MoveController*, void>)enter)(controller);
        ownsFlight = controller->MovementState == MovementStateOptions.Flying;
        if (!ownsFlight) { Status = "未读回原生飞行状态。"; return; }
        // The timeline sequencer exposes the same signature in both supported SDKs.
        if (ActionTimelineSequencer.Addresses.PlayTimeline.Value != 0)
            actor->Timeline.TimelineSequencer.PlayTimeline(LocomotionData.FlyTakeoff, null);
    }

    private bool Initialize()
    {
        if (attempted) return hook != null;
        attempted = true;
        try
        {
            if (scanner.TryScanText(PermissionSignature, out var permission) &&
                scanner.TryScanText(EnterSignature, out enter) && scanner.TryScanText(LeaveSignature, out leave))
                hook = interop.HookFromAddress<GameControl.Delegates.GetFlightAllowedStatus>(permission, CheckFlight);
        }
        catch (Exception error) { log.Warning(error, "AAA could not initialize Hyperborea flight."); }
        if (hook == null) Status = "当前客户端未解析到原生坐骑飞行入口。";
        return hook != null;
    }

    private GameControl.FlightAllowedStatus CheckFlight()
    {
        if (owner is { } lease && access.Resolve(lease) is { } player &&
            (nint)((Character*)player.Address)->MoveController.OwnerObject == player.Address)
            return ((Character*)player.Address)->MoveController.MovementState == MovementStateOptions.Flying
                ? GameControl.FlightAllowedStatus.CanFly : GameControl.FlightAllowedStatus.Unk1;
        return hook!.Original();
    }

    private static bool IsAboveFloor(Vector3 position) =>
        HyWorldRuntime.ValidPosition(position) &&
        GameFramework.Addresses.Instance.Value != 0 && GameFramework.Instance() != null &&
        GameFramework.Instance()->BGCollisionModule != null &&
        BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter != null &&
        (!BGCollisionModule.RaycastMaterialFilter(position + Vector3.UnitY * .3f, -Vector3.UnitY, out var hit, .85f)
            || hit.Normal.Y < .35f);

    internal bool StopForTravel()
    {
        if (owner is { } lease && ownsFlight && access.Resolve(lease, restoring: true) is { } player)
        {
            var controller = &((Character*)player.Address)->MoveController;
            if ((nint)controller->OwnerObject != player.Address) return false;
            if (controller->MovementState == MovementStateOptions.Flying)
                ((delegate* unmanaged<MoveController*, void>)leave)(controller);
            if (controller->MovementState == MovementStateOptions.Flying)
            {
                Status = "等待原生飞行结束。";
                return false;
            }
        }
        Reset();
        return true;
    }

    internal void Reset()
    {
        owner = null;
        ownsFlight = spaceHeld = false;
        firstPress = null;
        if (hook?.IsEnabled == true) hook.Disable();
        if (hook != null) Status = "";
    }

    public void Dispose()
    {
        Reset();
        hook?.Dispose();
        hook = null;
    }
}
