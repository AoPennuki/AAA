// Original Brio SGLService native calls; AAA host has no mediator dependency.
using System;
using TimelineRecorder.Game;
using System.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using CSLayoutTransform=FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform;
namespace Brio.Game.Core;
public unsafe sealed class SGLService
{
    private readonly delegate* unmanaged<short,uint,CSLayoutTransform*,byte*,byte*,byte,uint,int,nint,nint,SharedGroupLayoutInstance*> create;
    private readonly delegate* unmanaged<SharedGroupLayoutInstance**,nint,void> destroy;
    private readonly delegate* unmanaged<SharedGroupLayoutInstance*,byte,void> stains;
    public SGLService(ISigScanner scanner)
    {
        create=(delegate* unmanaged<short,uint,CSLayoutTransform*,byte*,byte*,byte,uint,int,nint,nint,SharedGroupLayoutInstance*>)NativeSignature.Resolve(scanner, "E8 ?? ?? ?? ?? 48 89 04 ?? C6 44", "家具创建");
        destroy=(delegate* unmanaged<SharedGroupLayoutInstance**,nint,void>)NativeSignature.Resolve(scanner, "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 8B 19 48 8B F9 48 8B F2", "家具移除");
        stains=(delegate* unmanaged<SharedGroupLayoutInstance*,byte,void>)NativeSignature.Resolve(scanner, "E8 ?? ?? ?? ?? 48 8B 8F ?? ?? ?? ?? 0F B6 47", "家具染色");
    }
    public SharedGroupLayoutInstance* CreateSGL(string path,CSLayoutTransform transform){var bytes=Encoding.UTF8.GetBytes(path+"\0");fixed(byte* p=bytes)return create(-1,0,&transform,p,null,1,0,0xC,0,0);}
    public void DestroySGL(SharedGroupLayoutInstance* instance){if(instance!=null)destroy(&instance,0);}
    public void SetupStains(SharedGroupLayoutInstance* instance,byte stain=0){if(instance!=null)stains(instance,stain);}
}
