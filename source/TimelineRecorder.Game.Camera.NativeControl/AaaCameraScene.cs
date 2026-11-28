using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;
using GameCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;

namespace TimelineRecorder.Game.Camera.NativeControl;

// The scene-update bridge comes from AAA 1.0.2.12's pre-integration camera,
// adapted at the time from Brio's CameraService. See THIRD_PARTY_NOTICES.md.
internal sealed unsafe class AaaCameraScene(IGameInteropProvider interop, ISigScanner scanner, IClientState client, IPluginLog log) : IDisposable
{
    internal const string SceneUpdateSignature = "48 89 5C 24 18 57 48 81 EC B0 00 00 00 F6 81 F0 00 00 00 01 48 8B D9 48 89 B4 24 C8 00 00 00";
    internal const string MatrixLoadSignature = "E8 ?? ?? ?? ?? 48 8B 93 90 02 ?? ?? 48 8D 4C 24 40";
    private const string SupportedBuild = "2026.11.03.0000.0000";

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void SceneUpdate(SceneCamera* camera);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    internal delegate void MatrixLoad(RenderCamera* camera, nint matrix);

    private sealed record ViewSample(nint Camera, bool Gpose, Matrix4x4 View, float Fov, long TraceId);
    private Hook<SceneUpdate>? hook;
    private MatrixLoad? loadMatrix;
    private ViewSample? pending;
    private bool initializationAttempted;
    private readonly object viewGate = new();
    private readonly record struct ViewChange(Matrix4x4 Original, Matrix4x4 Written);
    private readonly record struct RenderState(Matrix4x4 View, Matrix4x4 Projection, Matrix4x4 Projection2, Vector3 Origin, float Fov)
    {
        internal static RenderState Read(RenderCamera* camera) =>
            new(camera->ViewMatrix, camera->ProjectionMatrix, camera->ProjectionMatrix2, camera->Origin, camera->FoV);
    }
    private readonly record struct RenderChange(RenderState Original, RenderState Written);

    // A world camera and a GPose camera can take turns using the same renderer.
    // Keep the two lifetimes separate and restore only pointers supplied by the game.
    private readonly Dictionary<nint, ViewChange> sceneViews = new();
    private readonly Dictionary<nint, RenderChange> renderViews = new();

    internal string Status { get; private set; } = "AAA camera rendering idle.";
    internal bool HasPublishedFrame => Volatile.Read(ref pending) != null;

    internal bool TryPublish(GameCamera* camera, bool gpose, CameraKeyframe frame)
    {
        if (camera == null || camera->SceneCamera.RenderCamera == null || !TryBuildView(frame, out var view))
        {
            Status = "AAA camera has no usable active scene or pose.";
            return false;
        }
        if (!EnsureHook()) return false;
        lock (viewGate)
        {
            long traceId = AaaCameraTrace.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            AaaCameraTrace.Record(AaaCameraTrace.Stage.Publish, traceId, frame.HorizontalRotation, frame.VerticalRotation);
            Volatile.Write(ref pending, new ViewSample((nint)camera, gpose, view, frame.Fov, traceId));
        }
        Status = "AAA camera view active.";
        return true;
    }

    internal void Release(SceneCamera* active, MatrixLoad? loader = null)
    {
        lock (viewGate)
        {
            Volatile.Write(ref pending, null);
            loader ??= loadMatrix;
            if (active == null || loader == null) return;
            try { RestorePreviousFrame(active, loader); }
            catch (Exception ex) { FailRender(ex, "Restoring the released AAA camera view failed."); }
        }
    }

    private bool EnsureHook()
    {
        if (hook != null) return true;
        if (initializationAttempted) return false;
        initializationAttempted = true;
        try
        {
            string? gameDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            if (gameDirectory == null || File.ReadAllText(Path.Combine(gameDirectory, "ffxivgame.ver")).Trim() != SupportedBuild)
            {
                Status = "AAA camera rendering requires the validated FFXIV CN 7.58 build.";
                return false;
            }
            var address = scanner.ScanText(SceneUpdateSignature);
            var loader = scanner.ScanText(MatrixLoadSignature);
            if (address == 0 || loader == 0) throw new InvalidOperationException("Camera render functions could not be resolved.");
            loadMatrix = Marshal.GetDelegateForFunctionPointer<MatrixLoad>(loader);
            hook = interop.HookFromAddress<SceneUpdate>(address, UpdateScene);
            hook.Enable();
            return true;
        }
        catch (Exception ex)
        {
            hook?.Dispose();
            hook = null;
            Status = "AAA camera rendering unavailable: " + ex.GetType().Name;
            log.Warning(ex, "Enabling the AAA camera scene update failed.");
            return false;
        }
    }

    private void UpdateScene(SceneCamera* scene)
    {
        // Revert only fields still holding our last values before the game updates
        // them. Native changes from the game or another plugin take precedence.
        try
        {
            lock (viewGate) RestorePreviousFrame(scene, loadMatrix!);
        }
        catch (Exception ex)
        {
            FailRender(ex, "Restoring the AAA camera view failed.");
        }

        hook!.Original(scene);
        lock (viewGate)
        {
            var sample = pending;
            if (sample == null || scene == null || !client.IsLoggedIn || sample.Gpose != client.IsGPosing)
                return;
            try
            {
                var manager = GameCameraManager.Instance();
                var active = manager == null ? null : manager->GetActiveCamera();
                if (active != null && (nint)active == sample.Camera && scene == &active->SceneCamera && scene->RenderCamera != null)
                {
                    ApplyView(scene, sample.View, sample.Fov, loadMatrix!);
                    AaaCameraTrace.Record(AaaCameraTrace.Stage.Apply, sample.TraceId);
                }
            }
            catch (Exception ex)
            {
                FailRender(ex, "Applying the AAA camera view failed.");
            }
        }
    }

    private void FailRender(Exception exception, string message)
    {
        Status = message + " " + exception.GetType().Name;
        Volatile.Write(ref pending, null);
        log.Warning(exception, message);
    }

    internal void ApplyView(SceneCamera* scene, Matrix4x4 view, float fov, MatrixLoad load)
    {
        var render = scene->RenderCamera;
        sceneViews[(nint)scene] = new(scene->ViewMatrix, view);
        var original = RenderState.Read(render);
        // Loading a view also builds both native projection matrices from FoV.
        if (!render->IsOrtho && float.IsFinite(fov) && fov is >= .01f and <= 3.13f)
            render->FoV = fov;

        scene->ViewMatrix = view;
        try
        {
            LoadView(render, view, load);
        }
        finally
        {
            renderViews[(nint)render] = new(original, RenderState.Read(render));
        }
    }

    internal void RestorePreviousFrame(SceneCamera* scene, MatrixLoad load)
    {
        if (scene == null) return;
        if (sceneViews.Remove((nint)scene, out var view) && (Matrix4x4)scene->ViewMatrix == view.Written)
            scene->ViewMatrix = view.Original;

        var render = scene->RenderCamera;
        if (render == null || !renderViews.Remove((nint)render, out var state)) return;
        var current = RenderState.Read(render);
        render->FoV = current.Fov.Equals(state.Written.Fov) ? state.Original.Fov : current.Fov;
        try
        {
            if (current.View == state.Written.View && current.View != state.Original.View)
                LoadView(render, state.Original.View, load);
        }
        finally
        {
            // The loader also rewrites projection and origin on restore. Retain
            // native changes made by other camera work since our last write.
            render->ProjectionMatrix = current.Projection == state.Written.Projection ? state.Original.Projection : current.Projection;
            render->ProjectionMatrix2 = current.Projection2 == state.Written.Projection2 ? state.Original.Projection2 : current.Projection2;
            render->Origin = current.Origin == state.Written.Origin ? state.Original.Origin : current.Origin;
        }
    }

    private static void LoadView(RenderCamera* render, Matrix4x4 view, MatrixLoad load)
    {
        // The 7.58 camera loader reads its input with aligned SSE loads.
        byte* storage = stackalloc byte[sizeof(Matrix4x4) + 15];
        var aligned = (Matrix4x4*)(((nuint)storage + 15) & ~(nuint)15);
        *aligned = view;
        load(render, (nint)aligned);
    }

    internal static bool TryBuildView(CameraKeyframe frame, out Matrix4x4 view)
    {
        view = default;
        if (!Finite(frame.Position) || !CameraReadMath.TryReadCameraAxes(frame, out var right, out var up, out var back)) return false;
        // The native perspective projection uses W = -Z. Its look-at routine
        // forms the view Z axis from position minus look-at.
        view = new Matrix4x4(right.X, up.X, back.X, 0, right.Y, up.Y, back.Y, 0,
            right.Z, up.Z, back.Z, 0, -Vector3.Dot(frame.Position, right), -Vector3.Dot(frame.Position, up),
            -Vector3.Dot(frame.Position, back), 1);
        return Finite(right) && Finite(up) && Finite(new Vector3(view.M41, view.M42, view.M43));
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public void Dispose()
    {
        try
        {
            var manager = hook != null && client.IsLoggedIn ? GameCameraManager.Instance() : null;
            var active = manager == null ? null : manager->GetActiveCamera();
            Release(active == null ? null : &active->SceneCamera);
        }
        finally
        {
            hook?.Dispose();
            hook = null;
            lock (viewGate)
            {
                sceneViews.Clear();
                renderViews.Clear();
            }
        }
    }
}
