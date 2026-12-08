using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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
    // The update reads the scene flags and computes the view into SceneCamera.ViewMatrix.
    private static ReadOnlySpan<byte> UpdateEntry =>
        [0x48,0x89,0x5C,0x24,0x18,0x57,0x48,0x81,0xEC,0xB0,0x00,0x00,0x00,0xF6,0x81,0xF0,
         0x00,0x00,0x00,0x01,0x48,0x8B,0xD9,0x48,0x89,0xB4,0x24,0xC8,0x00,0x00,0x00,0x75,
         0x20,0x48,0x8D,0xB9,0xA0,0x00,0x00,0x00];
    // It passes SceneCamera.RenderCamera and that view to the native matrix loader via jmp rel32.
    private static ReadOnlySpan<byte> RenderCall =>
        [0x48,0x8B,0x8B,0xE0,0x00,0x00,0x00,0x48,0x8B,0xD7,0x48,0x8B,0x9C,0x24,0xD0,0x00,
         0x00,0x00,0x48,0x81,0xC4,0xB0,0x00,0x00,0x00,0x5F,0xE9];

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
        if (camera == null || !TryBuildView(frame, out var view))
        {
            Status = "AAA camera has no usable active scene or pose.";
            return false;
        }
        if (!EnsureHook()) return false;
        if (camera->SceneCamera.RenderCamera == null)
        {
            Status = "AAA camera is waiting for the scene renderer.";
            return false;
        }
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
            if (scanner.TextSectionBase == 0 || scanner.TextSectionSize <= 0 || !SupportsCameraLayout() ||
                !TryLocateRenderer(new ReadOnlySpan<byte>((void*)scanner.TextSectionBase, scanner.TextSectionSize),
                    out int update, out int load))
            {
                Status = "The scene camera layout or renderer could not be identified on this client.";
                log.Warning(Status);
                return false;
            }
            // Dalamud can scan a pristine copy. Install the hook at the corresponding host address.
            var liveText = scanner.Module.BaseAddress + (nint)scanner.TextSectionOffset;
            loadMatrix = Marshal.GetDelegateForFunctionPointer<MatrixLoad>(liveText + load);
            hook = interop.HookFromAddress<SceneUpdate>(liveText + update, UpdateScene);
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

    internal static bool SupportsCameraLayout() =>
        Marshal.OffsetOf<GameCamera>(nameof(GameCamera.SceneCamera)) == 0x10 &&
        Marshal.OffsetOf<SceneCamera>(nameof(SceneCamera.Position)) == 0x50 &&
        Marshal.OffsetOf<SceneCamera>(nameof(SceneCamera.LookAtVector)) == 0x80 &&
        Marshal.OffsetOf<SceneCamera>(nameof(SceneCamera.ViewMatrix)) == 0xA0 &&
        Marshal.OffsetOf<SceneCamera>(nameof(SceneCamera.RenderCamera)) == 0xE0 &&
        Marshal.OffsetOf<SceneCamera>(nameof(SceneCamera.Flags)) == 0xF0 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.ViewMatrix)) == 0x10 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.ProjectionMatrix2)) == 0x50 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.Origin)) == 0x90 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.ProjectionMatrix)) == 0x1A0 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.FoV)) == 0x1E8 &&
        Marshal.OffsetOf<RenderCamera>(nameof(RenderCamera.IsOrtho)) == 0x200;

    internal static bool TryLocateRenderer(ReadOnlySpan<byte> text, out int update, out int load)
    {
        load = -1;
        update = text.IndexOf(UpdateEntry);
        if (update < 0 || text[(update + 1)..].IndexOf(UpdateEntry) >= 0) return false;
        var body = text.Slice(update, Math.Min(0x300, text.Length - update));
        int call = body.IndexOf(RenderCall);
        int operand = call + RenderCall.Length;
        if (call < 0 || operand > body.Length - sizeof(int) || body[operand..].IndexOf(RenderCall) >= 0) return false;
        long target = (long)update + operand + sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(body[operand..]);
        if (target < 0 || target > text.Length - 0x1A1) return false;
        // Check the loader's view copy, orthographic switch, FoV, projection output and origin writes.
        var loader = text[(int)target..];
        if (!loader[0x1F..].StartsWith((ReadOnlySpan<byte>)[0x0F,0x28,0x02,0x48,0x8B,0xD9,0x0F,0x11,0x41,0x10]) ||
            !loader[0x58..].StartsWith((ReadOnlySpan<byte>)[0x48,0x83,0xC1,0x50,0x80,0xBB,0x00,0x02,0x00,0x00,0x00]) ||
            !loader[0xAD..].StartsWith((ReadOnlySpan<byte>)[0xF3,0x0F,0x10,0x8B,0xE8,0x01,0x00,0x00]) ||
            !loader[0x10B..].StartsWith((ReadOnlySpan<byte>)[0x0F,0x11,0x83,0xA0,0x01,0x00,0x00]) ||
            !loader[0x189..].StartsWith((ReadOnlySpan<byte>)[0xF3,0x0F,0x11,0x83,0x90,0x00,0x00,0x00])) return false;
        load = (int)target;
        return true;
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
