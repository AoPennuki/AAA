// Brio 0.8.0.12 ActorAppearanceService.EnforceKindRestrictionsDetour:
// ApplyNPCHack.Always returns 0. Enabled lazily on an explicit nonzero model
// request and released with the driver. Other appearance/tint/wetness hooks
// are not imported here.
using System;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
namespace TimelineRecorder.Game;
public sealed unsafe partial class BrioActorAppearanceDriver
{
    private readonly ISigScanner? modelScanner;
    private readonly IGameInteropProvider? modelInterop;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte EnforceKindRestrictionsDelegate(nint a1,nint a2);
    private Hook<EnforceKindRestrictionsDelegate>? npcKindHook;
    private bool EnsureNpcModelSupport()
    {
        if(npcKindHook!=null)return true;
        if(modelScanner==null||modelInterop==null){Status="非人形模型入口未连接，已保留当前模型。";return false;}
        try
        {
            nint address=modelScanner.ScanText("E8 ?? ?? ?? ?? 41 B0 ?? 48 8B D6 48 8B");
            if(address==0)throw new InvalidOperationException("Brio model-kind restriction signature missing.");
            npcKindHook=modelInterop.HookFromAddress<EnforceKindRestrictionsDelegate>(address,EnforceKindRestrictionsDetour);
            npcKindHook.Enable();return true;
        }
        catch(Exception error){npcKindHook?.Dispose();npcKindHook=null;Status="非人形模型入口不可用，未写入模型："+error.Message;log.Warning(error,"Brio model-kind hook failed");return false;}
    }
    private byte EnforceKindRestrictionsDetour(nint a1,nint a2)=>0;
}
