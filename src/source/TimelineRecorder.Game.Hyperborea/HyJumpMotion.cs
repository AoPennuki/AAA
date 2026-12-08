#nullable enable
using System;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace TimelineRecorder.Game.Hyperborea;

// Native jump and locomotion speed handling adapted from the local CN758 JumpHeight source.
internal sealed unsafe class HyJumpMotion(HyLocalActorAccess access, IGameInteropProvider interop,
    ISigScanner scanner, IPluginLog log) : IDisposable
{
    internal const string JumpStartSignature =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 30 48 8B 81 B8 00 00 00 8B EA 0F 29 74 24 20 0F 28 F2 48 8B D9";
    internal const string DescentSignature =
        "40 57 48 83 EC 70 48 8B F9 8B 89 C0 00 00 00 8D 41 FE 83 F8 02 0F 87 ?? ?? ?? ?? 0F B6 87 F1 00 00 00 3C 03 75";

    private delegate void StartJump(nint state, int kind, float velocity);
    private delegate void UpdateJump(nint state);
    private Hook<StartJump>? start;
    private Hook<UpdateJump>? descent;
    private HyLocalActorAccess.Lease? owner;
    private bool attempted;
    private nint jumpState;
    private float elapsed, baseAnimationSpeed, appliedAnimationSpeed;
    private ushort animationId;
    private HyMotionSettings settings;
    private Vector3 momentum;

    internal string Status { get; private set; } = "";

    internal void Advance(HyMotionSettings value)
    {
        bool changeTiming = value.TakeoffSpeed != 1 || value.FallSpeed != 1;
        bool inertia = value.JumpInertia != 1 && value.GroundSpeed > 1;
        if (value.JumpHeight == 1 && !changeTiming && value.JumpAnimationSpeed == 1 && value.AnimationSpeed == 1 &&
            !inertia)
        { Stop(); return; }
        if (owner != null && access.Resolve(owner) == null) Stop();
        if (owner == null && !access.Activate(out _, out owner)) return;
        settings = value;
        if (value.JumpHeight != 1 || changeTiming || inertia)
        {
            if (!attempted) Initialize();
            if (start is { IsEnabled: false }) start.Enable();
            if ((changeTiming || inertia) && descent is { IsEnabled: false }) descent.Enable();
        }
        else if (start is { IsEnabled: true }) start.Disable();
        if (!changeTiming && !inertia && descent is { IsEnabled: true }) descent.Disable();
        ApplyAnimation();
    }

    private void Initialize()
    {
        attempted = true;
        try
        {
            if (scanner.TryScanText(JumpStartSignature, out var entry))
                start = interop.HookFromAddress<StartJump>(entry, BeginJump);
            if (start != null && scanner.TryScanText(DescentSignature, out var update))
                descent = interop.HookFromAddress<UpdateJump>(update, AdvanceJump);
        }
        catch (Exception error) { log.Warning(error, "AAA could not initialize the local jump entries."); }
        if (start == null || descent == null) Status = "部分原生跳跃入口未解析。";
    }

    private bool OwnsJump(nint state)
    {
        if (state == 0 || owner == null || access.Resolve(owner) is not { } player) return false;
        var movement = &((Character*)player.Address)->MoveController;
        return state == (nint)movement + 0x10 && *(nint*)(state + 0xB8) == (nint)movement &&
            (nint)movement->OwnerObject == player.Address && movement->MovementState == MovementStateOptions.Normal;
    }

    private void BeginJump(nint state, int kind, float velocity)
    {
        bool local = kind == 1 && velocity > 0 && float.IsFinite(velocity) && OwnsJump(state);
        start!.Original(state, kind, local ? velocity * MathF.Sqrt(settings.JumpHeight) : velocity);
        if (!local) return;
        jumpState = state;
        elapsed = *(float*)(state + 0xC8);
        // Carry the pre-jump ground displacement into the arc. GroundSpeed 1 needs no help:
        // the native controller already keeps its own horizontal momentum.
        momentum = InertiaStep(HyNativeMotion.LastGroundStep, settings.GroundSpeed, settings.JumpInertia);
    }

    // The grounded step is already scaled by GroundSpeed; add the missing part back while airborne
    // so total travel matches the running speed instead of the unscaled native jump velocity.
    internal static Vector3 InertiaStep(Vector3 groundStep, float groundSpeed, float inertia) =>
        inertia > 0 && groundSpeed > 1
            ? groundStep * ((groundSpeed - 1) / groundSpeed) * inertia
            : default;

    private void AdvanceJump(nint state)
    {
        if (state == jumpState && OwnsJump(state))
        {
            var nativeElapsed = (float*)(state + 0xC8);
            float delta = *nativeElapsed - elapsed;
            if (*(byte*)(state + 0xF1) == 1 && delta is > 0 and <= .1f)
            {
                float rate = *(int*)(state + 0xC0) switch
                {
                    2 or 3 => settings.TakeoffSpeed,
                    4 => settings.FallSpeed,
                    _ => 1,
                };
                if (rate != 1) *nativeElapsed = elapsed + delta * rate;
            }
            descent!.Original(state);
            elapsed = *nativeElapsed;
            if (*(int*)(state + 0xC0) == 0)
            {
                jumpState = 0;
                momentum = default;
            }
            return;
        }
        descent!.Original(state);
    }

    private void ApplyAnimation(bool restoring = false)
    {
        if (owner == null || access.Resolve(owner, restoring: true) is not { } player ||
            ActionTimelineSequencer.MemberFunctionPointers.SetSlotSpeed == null)
        {
            animationId = 0;
            return;
        }
        var actor = (Character*)player.Address;
        var sequencer = &actor->Timeline.TimelineSequencer;
        ushort timeline = sequencer->TimelineIds[0];
        float current = sequencer->TimelineSpeeds[0];
        float rate = restoring ? 1 : timeline switch
        {
            31 or 32 or 33 or 59 or 60 or 61 => settings.JumpAnimationSpeed,
            _ when IsLocomotion(timeline) => settings.AnimationSpeed,
            _ => 1,
        };
        if (animationId != 0 && (animationId != timeline || rate == 1))
        {
            if (current == appliedAnimationSpeed) sequencer->SetSlotSpeed(0, current = baseAnimationSpeed);
            animationId = 0;
        }
        if (rate == 1 || !float.IsFinite(current) || current <= 0) return;
        if (animationId == 0 || current != appliedAnimationSpeed) baseAnimationSpeed = current;
        animationId = timeline;
        appliedAnimationSpeed = baseAnimationSpeed * rate;
        if (current != appliedAnimationSpeed) sequencer->SetSlotSpeed(0, appliedAnimationSpeed);
    }

    private static bool IsLocomotion(ushort id) => id is >= 13 and <= 16 or >= 22 and <= 27 or 30
        or >= 41 and <= 44 or >= 50 and <= 52 or 58 or 7557 or 7558
        or >= 12002 and <= 12005 or >= 12008 and <= 12011;

    internal void Stop()
    {
        if (animationId != 0) ApplyAnimation(restoring: true);
        owner = null;
        jumpState = 0;
        if (start is { IsEnabled: true }) start.Disable();
        if (descent is { IsEnabled: true }) descent.Disable();
    }

    public void Dispose()
    {
        Stop();
        descent?.Dispose();
        start?.Dispose();
    }
}
