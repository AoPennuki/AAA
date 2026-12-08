using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;
using GameCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace TimelineRecorder.Game.Camera.NativeControl;

internal sealed unsafe class AaaCameraDriver(
    IGameInteropProvider interop, ISigScanner scanner, IClientState client, IPluginLog log, ITargetManager targets)
    : ICameraDriver, IInspectableCameraDriver, IDisposable
{
    private readonly AaaCameraScene scene = new(interop, scanner, client, log);
    private readonly AaaCameraInput input = new(interop, scanner, log);
    private readonly CameraNativePointers diagnostics = new(log);

    private CameraKeyframe? held;
    private nint owner;
    private bool ownerGpose;
    private bool lockCharacter;
    private bool characterLockFailed;
    private Hook<GameCamera.Delegates.GetCameraTargetObject>? cameraTarget;
    public bool IsFocusTargetViewEnabled { get; private set; }

    public bool IsAvailable => GetActiveCamera() != null;
    private string status = "AAA camera ready.";
    public string Status => characterLockFailed && IsFreeCameraEnabled
        ? status + " Character movement lock unavailable." : status;
    public bool IsFreeCameraEnabled { get; private set; }
    internal Func<bool>? OwnsViewportDrag { get; set; }
    internal Func<bool>? AllowsViewportWheel { get; set; }
    internal Func<nint?>? ReadLocalObservation { get; set; }

    public IReadOnlyList<CameraPointerDiagnostic> GetCameraPointerDiagnostics() => diagnostics.GetDiagnostics();
    public NativeCameraSnapshot GetCameraSnapshot() => diagnostics.GetSnapshot();

    public bool TryRead(out CameraKeyframe frame)
    {
        var active = GetActiveCamera();
        if (held != null && scene.HasPublishedFrame && IsSameOwner(active))
        {
            frame = CopyPose(held);
            return true;
        }
        if (held != null) ReleaseInvalidFrame(active);
        if (active != null) return SafeCameraBackend.TryReadFrame(active, null, out frame);
        frame = new();
        return false;
    }

    public bool TryApply(CameraKeyframe frame) => TrySetManualFrame(frame);
    public bool TryPreview(CameraKeyframe frame) => TrySetManualFrame(frame);

    public bool TrySetManualFrame(CameraKeyframe frame)
    {
        var active = GetActiveCamera();
        if (held != null && !IsSameOwner(active)) StopPlayback();
        var pose = CopyPose(frame);
        if (!Publish(active, pose)) return false;
        return true;
    }

    public void SetFreeCameraEnabled(bool enabled)
    {
        if (!enabled)
        {
            if (IsFreeCameraEnabled) StopPlayback();
            return;
        }

        if (IsFreeCameraEnabled) return;
        var active = GetActiveCamera();
        if (active == null || !TryRead(out var frame))
        {
            status = "AAA free camera needs a logged-in scene.";
            return;
        }
        if (!Publish(active, frame)) return;
        if (!input.TryInitialize())
        {
            StopPlayback();
            status = "AAA free camera could not isolate character movement.";
            return;
        }
        input.Capture();
        IsFreeCameraEnabled = true;
        SetFreeCameraCharacterLock(lockCharacter);
        status = "AAA free camera active.";
    }

    public bool SetFreeCameraCharacterLock(bool enabled)
    {
        lockCharacter = enabled;
        characterLockFailed = !input.SetCharacterLock(enabled);
        return !characterLockFailed;
    }

    public void UpdateFreeCamera(float deltaSeconds)
    {
        if (held == null) return;
        var active = GetActiveCamera();
        if (!scene.HasPublishedFrame || !IsSameOwner(active))
        {
            ReleaseInvalidFrame(active);
            return;
        }
        if (!IsFreeCameraEnabled) return;
        var pose = CopyPose(held);
        if (input.Update(pose, deltaSeconds, OwnsViewportDrag?.Invoke() == true,
            AllowsViewportWheel?.Invoke() == true) && !Publish(active, pose))
            StopPlayback();
    }

    public bool SetFocusTargetView(bool enabled)
    {
        if (enabled == IsFocusTargetViewEnabled) return true;
        if (!enabled)
        {
            IsFocusTargetViewEnabled = false;
            cameraTarget?.Disable();
            return true;
        }

        var active = GetActiveCamera();
        var manager = active == null ? null : GameCameraManager.Instance();
        if (manager == null || active != manager->Camera || client.IsGPosing || active->VirtualTable == null)
            return false;
        nint address = (nint)active->VirtualTable->GetCameraTargetObject;
        if (address == 0) return false;
        try
        {
            cameraTarget ??= interop.HookFromAddress<GameCamera.Delegates.GetCameraTargetObject>(address, GetCameraTarget);
            cameraTarget.Enable();
            IsFocusTargetViewEnabled = true;
            return true;
        }
        catch (Exception ex)
        {
            cameraTarget?.Dispose();
            cameraTarget = null;
            log.Warning(ex, "AAA could not enable focus target viewing.");
            return false;
        }
    }

    private NativeObject* GetCameraTarget(GameCamera* camera)
    {
        if (IsFocusTargetViewEnabled && held == null && client.IsLoggedIn && !client.IsGPosing)
        {
            var manager = GameCameraManager.Instance();
            if (manager != null && camera != null && camera == manager->Camera && camera == manager->GetActiveCamera())
            {
                nint target = ReadLocalObservation?.Invoke() ?? SpectatedTarget(targets);
                if (target != 0) return (NativeObject*)target;
            }
        }
        return cameraTarget!.Original(camera);
    }

    internal static nint SpectatedTarget(ITargetManager targets) =>
        targets.FocusTarget?.Address is nint focus && focus != 0 ? focus : targets.SoftTarget?.Address ?? 0;

    internal bool TryGetHeldPosition(out Vector3 position)
    {
        var pose = held;
        position = pose?.Position ?? default;
        return pose != null && scene.HasPublishedFrame && IsSameOwner(GetActiveCamera());
    }

    public bool TryRestoreDefaults()
    {
        StopPlayback();
        return GetActiveCamera() != null;
    }

    public void StopPlayback()
    {
        bool owned = held != null || IsFreeCameraEnabled;
        var active = owned ? GetActiveCamera() : null;
        try
        {
            scene.Release(active == null ? null : &active->SceneCamera);
        }
        finally
        {
            input.Release();
            owner = 0;
            held = null;
            IsFreeCameraEnabled = false;
            characterLockFailed = false;
        }
        if (owned) status = "AAA camera released to the game.";
    }

    private void ReleaseInvalidFrame(GameCamera* active)
    {
        bool renderingFailed = IsSameOwner(active) && !scene.HasPublishedFrame;
        StopPlayback();
        if (renderingFailed) status = scene.Status;
    }

    private GameCamera* GetActiveCamera()
    {
        if (!client.IsLoggedIn || GameCameraManager.Addresses.GetActiveCamera.Value == 0 ||
            FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Addresses.Instance.Value == 0) return null;
        var manager = GameCameraManager.Instance();
        return manager == null ? null : manager->GetActiveCamera();
    }

    private bool IsSameOwner(GameCamera* active) =>
        active != null && owner == (nint)active && ownerGpose == client.IsGPosing;

    private bool Publish(GameCamera* active, CameraKeyframe frame)
    {
        bool gpose = client.IsGPosing;
        if (!scene.TryPublish(active, gpose, frame))
        {
            status = scene.Status;
            return false;
        }
        held = frame;
        owner = (nint)active;
        ownerGpose = gpose;
        status = IsFreeCameraEnabled ? "AAA free camera active." : scene.Status;
        return true;
    }

    internal static CameraKeyframe CopyPose(CameraKeyframe frame)
    {
        var pose = new CameraKeyframe { Position = frame.Position, LookAt = frame.LookAt, Fov = frame.Fov,
            Distance = frame.Distance, HorizontalRotation = frame.HorizontalRotation, VerticalRotation = frame.VerticalRotation,
            Roll = frame.Roll };
        if (Vector3.DistanceSquared(pose.Position, pose.LookAt) < 1e-8f)
            pose.LookAt = pose.Position + CameraReadMath.DirectionFromYawPitch(pose.HorizontalRotation, pose.VerticalRotation) *
                (float.IsFinite(pose.Distance) && pose.Distance > .001f ? pose.Distance : CameraReadMath.DefaultDistance);
        CameraReadMath.FillOrientationFromLookAt(pose, frame.Distance);
        if (!float.IsFinite(pose.Fov)) pose.Fov = CameraReadMath.DefaultFov;
        if (!float.IsFinite(pose.Distance)) pose.Distance = CameraReadMath.DefaultDistance;
        return pose;
    }

    public void Dispose()
    {
        StopPlayback();
        IsFocusTargetViewEnabled = false;
        try
        {
            cameraTarget?.Dispose();
            input.Dispose();
        }
        finally
        {
            scene.Dispose();
        }
    }
}
