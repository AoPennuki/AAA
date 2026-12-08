#nullable enable
using System;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed unsafe class HyNativeMotion(HyLocalActorAccess access, IGameInteropProvider interop,
    ISigScanner scanner, IPluginLog log) : IDisposable
{
    // Movement step and sweep bodies matched in the local CN 7.58 and 7.59 executables.
    private const string WalkSignature =
        "40 55 56 57 48 8D AC 24 ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 48 8B F9 0F 29 BC 24 ?? ?? ?? ?? 48 8B 49 20 48 8B F2 48 8B 89 E0 03 00 00";
    private const string WalkSweepSignature =
        "48 89 74 24 10 48 89 7C 24 18 55 41 56 41 57 48 8D AC 24 ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? F3 0F 10 42 08 49 8B F1 F3 41 0F 5C 41 08";
    private const string FlightSignature =
        "40 55 56 41 55 48 8D AC 24 ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 85 ?? ?? ?? ?? 48 8B 51 30 48 8B F1 48 63 0D ?? ?? ?? ?? 4C 8B AA E0 03 00 00";
    private const string FlightSweepSignature =
        "48 89 5C 24 08 57 48 83 EC 40 8B 44 24 78 48 8B FA 89 44 24 28 48 8B D9 8B 44 24 70 0F 29 74 24 30 0F 28 F3";

    private delegate void Walk(nint state, Vector4* target);
    private delegate void WalkSweep(nint state, Vector4* result, nint hit, Vector4* origin, Vector4* target, byte flags);
    private delegate void Flight(nint state);
    private delegate void FlightSweep(Vector4* result, Vector4* origin, Vector4* direction, float distance, int mode, int flags);

    private Hook<Walk>? walk;
    private Hook<WalkSweep>? walkSweep;
    private Hook<Flight>? flight;
    private Hook<FlightSweep>? flightSweep;
    private HyLocalActorAccess.Lease? lease;
    private HyMotionSettings settings;
    private bool noclip, attempted;
    [ThreadStatic] private static nint walkState;
    [ThreadStatic] private static bool movingInFlight;

    internal string Status { get; private set; } = "";
    internal bool NoclipActive => noclip && lease != null && (walk?.IsEnabled == true || flight?.IsEnabled == true);

    // Last scaled ground displacement of the local actor, consumed by the jump inertia.
    internal static Vector3 LastGroundStep { get; private set; }

    internal void Update(HyMotionSettings value, bool ignoreCollision)
    {
        if (!ignoreCollision && value.GroundSpeed == 1 && value.AirSpeed == 1)
        {
            Stop();
            return;
        }
        if (!attempted)
        {
            attempted = true;
            Initialize();
        }
        if (walk == null && flight == null) return;
        if (lease is { } current && access.Resolve(current) == null) Stop();
        if (lease == null && !access.Activate(out _, out lease))
        {
            Stop();
            Status = access.Status;
            return;
        }
        settings = value;
        noclip = ignoreCollision;
        if (walkSweep is { IsEnabled: false }) walkSweep.Enable();
        if (walk is { IsEnabled: false }) walk.Enable();
        if (flightSweep is { IsEnabled: false }) flightSweep.Enable();
        if (flight is { IsEnabled: false }) flight.Enable();
    }

    private void Initialize()
    {
        try
        {
            if (scanner.TryScanText(WalkSignature, out var entry) &&
                scanner.TryScanText(WalkSweepSignature, out var sweep))
            {
                walkSweep = interop.HookFromAddress<WalkSweep>(sweep, SweepWalk);
                walk = interop.HookFromAddress<Walk>(entry, MoveWalk);
            }
            if (scanner.TryScanText(FlightSignature, out entry) &&
                scanner.TryScanText(FlightSweepSignature, out sweep))
            {
                flightSweep = interop.HookFromAddress<FlightSweep>(sweep, SweepFlight);
                flight = interop.HookFromAddress<Flight>(entry, MoveFlight);
            }
            Status = (walk, flight) switch
            {
                (null, null) => "当前客户端未解析到原生移速和碰撞接口。",
                (null, _) => "当前客户端未解析到原生地面移速和碰撞接口。",
                (_, null) => "当前客户端未解析到原生空中移速和碰撞接口。",
                _ => "",
            };
        }
        catch (Exception error)
        {
            Dispose();
            Status = "原生移动接口初始化失败。";
            log.Warning(error, "AAA free-world native movement initialization failed.");
        }
    }

    private bool Owns(nint state, int controllerOffset, MovementStateOptions movement) =>
        state != 0 && lease is { } owner && access.Resolve(owner) is { } player &&
        *(nint*)(state + controllerOffset) == (nint)(&((Character*)player.Address)->MoveController) &&
        (nint)((Character*)player.Address)->MoveController.OwnerObject == player.Address &&
        ((Character*)player.Address)->MoveController.MovementState == movement;

    private void MoveWalk(nint state, Vector4* target)
    {
        var previous = walkState;
        walkState = (noclip || settings.GroundSpeed != 1) && Owns(state, 0x20, MovementStateOptions.Normal)
            ? state : 0;
        try { walk!.Original(state, target); }
        finally { walkState = previous; }
    }

    private void SweepWalk(nint state, Vector4* result, nint hit, Vector4* origin, Vector4* target, byte flags)
    {
        if (walkState != 0 && state == walkState && result != null && origin != null && target != null)
        {
            var requested = *result;
            var start = *origin;
            var adjusted = requested with
            {
                X = start.X + (requested.X - start.X) * settings.GroundSpeed,
                Z = start.Z + (requested.Z - start.Z) * settings.GroundSpeed,
            };
            if (ValidStep(start, adjusted))
            {
                LastGroundStep = new Vector3(adjusted.X - start.X, 0, adjusted.Z - start.Z);
                *result = adjusted;
                // The walking caller initializes the no-hit result before invoking the sweep.
                // Keep the original vertical solve so ordinary ground travel still follows the floor.
                var sweepTarget = adjusted;
                if (noclip)
                {
                    sweepTarget.X = start.X;
                    sweepTarget.Z = start.Z;
                    *result = sweepTarget;
                }
                walkSweep!.Original(state, result, hit, origin, &sweepTarget, flags);
                if (noclip)
                {
                    result->X = adjusted.X;
                    result->Z = adjusted.Z;
                }
                return;
            }
        }
        walkSweep!.Original(state, result, hit, origin, target, flags);
    }

    private void MoveFlight(nint state)
    {
        bool previous = movingInFlight;
        movingInFlight = (noclip || settings.AirSpeed != 1) && Owns(state, 0x30, MovementStateOptions.Flying);
        try { flight!.Original(state); }
        finally { movingInFlight = previous; }
    }

    private void SweepFlight(Vector4* result, Vector4* origin, Vector4* direction, float distance, int mode, int flags)
    {
        // Mode 1 is the directional input step. Leave landing and probing sweeps to the game.
        if (mode == 1 && movingInFlight &&
            result != null && origin != null && direction != null)
        {
            float adjustedDistance = distance * settings.AirSpeed;
            var position = *origin + *direction * adjustedDistance;
            if (distance >= 0 && ValidStep(*origin, position))
            {
                if (noclip)
                {
                    var neutral = Vector4.Zero;
                    flightSweep!.Original(result, origin, &neutral, 0, mode, flags);
                    result->X = position.X;
                    result->Y = position.Y;
                    result->Z = position.Z;
                }
                else flightSweep!.Original(result, origin, direction, adjustedDistance, mode, flags);
                return;
            }
        }
        flightSweep!.Original(result, origin, direction, distance, mode, flags);
    }

    private static bool ValidStep(Vector4 origin, Vector4 position) =>
        ActorRootKeyframe.IsFinitePosition(new(position.X, position.Y, position.Z)) &&
        Vector3.DistanceSquared(new(origin.X, origin.Y, origin.Z), new(position.X, position.Y, position.Z)) <= 25;

    internal void Stop()
    {
        lease = null;
        noclip = false;
        if (walk is { IsEnabled: true }) walk.Disable();
        if (walkSweep is { IsEnabled: true }) walkSweep.Disable();
        if (flight is { IsEnabled: true }) flight.Disable();
        if (flightSweep is { IsEnabled: true }) flightSweep.Disable();
    }

    public void Dispose()
    {
        Stop();
        walk?.Dispose();
        walkSweep?.Dispose();
        flight?.Dispose();
        flightSweep?.Dispose();
        walk = null;
        walkSweep = null;
        flight = null;
        flightSweep = null;
    }
}
