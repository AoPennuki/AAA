using System;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// Calls the same 7.58 GPose parameter setters used after the native sliders.
// These setters update client look-at/eyelid parameters; no pose or bone keys are created.
internal sealed class GposeNativeEyeBridge(ISigScanner scanner, IPluginLog log)
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetManager();
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void SetTracking(nint context, nint actor, byte enabled, float intensity);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void SetManual(nint context, nint actor, byte enabled);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void SetOpening(nint context, nint actor, int eye, float amount);
    private GetManager? getManager;
    private SetTracking? setTracking;
    private SetManual? setManual;
    private SetOpening? setOpening;
    private bool attempted;
    private IObjectTable? objects;
    private ITargetManager? targets;
    private ActorBinding? binding;
    internal Func<ActorBinding, ICharacter?>? ResolveRemoteCarrier { private get; set; }
    public nint TargetActor { get; private set; }
    public string Status { get; private set; } = "原生眼开度更新入口尚未初始化。";

    public void ConfigureResolver(IObjectTable objects, ITargetManager targets) { this.objects = objects; this.targets = targets; }
    public void SetBinding(ActorBinding? binding) => this.binding = binding;

    private bool Initialize()
    {
        if (getManager != null && setTracking != null && setManual != null && setOpening != null) return true;
        if (attempted) return false;
        attempted = true;
        try
        {
            getManager = Marshal.GetDelegateForFunctionPointer<GetManager>(scanner.ScanText("E8 ?? ?? ?? ?? 48 8D B0 B0 01 00 00 48 8D 9E 00 02 00 00"));
            setTracking = Marshal.GetDelegateForFunctionPointer<SetTracking>(scanner.ScanText("E8 ?? ?? ?? ?? 44 0F B6 86 69 1E 01 00 48 8B D5 48 8B CB"));
            setManual = Marshal.GetDelegateForFunctionPointer<SetManual>(scanner.ScanText("E8 ?? ?? ?? ?? 0F 57 DB 41 8B C7 45 33 C0 48 8B D5 48 8B CB"));
            setOpening = Marshal.GetDelegateForFunctionPointer<SetOpening>(scanner.ScanText("48 89 5C 24 08 57 48 83 EC 30 48 8B 02 48 8B CA 0F 29 74 24 20 41 8B D8 0F 28 F3 FF 90 C0 00 00 00"));
            return true;
        }
        catch (Exception ex)
        {
            getManager = null; setTracking = null; setManual = null; setOpening = null;
            Status = "未能定位本版本 GPose 眼开度更新入口：" + ex.GetType().Name;
            log.Warning(ex, "Failed to initialize native GPose eye parameter setters.");
            return false;
        }
    }

    private unsafe bool TryGetTarget(out nint manager, out nint actor)
    {
        manager = actor = TargetActor = 0;
        if (!Initialize()) return false;
        manager = getManager!();
        if (manager == 0) { Status = "GPose 管理器未就绪。"; return false; }
        if (objects != null)
        {
            var resolved = binding == null ? null : ResolveRemoteCarrier is { } remote
                ? remote(binding) : ActorResolver.Resolve(binding, objects, targets?.Target);
            actor = resolved is ICharacter ? resolved.Address : 0;
            if (actor == 0) { Status = "找不到 AAA 眼开度轨道绑定的角色。"; return false; }
            if (ResolveRemoteCarrier != null)
            {
                var draw = ((Character*)actor)->GameObject.DrawObject;
                if (draw == null || draw->LoadState != 3 || draw->Object.GetObjectType() != ObjectType.CharacterBase ||
                    ((CharacterBase*)draw)->GetModelType() != CharacterBase.ModelType.Human)
                {
                    Status = "远端模型的人形眼开度接口尚未就绪。";
                    return false;
                }
            }
        }
        else actor = *(nint*)(manager + 0x38B8);
        if (actor == 0) { Status = "GPose 当前没有可调整眼开度的选中角色。"; return false; }
        TargetActor = actor;
        return true;
    }

    public unsafe bool TryRead(out NativeEyeKeyframe frame)
    {
        frame = new();
        if (!TryGetTarget(out _, out nint actor)) return false;
        // These are the same parameters written by the native setter functions:
        // GameObject.GetCharacterBase() -> Skeleton -> LookAtIkModule + 0x30.
        nint vtable = *(nint*)actor;
        if (vtable == 0 || *(nint*)(vtable + 0xC0) == 0) { Status = "角色模型尚未就绪。"; return false; }
        var getCharacterBase = (delegate* unmanaged<nint, nint>)(*(nint*)(vtable + 0xC0));
        nint model = getCharacterBase(actor);
        if (model == 0) { Status = "角色模型尚未就绪。"; return false; }
        nint skeleton = *(nint*)(model + 0xA0);
        if (skeleton == 0) { Status = "角色注视参数尚未就绪。"; return false; }
        nint module = *(nint*)(skeleton + 0x70);
        if (module == 0) { Status = "角色注视参数尚未就绪。"; return false; }
        byte* state = (byte*)(module + 0x30);
        float tracking = *(float*)(state + 0x110), left = *(float*)(state + 0x114), right = *(float*)(state + 0x118);
        if (!float.IsFinite(tracking) || !float.IsFinite(left) || !float.IsFinite(right))
        { Status = "角色眼开度参数无效，未读取或覆盖关键帧。"; return false; }
        frame.Tracking = state[1] != 0;
        frame.ManualOpening = state[2] != 0;
        frame.TrackingIntensity = Math.Clamp(tracking * 100f, 0f, 100f);
        frame.LeftOpening = Math.Clamp(left * 100f, 0f, 100f);
        frame.RightOpening = Math.Clamp(right * 100f, 0f, 100f);
        Status = objects != null ? "已读取 AAA 绑定角色的实时眼开度参数。" : "已读取 GPose 选中角色的实时眼开度参数。";
        return true;
    }

    public unsafe bool TryApply(NativeEyeKeyframe frame, NativeEyeKeyframe? previous = null)
    {
        if (!TryGetTarget(out nint manager, out nint actor)) return false;
        nint context = manager + 0x1B0;
        float intensity = Math.Clamp(frame.TrackingIntensity ?? (frame.Tracking ? 1f : 0f), 0, 100) / 100f;
        if (previous is null || previous.Tracking != frame.Tracking ||
            Math.Abs(previous.EffectiveTrackingIntensity - frame.EffectiveTrackingIntensity) >= NativeEyeKeyframe.LiveWriteTolerance)
            setTracking!(context, actor, frame.Tracking ? (byte)1 : (byte)0, intensity);
        if (previous is null || previous.ManualOpening != frame.ManualOpening)
            setManual!(context, actor, frame.ManualOpening ? (byte)1 : (byte)0);
        if (previous is null || frame.ManualOpening && (!previous.ManualOpening ||
            Math.Abs(previous.LeftOpening - frame.LeftOpening) >= NativeEyeKeyframe.LiveWriteTolerance))
            setOpening!(context, actor, 0, Math.Clamp(frame.LeftOpening, 0, 100) / 100f);
        if (previous is null || frame.ManualOpening && (!previous.ManualOpening ||
            Math.Abs(previous.RightOpening - frame.RightOpening) >= NativeEyeKeyframe.LiveWriteTolerance))
            setOpening!(context, actor, 1, Math.Clamp(frame.RightOpening, 0, 100) / 100f);
        Status = objects != null ? "已向 AAA 绑定角色写入原生眼开度参数。" : "已向 GPose 选中角色写入原生眼开度参数。";
        return true;
    }
}
