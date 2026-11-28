#nullable enable
// Speed detours adapted from Brio 0.8.0.12 ActionTimelineService (GPL-3.0; see LICENSES/Brio-0.8.0.12.txt).
// LocalTime access adapted from ActionTimelineEditor.DrawScrub. Only playback
// scalars are read/written; no pose arrays or bone transforms are touched.
using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using TimelineRecorder.Timeline;
using Brio.Resources;

namespace TimelineRecorder.Game;

public sealed partial class ActorAnimationDriver
{
    private sealed record NativePause(ActorBinding Binding,float Overall,float[] Slots);
    private sealed record SeekRequest(ActorBinding Binding,ActorAnimationKeyframe Frame,float Seconds,AnimationClipTiming Timing,int Attempts=0,bool Applied=false);
    private readonly Dictionary<nint,NativePause> nativePauses=new();
    private readonly Dictionary<(nint,uint,bool),SeekRequest> pendingSeeks=new();
    private unsafe delegate bool CalculateSpeedDelegate(TimelineContainer* container);
    private unsafe delegate void SlotSpeedDelegate(ActionTimelineSequencer* sequencer,uint slot,float speed);
    private Hook<CalculateSpeedDelegate>? calculateSpeedHook;
    private Hook<SlotSpeedDelegate>? slotSpeedHook;

    private unsafe void InitializePlaybackHooks(ISigScanner? scanner,IGameInteropProvider? interop)
    {
        if(scanner==null||interop==null)return;
        try
        {
            var address=scanner.ScanText("E8 ?? ?? ?? ?? 48 8D 8B ?? ?? ?? ?? 48 8B 01 FF 50 ?? 48 8D 8B ?? ?? ?? ?? 48 8B 01 FF 50 ?? F6 83");
            calculateSpeedHook=interop.HookFromAddress<CalculateSpeedDelegate>(address,CalculateSpeedDetour);
            slotSpeedHook=interop.HookFromAddress<SlotSpeedDelegate>(ActionTimelineSequencer.Addresses.SetSlotSpeed.Value,SlotSpeedDetour);
            calculateSpeedHook.Enable();slotSpeedHook.Enable();
        }
        catch(Exception ex)
        {
            calculateSpeedHook?.Dispose();slotSpeedHook?.Dispose();calculateSpeedHook=null;slotSpeedHook=null;
            log.Warning(ex,"Brio animation pause hooks unavailable; playback pause will be maintained on framework updates.");
        }
    }
    private unsafe bool CalculateSpeedDetour(TimelineContainer* container)
    {
        bool changed = calculateSpeedHook!.Original(container);
        if (container == null) return changed;
        nint address=(nint)container->OwnerObject;
        if (CurrentNativePause(address))
        {
            container->OverallSpeed = 0;
            return true;
        }
        if (CurrentOwnedState(address) is { HasSpeedOverride: true } owned)
        {
            container->OverallSpeed = owned.LastSpeed;
            return true;
        }
        return changed;
    }
    private unsafe void SlotSpeedDetour(ActionTimelineSequencer* sequencer,uint slot,float speed)
    {
        if(sequencer!=null&&slot<14)
        {
            nint address=(nint)sequencer->Parent;
            if(CurrentNativePause(address))speed=0;
            else if(CurrentOwnedState(address) is { } owned&&(owned.SpeedSlotMask&(1u<<(int)slot))!=0)speed=ResolveNativeSlotSpeed(speed,owned.LastSlotSpeeds[slot]);
        }
        slotSpeedHook!.Original(sequencer,slot,speed);
    }
    public static float ResolveNativeSlotSpeed(float requested,float desired)=>requested<=0?requested:desired;
    private bool CurrentNativePause(nint address)
    {
        if(!nativePauses.TryGetValue(address,out var paused))return false;
        return MatchesNativeOwner(paused.Binding,address);
    }
    private OwnedAnimationState? CurrentOwnedState(nint address)
    {
        if(!ownedStates.TryGetValue(address,out var owned)||owned.SuppressSpeedOverride)return null;
        return MatchesNativeOwner(owned.Identity,address)?owned:null;
    }

    private static unsafe bool MatchesNativeOwner(ActorBinding binding,nint address)
    {
        // The detour supplies a currently executing native owner. Framework
        // updates perform the full managed lifetime check; hot native callbacks
        // compare scalar identity fields without scanning the object table.
        if(address==0)return false;
        var owner=&((Character*)address)->GameObject;
        return owner->ObjectIndex==binding.ObjectIndex&&owner->EntityId==binding.EntityId&&owner->BaseId==binding.DataId;
    }

    public unsafe bool TryPause(ActorBinding binding)
    {
        if(ResolveActor(binding) is not { } actor)return false;
        var native=(Character*)actor.Address;
        if(!nativePauses.TryGetValue(actor.Address,out var previous)||!ActorResolver.SameLifetime(previous.Binding,actor))
        {
            var slots=new float[14];for(uint i=0;i<14;i++)slots[i]=native->Timeline.TimelineSequencer.GetSlotSpeed(i);
            nativePauses[actor.Address]=new(ActorResolver.Snapshot(actor),native->Timeline.OverallSpeed,slots);
        }
        HoldPause(native);return true;
    }
    private unsafe void HoldPause(Character* native)
    {
        // Do not replace ownership/restoration baselines with the temporary zero.
        native->Timeline.OverallSpeed=0;
        for(uint i=0;i<14;i++)native->Timeline.TimelineSequencer.SetSlotSpeed(i,0);
    }
    public bool TryResume(ActorBinding binding){CancelSeek(binding);return ResumeNativePause(binding);}
    private unsafe bool ResumeNativePause(ActorBinding binding)
    {
        if(ResolveActor(binding) is not { } actor)return false;
        if(!nativePauses.Remove(actor.Address,out var saved))return false;
        if(!ActorResolver.SameLifetime(saved.Binding,actor))return false;
        var native=(Character*)actor.Address;
        if(Math.Abs(native->Timeline.OverallSpeed)<.0001f)native->Timeline.OverallSpeed=saved.Overall;
        for(uint i=0;i<14;i++)if(Math.Abs(native->Timeline.TimelineSequencer.GetSlotSpeed(i))<.0001f)
        {
            if(slotSpeedHook!=null)slotSpeedHook.Original(&native->Timeline.TimelineSequencer,i,saved.Slots[i]);
            else native->Timeline.TimelineSequencer.SetSlotSpeed(i,saved.Slots[i]);
        }
        return true;
    }
    public unsafe bool TryPositionActiveMotion(ActorBinding binding, ActorAnimationKeyframe frame, float sourceSeconds)
    {
        if (!float.IsFinite(sourceSeconds) || sourceSeconds < 0 || frame.ActionTimelineId == 0 || frame.Slot >= 14 ||
            ResolveActor(binding) is not { } actor) return false;
        var native = (Character*)actor.Address;
        uint slot = FindActiveTimelineSlot(native, frame.ActionTimelineId, frame.Slot);
        if (ReadCurrentTimeline(native, slot) != frame.ActionTimelineId) return false;
        var timing = ReadClipTiming(native, frame.ActionTimelineId);
        return timing?.Motions is { Count: 1 } motions && !motions[0].TimeControlled &&
            TrySeekNativeActorMotion(native, motions[0], sourceSeconds, timing.Loop);
    }

    public unsafe bool TrySeek(ActorBinding binding,ActorAnimationKeyframe frame,float sourceSeconds)
    {
        if(!float.IsFinite(sourceSeconds)||sourceSeconds<0||frame.ActionTimelineId==0||frame.Slot>=14)return false;
        if(ResolveActor(binding) is not { } actor)return false;
        var native=(Character*)actor.Address;
        var timing=ReadClipTiming(native,frame.ActionTimelineId);
        if(timing?.Motions is not {Count:1} motions||motions[0].TimeControlled)
        {
            Status="此动画未能唯一解析到动作片段；可播放事件，暂不支持精确拖动定位。";
            return false;
        }
        return RequestSeek(binding,frame,sourceSeconds,timing);
    }
    private unsafe bool RequestSeek(ActorBinding binding,ActorAnimationKeyframe frame,float sourceSeconds,AnimationClipTiming timing)
    {
        if(ResolveActor(binding) is not { } actor)return false;
        var token=(actor.Address,frame.Slot,frame.Blend);
        bool same=pendingSeeks.TryGetValue(token,out var old)&&old.Frame.Id==frame.Id&&old.Frame.ActionTimelineId==frame.ActionTimelineId&&ActorResolver.SameLifetime(old.Binding,actor);
        if(!same)
        {
            if(!frame.Blend&&frame.Slot==0)CancelSeek(binding);else CancelSeekChannel(binding,frame.Slot,frame.Blend);
            ResumeNativePause(binding);DeferOtherSeeks(binding);
            var startup=new ActorAnimationKeyframe{Id=frame.Id,Time=frame.Time,Slot=frame.Slot,Blend=frame.Blend,Interrupt=true,ActionTimelineId=frame.ActionTimelineId,Speed=frame.Speed>0?frame.Speed:1};
            if(!ApplyAnimation(binding,startup,persistBase:false,restartOwnedEvent:true))return false;
        }
        // PlayTimeline binds C010/PAP asynchronously. Let it load before pausing;
        // freezing all slots immediately can prevent the requested clip loading.
        var request=new SeekRequest(ActorResolver.Snapshot(actor),frame,sourceSeconds,timing,same?old!.Attempts:-2,same&&old!.Applied);
        pendingSeeks[token]=request;
        Status=$"正在等待动画 {frame.ActionTimelineId} 的对应片段载入。";
        return true;
    }
    private unsafe void ClaimActiveSeekSlot(IGameObject actor, ActorAnimationKeyframe frame)
    {
        var native = (Character*)actor.Address;
        uint slot = FindActiveTimelineSlot(native, frame.ActionTimelineId, frame.Slot);
        if (ReadCurrentTimeline(native, slot) != frame.ActionTimelineId ||
            !ownedStates.TryGetValue(actor.Address, out var owned) ||
            !ActorResolver.SameLifetime(owned.Identity, actor))
            return;

        ClaimSlot(owned, slot, frame);
        if (!frame.Blend && frame.Slot == 0 && owned.OwnedBaseAction == frame.ActionTimelineId)
            owned.OwnedBaseSlot = (int)slot;
    }

    private static unsafe bool TryApplySeek(Character* native,SeekRequest request)
    {
        if(request.Timing.Motions is not {Count:1} motions||motions[0].TimeControlled)return false;
        return TrySeekNativeActorMotion(native,motions[0],request.Seconds,request.Timing.Loop);
    }
    public static unsafe bool TrySeekNativeActorMotion(Character* native,TmbMotionTiming motion,float seconds,bool loop)
    {
        var draw=native->GameObject.DrawObject;
        if(draw==null||draw->Object.GetObjectType()!=ObjectType.CharacterBase)return false;
        var skeleton=((CharacterBase*)draw)->Skeleton;
        if(skeleton==null||skeleton->PartialSkeletonCount<=0||skeleton->PartialSkeletonCount>128)return false;
        bool applied=false;
        for(int p=0;p<skeleton->PartialSkeletonCount;p++)
        {
            var partial=&skeleton->PartialSkeletons[p];
            // Original Brio DrawScrub's active controls. AnimationControllers
            // also contains eased-out clips: seeking those cannot update the pose.
            var active=partial->GetHavokAnimatedSkeleton(0);
            if(active==null||active->AnimationControls.Data==null||active->AnimationControls.Length is <1 or >4096)continue;
            foreach(var pointer in partial->AnimationControllers)
            {
                var control=MatchMotionControl(pointer.Value,motion.Name);if(control==null)continue;
                bool visible=false;
                for(int i=0;i<active->AnimationControls.Length;i++)if(active->AnimationControls[i].Value==control){visible=true;break;}
                if(visible&&TrySeekNativeControl(pointer.Value,motion,seconds,loop))applied=true;
            }
        }
        return applied;
    }
    // Extracted scalar operation shared with the native fixture test. It follows
    // Brio's LocalTime write, with PAP binding checks to isolate the requested motion.
    public static unsafe bool TrySeekNativeControl(FFXIVClientStructs.FFXIV.Client.Graphics.Animation.AnimationController* controller,TmbMotionTiming motion,float sourceSeconds,bool loop)
    {
        if(controller==null||!float.IsFinite(sourceSeconds)||sourceSeconds<0||motion.TimeControlled)return false;
        var control=MatchMotionControl(controller,motion.Name);if(control==null)return false;
        float duration=control->hkaAnimationControl.Binding.ptr->Animation.ptr->Duration;
        if(!float.IsFinite(duration)||duration<=0)return false;
        float start=Math.Clamp(control->CropStartAmountLocalTime,0,duration);
        float end=Math.Clamp(duration-control->CropEndAmountLocalTime,start,duration),span=end-start;
        if(!float.IsFinite(span)||span<=0)return false;
        float time=Math.Max(0,sourceSeconds-motion.Start);
        control->hkaAnimationControl.LocalTime=start+(loop?time%span:Math.Min(time,Math.Max(0,span-.0001f)));
        return true;
    }

    private static unsafe FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl* MatchMotionControl(FFXIVClientStructs.FFXIV.Client.Graphics.Animation.AnimationController* controller,string name)
    {
        if(controller==null)return null;
        var control=controller->HavokAnimationControl;var pap=controller->PapResourceHandle;
        if(control==null||pap==null||pap->HavokAnimationContainer==null||pap->AnimationsPtr==null||pap->AnimationCount>4096)return null;
        var binding=control->hkaAnimationControl.Binding.ptr;
        var bindings=pap->HavokAnimationContainer->Bindings;
        if(binding==null||binding->Animation.ptr==null||bindings.Data==null||bindings.Length<0||bindings.Length>4096)return null;
        bool matches=false;
        foreach(var info in pap->Animations)
        {
            if(info.HavokIndex>=bindings.Length)continue;
            if(bindings[info.HavokIndex].ptr==binding&&info.NameString==name){matches=true;break;}
        }
        if(!matches)return null;

        return control;
    }
    public unsafe bool TryReadNativeMotion(ActorBinding binding,ushort id,out NativeMotionClock clock)
    {
        clock=default;if(ResolveActor(binding) is not { } actor)return false;
        var native=(Character*)actor.Address;
        var timing=ReadClipTiming(native,id);
        if(timing?.Motions is not {Count:1} motions||motions[0].TimeControlled)return false;
        var draw=native->GameObject.DrawObject;if(draw==null||draw->Object.GetObjectType()!=ObjectType.CharacterBase)return false;
        var skeleton=((CharacterBase*)draw)->Skeleton;if(skeleton==null||skeleton->PartialSkeletonCount is <1 or >128)return false;
        for(int p=0;p<skeleton->PartialSkeletonCount;p++)
            foreach(var pointer in skeleton->PartialSkeletons[p].AnimationControllers)
            {
                var control=MatchMotionControl(pointer.Value,motions[0].Name);if(control==null)continue;
                var active=skeleton->PartialSkeletons[p].GetHavokAnimatedSkeleton(0);
                if(active==null||active->AnimationControls.Data==null||active->AnimationControls.Length is <1 or >4096)continue;
                bool visible=false;for(int c=0;c<active->AnimationControls.Length;c++)if(active->AnimationControls[c].Value==control){visible=true;break;}
                if(!visible)continue;
                float duration=control->hkaAnimationControl.Binding.ptr->Animation.ptr->Duration-control->CropStartAmountLocalTime-control->CropEndAmountLocalTime;
                if(float.IsFinite(duration)&&duration>0&&float.IsFinite(control->PlaybackSpeed)&&control->PlaybackSpeed>0)
                {clock=new(motions[0].Start+duration,control->PlaybackSpeed);return true;}
            }
        return false;
    }

    private void CancelSeekChannel(ActorBinding binding,uint slot,bool blend)
    {foreach(var key in pendingSeeks.Where(p=>ManualSame(p.Value.Binding,binding)&&p.Key.Item2==slot&&p.Key.Item3==blend).Select(p=>p.Key).ToArray())pendingSeeks.Remove(key);}
    private void DeferOtherSeeks(ActorBinding binding)
    {foreach(var key in pendingSeeks.Where(p=>ManualSame(p.Value.Binding,binding)).Select(p=>p.Key).ToArray())pendingSeeks[key]=pendingSeeks[key] with{Applied=false,Attempts=-2};}
    public void CancelSeek(ActorBinding binding)
    {foreach(var key in pendingSeeks.Where(p=>ManualSame(p.Value.Binding,binding)).Select(p=>p.Key).ToArray())pendingSeeks.Remove(key);}
    private static bool ManualSame(ActorBinding a,ActorBinding b)=>a.GameObjectId==b.GameObjectId&&a.EntityId==b.EntityId&&a.ObjectIndex==b.ObjectIndex&&a.DataId==b.DataId;
    public unsafe void UpdatePlaybackControls()
    {
        foreach (var (address, owned) in ownedStates)
        {
            if (owned.PendingEvents is not { Count: > 0 }) continue;
            var actor = ResolveActor(owned.Identity);
            if (actor == null || actor.Address != address || !ActorResolver.SameLifetime(owned.Identity, actor))
                owned.PendingEvents.Clear();
            else
                ObservePendingAnimations((Character*)address, owned, advancing: true);
        }
        foreach(var item in nativePauses.ToArray())
        {
            var actor=ResolveActor(item.Value.Binding);
            if(actor==null||actor.Address!=item.Key||!ActorResolver.SameLifetime(item.Value.Binding,actor)){nativePauses.Remove(item.Key);continue;}
            HoldPause((Character*)actor.Address);
        }
        foreach(var group in pendingSeeks.ToArray().GroupBy(p=>p.Key.Item1))
        {
            bool ready=true;ActorBinding? binding=null;
            foreach(var item in group)
            {
                var actor=ResolveActor(item.Value.Binding);
                if(actor==null||actor.Address!=item.Key.Item1||!ActorResolver.SameLifetime(item.Value.Binding,actor)){pendingSeeks.Remove(item.Key);ready=false;continue;}
                binding=item.Value.Binding;
                ClaimActiveSeekSlot(actor, item.Value.Frame);
                if(item.Value.Attempts<0){pendingSeeks[item.Key]=item.Value with{Attempts=item.Value.Attempts+1};ready=false;continue;}
                if(TryApplySeek((Character*)actor.Address,item.Value))continue;
                ready=false;
                if(!item.Value.Applied&&item.Value.Attempts<120)pendingSeeks[item.Key]=item.Value with{Attempts=item.Value.Attempts+1};
                else
                {
                    pendingSeeks.Remove(item.Key);
                    Status="对应动画片段未载入，已退出拖动预览；没有冻结其他片段。";
                }
            }
            if(ready&&binding!=null)
            {
                TryPause(binding);
                foreach(var item in group)if(pendingSeeks.ContainsKey(item.Key))pendingSeeks[item.Key]=item.Value with{Applied=true};
                var last=group.Last().Value;Status=$"已定位动画 {last.Frame.ActionTimelineId}：{last.Seconds:0.000}s";
            }
        }
    }
    public void Dispose()
    {
        ResetAll();calculateSpeedHook?.Dispose();slotSpeedHook?.Dispose();
    }
}
