// Brio Game/Core/VFXService create/play/pause/speed routines, adapted to the
// AAA host. Removal observation from VFXEditor ResourceLoader.Vfx / VfxSpawn.
// No global AVFX buffer mutation and no unverified actor-pause delegates.
#nullable enable
using System;
using TimelineRecorder.Game;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
using Brio.Game.VFX.Intertop;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using NativeGameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Brio.Game.Core;
public unsafe sealed class VFXService:IDisposable
{
    private delegate* unmanaged<byte*,NativeGameObject*,NativeGameObject*,float,byte,ushort,byte,VfxData*> createActor;
    private delegate* unmanaged<VfxResourceInstance*,void> pause;
    private delegate* unmanaged<VfxResourceInstance*,float,void> speed;
    private delegate* unmanaged<VfxResourceInstance*,byte> isResourceActive;
    private delegate* unmanaged<VfxObject*,byte> isStaticActive;
    private delegate nint ActorRemoveDelegate(nint address,uint flags);
    private delegate nint SceneDtorDelegate(nint address,uint flags);
    private delegate VfxData* ActorCreateDelegate(byte* path, NativeGameObject* caster, NativeGameObject* target,
        float duration, byte first, ushort second, byte third);
    private Hook<ActorCreateDelegate>? actorCreate;
    private Hook<ActorRemoveDelegate>? actorRemove;
    private readonly NativeActorVfxCapture capture;
    internal NativeMirrorAnimationVfx MirrorAnimationVfx { get; } = new();
    [ThreadStatic] private static bool aaaCreation;
    private readonly ISigScanner scanner;
    private readonly Dictionary<nint,Hook<SceneDtorDelegate>> sceneDtors=new();
    private readonly IGameInteropProvider interop;
    private readonly Dictionary<string,int> pathReferences=new(StringComparer.Ordinal);
    public event Action<nint>? NativeRemoved;
    public VFXService(ISigScanner scanner,IGameInteropProvider interop)
        : this(scanner, interop, null) { }

    internal VFXService(ISigScanner scanner, IGameInteropProvider interop, IPluginLog? log)
    {
        this.interop = interop;
        this.scanner = scanner;
        capture = new(count => log?.Warning("AAA actor VFX capture missed {Count} starts during a burst.", count));
    }

    internal void InitializeEffects()
    {
        if (actorRemove != null) return;
        createActor=(delegate* unmanaged<byte*,NativeGameObject*,NativeGameObject*,float,byte,ushort,byte,VfxData*>)NativeSignature.Resolve(scanner, "E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 74 ?? 0F B6 57 ?? 48 8B C8 C0 EA", "角色特效创建");
        pause=(delegate* unmanaged<VfxResourceInstance*,void>)NativeSignature.Resolve(scanner, "E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 0F 2E C7 7A ?? 74 ?? 0F 28 CF 48 8B CB E8", "特效暂停");
        speed=(delegate* unmanaged<VfxResourceInstance*,float,void>)NativeSignature.Resolve(scanner, "48 89 5C 24 08 57 48 83 EC 30 48 8B 59 60", "特效速度");
        isResourceActive=(delegate* unmanaged<VfxResourceInstance*,byte>)NativeSignature.Resolve(scanner, "48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 59 60", "特效资源状态");
        isStaticActive=(delegate* unmanaged<VfxObject*,byte>)NativeSignature.Resolve(scanner, "E8 ?? ?? ?? ?? 84 C0 75 ?? 48 8B 4B 28 48 8B 01 FF 50 68 48 8B C8 0F 57 C9 E8", "静态特效状态");
        nint relative=NativeSignature.Resolve(scanner, "0F 11 48 10 48 8D 05", "特效生命周期")+7;
        nint table=relative+4+Marshal.ReadInt32(relative),remove=Marshal.ReadIntPtr(table);
        actorRemove=interop.HookFromAddress<ActorRemoveDelegate>(remove,(address,flags)=>
        {
            capture.Destroyed(address);
            MirrorAnimationVfx.Removed(address);
            NativeRemoved?.Invoke(address);
            return actorRemove!.Original(address,flags);
        });
        try { actorRemove.Enable(); }
        catch { actorRemove.Dispose(); actorRemove = null; throw; }
    }

    internal NativeActorVfxCapture.Watch ObserveActor(nint actor)
    {
        InitializeActorObservation();
        return capture.Observe(actor);
    }

    internal void InitializeActorObservation()
    {
        InitializeEffects();
        if (actorCreate == null)
        {
            var address = NativeSignature.Resolve(scanner,
                "40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8",
                "原生角色特效读取");
            if (address != (nint)createActor) throw new InvalidOperationException("角色特效入口与调用点不匹配。");
            actorCreate = interop.HookFromAddress<ActorCreateDelegate>(address, ObserveActorCreation);
            try { actorCreate.Enable(); }
            catch { actorCreate.Dispose(); actorCreate = null; throw; }
        }
    }

    // EasyEyes ResourceLoader uses the original actor-create call, then records its asset path.
    // Observe shared casters and recipients of impact effects. AAA playback is excluded.
    private VfxData* ObserveActorCreation(byte* path, NativeGameObject* caster, NativeGameObject* target,
        float duration, byte first, ushort second, byte third)
    {
        string? observedPath = null;
        bool fromMirrorAnimation = !aaaCreation && MirrorAnimationVfx.Observes((nint)caster, (nint)target);
        if (path != null && !aaaCreation && (fromMirrorAnimation || capture.HasParticipant((nint)caster, (nint)target)))
        {
            int length = 0;
            while (length < 240 && path[length] != 0) length++;
            if (length is > 0 and < 240)
                observedPath = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(path, length));
        }
        var created = actorCreate!.Original(path, caster, target, duration, first, second, third);
        if (created != null && observedPath != null && TimelineRecorder.Mirror.Aaa.AaaMirrorPayloads.IsVfxResource(observedPath))
        {
            if (fromMirrorAnimation) MirrorAnimationVfx.Created((nint)created, (nint)caster, (nint)target, observedPath);
            else capture.Created((nint)created, (nint)caster, (nint)target, observedPath);
        }
        return created;
    }
    public void ObserveSceneDestructor(nint instance)
    {
        if(instance==0)return;
        nint fn=(*(nint**)instance)[0];if(sceneDtors.ContainsKey(fn))return;
        Hook<SceneDtorDelegate>? hook=null;
        hook=interop.HookFromAddress<SceneDtorDelegate>(fn,(address,flags)=>{NativeRemoved?.Invoke(address);return hook!.Original(address,flags);});
        sceneDtors[fn]=hook;hook.Enable();
    }
    public VfxData* CreateActorVFX(string path,NativeGameObject* caster,NativeGameObject* target=null)
    {
        if(caster==null||string.IsNullOrWhiteSpace(path))return null;
        var bytes=Encoding.UTF8.GetBytes(path+"\0");
        bool previouslyCreating = aaaCreation;
        aaaCreation = true;
        try { fixed(byte* p=bytes)return createActor(p,caster,target==null?caster:target,-1,0,0,0); }
        finally { aaaCreation = previouslyCreating; }
    }
    public void AddHandledVFX(string path){lock(pathReferences)pathReferences[path]=pathReferences.GetValueOrDefault(path)+1;}
    public void RemoveHandledVFX(string path){lock(pathReferences){int n=pathReferences.GetValueOrDefault(path);if(n<=1)pathReferences.Remove(path);else pathReferences[path]=n-1;}}
    public int ReferenceCount(string path){lock(pathReferences)return pathReferences.GetValueOrDefault(path);}
    public void SetVFXSpeed(VfxResourceInstance* resource,float value){if(resource!=null)speed(resource,value);}
    public void PauseVFX(VfxResourceInstance* resource){if(resource!=null)pause(resource);}
    public void PlayStaticVFX(VfxObject* instance){if(instance!=null)instance->Update(0,-1);}
    public bool IsActiveStatic(VfxObject* instance) => instance != null && isStaticActive(instance) != 0;
    public bool IsActiveResource(VfxResourceInstance* resource) => resource != null && isResourceActive(resource) != 0;
    public void DestroyVFX(VfxData* instance){if(instance!=null)instance->Vtable->Dtor(instance,1);}
    public void Dispose(){actorCreate?.Dispose();actorRemove?.Dispose();foreach(var hook in sceneDtors.Values)hook.Dispose();sceneDtors.Clear();}
}
