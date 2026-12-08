#nullable enable
using System;
using Dalamud.Plugin.Services;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Game.Hyperborea;

internal readonly record struct HyMotionSettings(float GroundSpeed, float AirSpeed)
{
    internal static HyMotionSettings Default => new(1, 1);
    internal float JumpHeight { get; init; } = 1;
    internal float TakeoffSpeed { get; init; } = 1;
    internal float FallSpeed { get; init; } = 1;
    internal float JumpAnimationSpeed { get; init; } = 1;
    internal float AnimationSpeed { get; init; } = 1;
    // Keeps the pre-jump ground momentum while airborne. Only meaningful when GroundSpeed != 1.
    internal float JumpInertia { get; init; } = 1;
    // Panel shortcut: one speed slider drives ground, air and jump inertia together.
    internal static HyMotionSettings Uniform(float speed) => new(speed, speed) { JumpInertia = 1 };

    internal bool IsValid => GroundSpeed is >= .1f and <= 30 && AirSpeed is >= .1f and <= 50 &&
        JumpHeight is >= .25f and <= 10 && TakeoffSpeed is >= .1f and <= 3 && FallSpeed is >= .1f and <= 3 &&
        JumpAnimationSpeed is >= .1f and <= 3 && AnimationSpeed is >= .1f and <= 3 &&
        JumpInertia is >= 0 and <= 2;
}

internal sealed class HyMotion(IFramework framework, HyLocalActorAccess access, IGameInteropProvider interop,
    ISigScanner scanner, IPluginLog log, IKeyState keys, Func<bool> allowsMovement,
    Func<bool> allowsFlight, Func<uint> mapVisit, Func<bool> directorOwnsInput,
    Func<bool> textInput) : IDisposable
{
    private readonly HyNativeMotion native = new(access, interop, scanner, log);
    private readonly HyForcedFlight flight = new(access, interop, scanner, log);
    private readonly HyJumpMotion jump = new(access, interop, scanner, log);    private readonly HyGhostMotion ghost = new(access, keys);
    private bool requestedNoclip;

    internal HyMotionSettings Settings { get; private set; } = HyMotionSettings.Default;
    internal bool Noclip => native.NoclipActive;
    internal bool AllowFlight { get; private set; } = true;
    internal bool GhostActive { get; private set; }
    internal float GhostSpeed { get; private set; } = 3;
    internal string FlightStatus => flight.Status;
    internal string Status => GhostActive ? ghost.Status : native.Status.Length == 0 ? jump.Status : native.Status;

    internal void Configure(HyMotionSettings value) => _ = framework.RunOnFrameworkThread(() =>
    {
        if (value.IsValid) Settings = value;
    });

    internal void QueueNoclip(bool enabled) => _ = framework.RunOnFrameworkThread(() =>
    {
        requestedNoclip = enabled;
    });

    internal void QueueFlight(bool enabled) => _ = framework.RunOnFrameworkThread(() =>
    {
        AllowFlight = enabled;
    });

    internal void QueueGhost(bool enabled) => _ = framework.RunOnFrameworkThread(() =>
    {
        GhostActive = enabled && allowsFlight();
        if (!GhostActive) ghost.Stop();
    });

    internal void SetGhostSpeed(float speed) => _ = framework.RunOnFrameworkThread(() =>
    {
        if (speed is >= 3 and <= 30) GhostSpeed = speed;
    });

    internal void QueueRefresh() => _ = framework.RunOnFrameworkThread(() =>
    {
        if (!allowsFlight()) return;
        GhostActive = false;
        ghost.Stop();
        AllowFlight = true;
        flight.Advance(true, mapVisit(), acceptKeys: false, refresh: true);
    });

    internal void QueueReset() => _ = framework.RunOnFrameworkThread(() =>
    {
        Settings = HyMotionSettings.Default;
        GhostSpeed = 3;
        GhostActive = false;
        ghost.Stop();
        requestedNoclip = false;
        native.Stop();
        jump.Stop();
    });

    internal void Advance()
    {
        bool director = directorOwnsInput();
        bool acceptKeys = !director && !textInput() && !DirectorInput.IsGameTextInputActive();
        uint visit = mapVisit();
        flight.Advance(AllowFlight && allowsFlight() && !GhostActive, visit, acceptKeys);
        if (!allowsMovement())
        {
            GhostActive = false;
            ghost.Stop();
            requestedNoclip = false;
            native.Stop();
            jump.Stop();
            return;
        }
        if (director || GhostActive)
        {
            native.Stop();
            jump.Stop();
            if (GhostActive && allowsFlight() && flight.StopForTravel())
                ghost.Advance((float)framework.UpdateDelta.TotalSeconds, GhostSpeed, acceptKeys);
            return;
        }
        native.Update(Settings, requestedNoclip);
        jump.Advance(Settings);
    }

    internal void Stop()
    {
        requestedNoclip = false;
        GhostActive = false;
        ghost.Stop();
        native.Stop();
        jump.Stop();
        flight.StopForTravel();
        flight.Reset();
    }

    internal bool PrepareSceneChange()
    {
        native.Stop();
        jump.Stop();
        ghost.Stop();
        return flight.StopForTravel();
    }

    public void Dispose()
    {
        flight.Dispose();
        jump.Dispose();
        native.Dispose();
    }
}
