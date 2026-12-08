using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal sealed unsafe class AaaCameraInput(IGameInteropProvider interop, ISigScanner scanner, IPluginLog log) : IDisposable
{
    private const float TurnPerPixel = .003f;
    private const float PitchLimit = MathF.PI / 2 - .01f;
    private Hook<InputManager.Delegates.GetInputStatus>? inputStatus;
    private Hook<InputData.Delegates.GetAxisInput>? axisInput;
    private bool ownsInput;
    private bool lockCharacter;
    private readonly AaaCharacterMovementLock movementLock = new();
    private double wheelSteps;

    internal bool TryInitialize()
    {
        if (inputStatus != null && axisInput != null) return true;
        try
        {
            var statusAddress = (nint)InputManager.MemberFunctionPointers.GetInputStatus;
            var axisAddress = (nint)InputData.MemberFunctionPointers.GetAxisInput;
            if (statusAddress == 0 || axisAddress == 0) return false;
            inputStatus = interop.HookFromAddress<InputManager.Delegates.GetInputStatus>(statusAddress, GetInputStatus);
            axisInput = interop.HookFromAddress<InputData.Delegates.GetAxisInput>(axisAddress, GetAxisInput);
            inputStatus.Enable();
            axisInput.Enable();
            return true;
        }
        catch (Exception ex)
        {
            Dispose();
            log.Warning(ex, "AAA could not isolate free-camera keyboard and stick controls.");
            return false;
        }
    }

    internal bool Update(CameraKeyframe frame, float dt, bool ownsViewportDrag, bool allowsViewportWheel)
    {
        if (dt <= 0 || !Volatile.Read(ref ownsInput)) return false;
        nint foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        GetWindowThreadProcessId(foreground, out uint process);
        if (process != (uint)Environment.ProcessId) return false;
        var framework = Framework.Instance();
        if (framework == null) return false;

        var bindings = UIInputData.Instance();
        var cursor = framework->CursorInputs;
        var heldButtons = (Down(0x01) ? MouseButtonFlags.LBUTTON : 0) |
            (Down(0x02) ? MouseButtonFlags.RBUTTON : 0);
        var mouse = ReadViewportMouse(cursor, heldButtons, ownsViewportDrag, out var buttons);
        AaaCameraTrace.Record(AaaCameraTrace.Stage.Input, (long)heldButtons,
            cursor.DeltaX, cursor.DeltaY, mouse.X, mouse.Y);
        if (allowsViewportWheel && cursor.MouseWheel != 0)
            wheelSteps = AdvanceWheelSpeed(wheelSteps, cursor.MouseWheel);
        bool leftMouse = (buttons & MouseButtonFlags.LBUTTON) != 0;
        bool rightMouse = (buttons & MouseButtonFlags.RBUTTON) != 0;

        var pad = framework->GamepadInputs;
        Vector2 padMovement = ReadStick(-pad.LeftStickX, pad.LeftStickY);
        Vector2 padTurn = ReadStick(-pad.RightStickX, -pad.RightStickY);
        mouse += padTurn * (600 * Math.Clamp(dt, 0, .05f));
        var modifiers = bindings == null ? KeyModifierFlag.None : bindings->CurrentKeyModifier;
        bool right = KeyboardDown(bindings, InputId.MOVE_RIGHT, modifiers, 'D') ||
            KeyboardDown(bindings, InputId.MOVE_STRIFE_R, modifiers);
        bool left = KeyboardDown(bindings, InputId.MOVE_LEFT, modifiers, 'A') ||
            KeyboardDown(bindings, InputId.MOVE_STRIFE_L, modifiers);
        bool up = KeyboardDown(bindings, InputId.JUMP, modifiers, 0x20) ||
            KeyboardDown(bindings, InputId.MOVE_RETENTION, modifiers) ||
            (bindings != null && bindings->IsInputIdDown(InputId.MENU_OPTION));
        bool down = KeyboardDown(bindings, InputId.MOVE_DESCENT, modifiers, 'Q') ||
            (bindings != null && bindings->IsInputIdDown(InputId.CANCEL));
        var movement = new Vector3(Axis(right, left) + padMovement.X, Axis(up, down),
            ForwardInput(KeyboardDown(bindings, InputId.MOVE_FORE, modifiers, 'W'),
                KeyboardDown(bindings, InputId.MOVE_BACK, modifiers, 'S'),
                leftMouse, rightMouse) + padMovement.Y);
        if (movement == Vector3.Zero && mouse == Vector2.Zero) return false;
        Step(frame, movement, mouse, WheelSpeed(wheelSteps, Down(0x10)), dt);
        return true;
    }

    private static readonly double MinimumWheelStep = Math.Log(float.Epsilon / 2.0, 1.2);
    private static readonly double MaximumWheelStep = Math.Log(float.MaxValue / 8.0, 1.2);

    internal static double AdvanceWheelSpeed(double steps, int wheel) =>
        Math.Clamp(steps + wheel, MinimumWheelStep, MaximumWheelStep);

    internal static float WheelSpeed(double steps, bool accelerated = false) =>
        (float)(Math.Pow(1.2, steps) * (accelerated ? 8.0 : 2.0));

    private static bool KeyboardDown(UIInputData* input, InputId id, KeyModifierFlag modifiers, int fallback = 0)
    {
        var binding = input == null ? null : input->GetKeybind(id);
        if (binding == null) return fallback != 0 && Down(fallback);
        foreach (var key in binding->KeySettings)
        {
            int code = (int)key.Key;
            if (code is > 0 and <= byte.MaxValue && MatchesKeyboardModifier(key.KeyModifier, modifiers) && Down(code))
                return true;
        }
        return false;
    }

    // Shift is the camera speed modifier and can accompany an unmodified movement key.
    internal static bool MatchesKeyboardModifier(KeyModifierFlag required, KeyModifierFlag actual) =>
        actual == required || (required == KeyModifierFlag.None && actual == KeyModifierFlag.Shift);

    internal static Vector2 ReadMouseTurn(bool leftMouse, bool rightMouse, Vector2 delta) =>
        leftMouse || rightMouse ? delta : Vector2.Zero;

    internal static Vector2 ReadViewportMouse(in CursorInputData raw, MouseButtonFlags heldButtons,
        bool ownsViewportDrag, out MouseButtonFlags buttons)
    {
        const MouseButtonFlags cameraButtons = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        buttons = ownsViewportDrag ? heldButtons & cameraButtons : 0;
        return ReadMouseTurn((buttons & MouseButtonFlags.LBUTTON) != 0, (buttons & MouseButtonFlags.RBUTTON) != 0,
            new Vector2(raw.DeltaX, raw.DeltaY));
    }

    internal static float ForwardInput(bool forward, bool backward, bool leftMouse, bool rightMouse) =>
        Axis(forward || (leftMouse && rightMouse), backward);

    internal static Vector2 ReadStick(int x, int y)
    {
        var stick = new Vector2(x, y) / 99f;
        float length = stick.Length();
        const float deadzone = .16f;
        return length <= deadzone ? Vector2.Zero : (stick / length) * Math.Min(1f, (length - deadzone) / (1f - deadzone));
    }

    internal static void Step(CameraKeyframe frame, Vector3 movement, Vector2 mouse, float speed, float dt)
    {
        frame.HorizontalRotation = MathF.IEEERemainder(frame.HorizontalRotation - mouse.X * TurnPerPixel, 2 * MathF.PI);
        frame.VerticalRotation = Math.Clamp(frame.VerticalRotation - mouse.Y * TurnPerPixel, -PitchLimit, PitchLimit);
        var forward = CameraReadMath.DirectionFromYawPitch(frame.HorizontalRotation, frame.VerticalRotation);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var delta = right * movement.X + Vector3.UnitY * movement.Y + forward * movement.Z;
        float magnitude = delta.Length();
        if (magnitude > 1) delta /= magnitude;
        float aimDistance = Math.Max(.01f, Vector3.Distance(frame.LookAt, frame.Position));
        var position = frame.Position + delta * (speed * Math.Clamp(dt, 0, .05f));
        var lookAt = position + forward * aimDistance;
        if (lookAt != position && float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z) &&
            float.IsFinite(lookAt.X) && float.IsFinite(lookAt.Y) && float.IsFinite(lookAt.Z))
        {
            frame.Position = position;
            frame.LookAt = lookAt;
        }
    }

    // Input capture lasts for the free-camera session, even when an editor
    // widget temporarily owns the mouse or keyboard for a frame.
    internal void Capture() => Volatile.Write(ref ownsInput, true);

    internal void Release()
    {
        Volatile.Write(ref ownsInput, false);
        movementLock.Release();
    }

    internal bool SetCharacterLock(bool enabled)
    {
        Volatile.Write(ref lockCharacter, enabled);
        if (!enabled || !Volatile.Read(ref ownsInput))
        {
            movementLock.Release();
            return true;
        }

        try
        {
            return movementLock.TryAcquire(scanner);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "AAA could not acquire the native character movement lock.");
            return false;
        }
    }

    internal bool SuppressesAction(InputCode code) =>
        Volatile.Read(ref ownsInput) && (IsNativeCameraAction(code) || (Volatile.Read(ref lockCharacter) && IsCharacterAction(code)));

    // Native axes 3 through 6 are the two gamepad sticks. Leave the mouse
    // axes and scroll input available to the UI.
    internal bool SuppressesAxis(int axis) => Volatile.Read(ref ownsInput) &&
        (axis is 5 or 6 || (Volatile.Read(ref lockCharacter) && axis is 3 or 4));

    private bool GetInputStatus(InputManager* manager, InputCode code) =>
        !SuppressesAction(code) && inputStatus!.Original(manager, code);

    private int GetAxisInput(InputData* data, int axis) =>
        SuppressesAxis(axis) ? 0 : axisInput!.Original(data, axis);

    internal static bool IsCameraInput(InputCode code) => IsCharacterAction(code) || IsNativeCameraAction(code);

    private static bool IsCharacterAction(InputCode code) => code is InputCode.MOVE_FORE or InputCode.MOVE_BACK or
        InputCode.MOVE_LEFT or InputCode.MOVE_RIGHT or InputCode.MOVE_STRIFE_L or InputCode.MOVE_STRIFE_R or
        InputCode.MOVE_DESCENT or InputCode.MOVE_RETENTION or InputCode.MOVE_ANGLE_RISING or InputCode.MOVE_ANGLE_DESCENT;

    private static bool IsNativeCameraAction(InputCode code) => code is
        InputCode.CAMERA_UP or InputCode.CAMERA_DOWN or InputCode.CAMERA_LEFT or InputCode.CAMERA_RIGHT or
        InputCode.CAMERA_ZOOMIN or InputCode.CAMERA_ZOOMOUT;

    private static float Axis(bool positive, bool negative) => (positive ? 1 : 0) - (negative ? 1 : 0);
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    public void Dispose()
    {
        Release();
        try
        {
            axisInput?.Dispose();
        }
        finally
        {
            axisInput = null;
            inputStatus?.Dispose();
            inputStatus = null;
        }
    }
}
