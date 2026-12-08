#nullable enable
using System;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Game.Hyperborea;

// Camera-relative Noclip and key consumption from Hyperborea.Tick/Utils.RotatePoint.
internal sealed unsafe class HyGhostMotion(HyLocalActorAccess access, IKeyState keys)
{
    private static readonly int[] MovementKeys = ['W', 'A', 'S', 'D', 0x20, 0x10, 0xA0, 0xA1];
    private HyLocalActorAccess.Lease? lease;

    internal string Status { get; private set; } = "";

    internal void Advance(float seconds, float speed, bool acceptKeys)
    {
        if (lease == null && !access.Activate(out _, out lease)) { Status = access.Status; return; }
        if (lease == null || access.Resolve(lease) is not { } actor) { Stop(); return; }
        if (!acceptKeys || !DirectorInput.IsGameForeground()) return;

        var cameras = CameraManager.Instance();
        var camera = cameras == null ? null : cameras->GetActiveCamera();
        if (camera == null || GameObject.MemberFunctionPointers.SetPosition == null)
        {
            Status = "当前客户端未解析到幽灵移动所需的位置或相机入口。";
            return;
        }
        var axes = new Vector3(Axis('A', 'D'), Axis(0x20, 0x10), Axis('W', 'S'));
        var position = actor.Position;
        var step = Step(axes, camera->DirH, seconds, speed);
        if (step == Vector3.Zero || !HyWorldRuntime.ValidPosition(position) ||
            !HyWorldRuntime.ValidPosition(position + step)) return;
        foreach (int key in MovementKeys)
            if (keys.IsVirtualKeyValid(key) && keys.GetRawValue(key) != 0) keys.SetRawValue(key, 0);
        var next = position + step;
        ((GameObject*)actor.Address)->SetPosition(next.X, next.Y, next.Z);
        Status = "";
    }

    internal static Vector3 Step(Vector3 axes, float cameraYaw, float seconds, float speed)
    {
        if (!float.IsFinite(cameraYaw) || !float.IsFinite(seconds) || seconds <= 0 ||
            !float.IsFinite(speed) || speed <= 0 || !float.IsFinite(axes.LengthSquared())) return Vector3.Zero;
        if (axes.LengthSquared() > 1) axes = Vector3.Normalize(axes);
        var (sin, cos) = MathF.SinCos(MathF.PI - cameraYaw);
        return new Vector3(axes.X * cos - axes.Z * sin, axes.Y, axes.X * sin + axes.Z * cos)
            * (speed * Math.Min(seconds, .05f));
    }

    internal void Stop()
    {
        lease = null;
        Status = "";
    }

    private float Axis(int positive, int negative) => (Down(positive) ? 1 : 0) - (Down(negative) ? 1 : 0);
    private bool Down(int key) => keys.IsVirtualKeyValid(key) && keys.GetRawValue(key) != 0 ||
        DirectorInput.IsNativeKeyDown(key);
}
