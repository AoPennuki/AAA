// Brio Game/Core/VFXService create/play/pause/speed routines, adapted to the
// AAA host. Removal observation from VFXEditor ResourceLoader.Vfx / VfxSpawn.
// No global AVFX buffer mutation and no unverified actor-pause delegates.
#nullable enable
using System;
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
    private readonly delegate* unmanaged<byte*,NativeGameObject*,NativeGameObject*,float,byte,ushort,byte,VfxData*> createActor;
    private readonly delegate* unmanaged<VfxResourceInstance*,void> pause;
    private readonly delegate* unmanaged<VfxResourceInstance*,float,void> speed;
    private readonly delegate* unmanaged<VfxResourceInstance*,byte> isResourceActive;
    private readonly delegate* unmanaged<VfxObject*,byte> isStaticActive;
    private delegate nint ActorRemoveDelegate(nint address,uint flags);
    private delegate nint SceneDtorDelegate(nint address,uint flags);
    private readonly Hook<ActorRemoveDelegate> actorRemove;
    private readonly Dictionary<nint,Hook<SceneDtorDelegate>> sceneDtors=new();
    private readonly IGameInteropProvider interop;
    private readonly Dictionary<string,int> pathReferences=new(StringComparer.Ordinal);
    public event Action<nint>? NativeRemoved;
    public VFXService(ISigScanner scanner,IGameInteropProvider interop)
    {
        this.interop=interop;
        createActor=(delegate* unmanaged<byte*,NativeGameObject*,NativeGameObject*,float,byte,ushort,byte,VfxData*>)scanner.ScanText("E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 74 ?? 0F B6 57 ?? 48 8B C8 C0 EA");
        pause=(delegate* unmanaged<VfxResourceInstance*,void>)scanner.ScanText("E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 0F 2E C7 7A ?? 74 ?? 0F 28 CF 48 8B CB E8");
        speed=(delegate* unmanaged<VfxResourceInstance*,float,void>)scanner.ScanText("48 89 5C 24 08 57 48 83 EC 30 48 8B 59 60");
        isResourceActive=(delegate* unmanaged<VfxResourceInstance*,byte>)scanner.ScanText("48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 59 60");
        isStaticActive=(delegate* unmanaged<VfxObject*,byte>)scanner.ScanText("E8 ?? ?? ?? ?? 84 C0 75 ?? 48 8B 4B 28 48 8B 01 FF 50 68 48 8B C8 0F 57 C9 E8");
        nint relative=scanner.ScanText("0F 11 48 10 48 8D 05")+7;
        nint table=relative+4+Marshal.ReadInt32(relative),remove=Marshal.ReadIntPtr(table);
        actorRemove=interop.HookFromAddress<ActorRemoveDelegate>(remove,(address,flags)=>
        {NativeRemoved?.Invoke(address);return actorRemove!.Original(address,flags);});
        actorRemove.Enable();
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
        var bytes=Encoding.UTF8.GetBytes(path+"\0");fixed(byte* p=bytes)return createActor(p,caster,target==null?caster:target,-1,0,0,0);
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
    public void Dispose(){actorRemove.Dispose();foreach(var hook in sceneDtors.Values)hook.Dispose();sceneDtors.Clear();}
}
