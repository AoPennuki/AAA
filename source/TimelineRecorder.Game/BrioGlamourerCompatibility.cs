// Extracted lock/revert flow: Brio 0.8.0.12 IPC/GlamourerService.cs and
// ActorAppearanceService.SetCharacterAppearance (GPL-3.0).
// Wire signatures: official Glamourer.Api at ea569211 (MIT), State.cs/PluginState.cs.
using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;
public sealed class BrioGlamourerCompatibility
{
    private const uint LockCode=0x6D617265; // Original Brio compatibility key.
    private const int Success=0,NothingDone=1,ActorNotFound=2,ActorNotHuman=3,InvalidKey=6;
    private const ulong RevertFlags=0x02|0x04; // Original API RevertDefault.
    private readonly ICallGateSubscriber<(int,int)> version;
    private readonly ICallGateSubscriber<int,uint,(int,string?)> state;
    private readonly ICallGateSubscriber<int,uint,ulong,int> revert;
    private readonly IPluginLog log;
    public string Status {get;private set;}="";
    public BrioGlamourerCompatibility(IDalamudPluginInterface plugin,IPluginLog log)
    {
        this.log=log;
        version=plugin.GetIpcSubscriber<(int,int)>("Glamourer.ApiVersion.V2");
        state=plugin.GetIpcSubscriber<int,uint,(int,string?)>("Glamourer.GetStateBase64");
        revert=plugin.GetIpcSubscriber<int,uint,ulong,int>("Glamourer.RevertState");
    }
    private bool Available()
    {
        if(!version.HasFunction||!state.HasFunction||!revert.HasFunction)return false;
        var (major,minor)=version.InvokeFunc();
        return major==1&&minor>=4; // Brio's original supported API boundary.
    }
    public bool BeforeWrite(ActorBinding actor,bool customizationChanged,bool equipmentChanged,out bool revertAfterRedraw)
    {
        revertAfterRedraw=false;Status="";
        if(!customizationChanged&&!equipmentChanged)return true;
        try
        {
            if(!Available())return true;
            // GetStateBase64 has the same error-code contract as original GetState;
            // the opaque data is unused here, so no JSON implementation is copied.
            var (code,_)=state.InvokeFunc(actor.ObjectIndex,0);
            if(code==InvalidKey)
            {
                int unlocked=revert.InvokeFunc(actor.ObjectIndex,LockCode,RevertFlags);
                if(unlocked is not (Success or NothingDone))
                {Status=$"Glamourer 未释放当前角色的外观锁（{unlocked}）。";return false;}
            }
            revertAfterRedraw=customizationChanged;
            return true;
        }
        catch(Exception error){Status="Glamourer 外观锁接口失败："+error.Message;log.Warning(error,"Brio Glamourer pre-write failed for actor {Index}",actor.ObjectIndex);return false;}
    }
    public bool AfterRedraw(ActorBinding actor,out int waitTicks)
    {
        waitTicks=0;Status="";
        try
        {
            if(!Available())return true;
            int code=revert.InvokeFunc(actor.ObjectIndex,0,RevertFlags);
            if(code==InvalidKey)
            {
                // Brio RevertCharacter -> UnlockAndRevertCharacter.
                code=revert.InvokeFunc(actor.ObjectIndex,LockCode,RevertFlags);
            }
            else if(code==Success)waitTicks=5;
            if(code is Success or NothingDone or ActorNotFound or ActorNotHuman)return true;
            Status=$"Glamourer 未完成当前角色的外观释放（{code}）。";return false;
        }
        catch(Exception error){Status="Glamourer 重绘后接口失败："+error.Message;log.Warning(error,"Brio Glamourer post-redraw failed for actor {Index}",actor.ObjectIndex);return false;}
    }
}
