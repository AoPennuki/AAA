using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Brio.Resources;
using Brio.Resources.Sheets;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed partial class ActorAnimationDriver : IActorAnimationDriver, IDisposable
{
    private sealed record PendingAnimation(ActorAnimationKeyframe Frame, float Speed, int UpdatesRemaining = 8);

	private sealed class OwnedAnimationState
	{
		public ActorBinding Identity;

		public float OriginalSpeed;

		public float LastSpeed;

		public readonly float[] SlotSpeeds = new float[14];

		public readonly float[] LastSlotSpeeds = new float[14];

		public readonly ushort[] LastTimelines = new ushort[14];
        public readonly (uint Slot, bool Blend)[] LastTimelineLanes = new (uint, bool)[14];
        public Dictionary<(uint Slot, bool Blend), PendingAnimation> PendingEvents;

		public readonly ushort[] OriginalTimelines = new ushort[14];

		public uint ChangedSlots;
        public uint SpeedSlotMask;
        public bool HasSpeedOverride;
        public bool SuppressSpeedOverride;
        public int OwnedBaseSlot=-1;
        public ushort OwnedBaseAction;

		public bool HasBaseOverride;

		public bool HasLipsOverride;

		public ushort BaseOverride;
		public ushort LastBaseOverride;
		public ushort LastLipsOverride;


		public ushort LipsOverride;
	}

	private readonly ITargetManager targetManager;

	private readonly IObjectTable objectTable;

	private readonly IPluginLog log;

	private readonly Dictionary<nint, OwnedAnimationState> ownedStates = new Dictionary<nint, OwnedAnimationState>();

	public string Status { get; private set; } = "尚未读取角色动画。";

	public ActorAnimationDriver(ITargetManager targetManager, IObjectTable objectTable, IPluginLog log, ISigScanner? scanner = null, IGameInteropProvider? interop = null)
	{
		this.targetManager = targetManager;
		this.objectTable = objectTable;
		this.log = log;
        InitializePlaybackHooks(scanner, interop);
	}

    public unsafe TimelineStance? ReadTimelineStance(ActorBinding binding)
    {
        if (NativeRoomObjectIdentity.ResolveSlot(objectTable, binding) is not { } actor) return null;
        var timeline = &((Character*)actor.Address)->Timeline;
        return new(timeline->ModelState, timeline->IsWeaponDrawn);
    }

    public unsafe bool TryApplyTimelineStance(ActorBinding binding, TimelineStance stance)
    {
        if (NativeRoomObjectIdentity.ResolveSlot(objectTable, binding) is not { } actor) return false;
        var timeline = &((Character*)actor.Address)->Timeline;
        timeline->ModelState = stance.ModelState;
        timeline->IsWeaponDrawn = stance.WeaponDrawn;
        return true;
    }

	public bool TryRead(ActorBinding binding, out ActorAnimationKeyframe frame)
	{
		if (!TryReadAll(binding, out IReadOnlyList<ActorAnimationKeyframe> frames))
		{
			frame = new ActorAnimationKeyframe();
			return false;
		}
		frame = ((frames.Count > 0) ? frames[0] : new ActorAnimationKeyframe());
		return true;
	}

	public bool TryReadAll(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames) =>
		TryReadAll(binding, out frames, readBeforePause: false);

	public bool TryReadForModelRedraw(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames) =>
		TryReadAll(binding, out frames, readBeforePause: true);

	private unsafe bool TryReadAll(ActorBinding binding, out IReadOnlyList<ActorAnimationKeyframe> frames, bool readBeforePause)
	{
		frames = Array.Empty<ActorAnimationKeyframe>();
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "动画读取目标角色当前不可用。";
			return false;
		}
		try
		{
			Character* address = (Character*)gameObject.Address;
			var pause = readBeforePause && nativePauses.TryGetValue(gameObject.Address, out var saved) &&
                ActorResolver.SameLifetime(saved.Binding, gameObject) ? saved : null;
			float speed = pause?.Overall ?? address->Timeline.OverallSpeed;
			if (!float.IsFinite(speed) || speed < 0f) speed = 1f;
			List<ActorAnimationKeyframe> list = new List<ActorAnimationKeyframe>();
			foreach (uint item in ActorAnimationSlots.All)
			{
				ushort actionTimelineId = ReadObservedTimeline(address, item);
				list.Add(new ActorAnimationKeyframe
				{
					Slot = item,
					ActionTimelineId = actionTimelineId,
					Speed = Math.Max(0, speed * (pause?.Slots[item] ?? address->Timeline.TimelineSequencer.GetSlotSpeed(item))),
					// Only authored Blend events opt into the Brio playback path.
					Blend = false,
					Interrupt = true
				});
			}
			frames = list;
			Status = $"读取动画分区：{list.Count} slots ({gameObject.Name})";
			return true;
		}
		catch (Exception ex)
		{
			Status = "读取角色动画失败：" + ex.GetType().Name;
			log.Warning(ex, "读取角色 ActionTimeline 失败。");
			return false;
		}
	}
	public static unsafe ushort ReadCurrentTimeline(Character* actor,uint slot)
		=> actor==null||slot>=14 ? (ushort)0 : actor->Timeline.TimelineSequencer.TimelineIds[(int)slot];

    internal static unsafe ushort ReadObservedTimeline(Character* actor, uint slot)
    {
        ushort id = ReadCurrentTimeline(actor, slot);
        if (actor == null || slot > ActorAnimationSlots.MaxSlot) return id;
        if (actor->GameObject.ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.BattleNpc &&
            actor->GameObject.DrawObject != null && actor->GameObject.DrawObject->LoadState == 3)
        {
            if (GameDataProvider.Instance is { } data)
            {
                var scheduler = actor->Timeline.TimelineSequencer.GetSchedulerTimeline(slot);
                if (scheduler != null && scheduler->OwningGameObjectIndex == actor->GameObject.ObjectIndex &&
                    ReadAnimationKey(scheduler->ActionTimelineKey) is { } key &&
                    data.AnimationTimingIndex.FindObservedTimeline(slot, key, actor->ModelContainer.ModelCharaId, id) is > 0 and var observed)
                    return observed;
            }
            if (id == 0 && slot == 0 && ActionTimelineSequencer.MemberFunctionPointers.GetSlotTimeline != null)
                id = actor->Timeline.TimelineSequencer.GetSlotTimeline(slot);
        }
        if (id != 0) return id;
        return slot switch
        {
            0 => actor->Timeline.BaseOverride,
            ActorAnimationSlots.LipsSlot => actor->Timeline.LipsOverride,
            _ => 0
        };
    }

    private static unsafe string? ReadAnimationKey(byte* key)
    {
        if (key == null) return null;
        for (int index = 0; index < 192; index++)
        {
            byte value = key[index];
            if (value == 0) return index == 0 ? null : Encoding.ASCII.GetString(key, index);
            if (value is < 33 or > 126) return null;
        }
        return null;
    }

	public unsafe bool TryApply(ActorBinding binding, ActorAnimationKeyframe frame)
	{
		if(!frame.Blend&&frame.Slot==0)CancelSeek(binding);
        else CancelSeekChannel(binding,frame.Slot,frame.Blend);
        if (frame.Slot != 7 || frame.Blend || frame.ActionTimelineId != 0)
        {
            ResumeNativePause(binding);
            DeferOtherSeeks(binding);
        }
        return ApplyAnimation(binding,frame);
	}
    public bool TryApplyOnce(ActorBinding binding,ActorAnimationKeyframe frame)
    {
        if(!frame.Blend&&frame.Slot==0)CancelSeek(binding);else CancelSeekChannel(binding,frame.Slot,frame.Blend);
        ResumeNativePause(binding);DeferOtherSeeks(binding);
        return ApplyAnimation(binding,frame,persistBase:false,restartOwnedEvent:true);
    }
    private static unsafe AnimationClipTiming? ReadClipTiming(Character* native,ushort id)
    {
        var data=GameDataProvider.Instance;if(data==null)return null;
        ushort human=101;var draw=native->GameObject.DrawObject;
        // Reuse the original Ana/Brio data-path read, rather than assuming c0101
        // for every player when resolving a race-specific PAP fallback.
        if(native->ModelContainer.ModelCharaId==0&&draw!=null&&draw->Object.GetObjectType()==FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
        {
            var model=(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw;
            if(model->GetModelType()==FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human)
            {
                ushort code=((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)model)->RaceSexId;
                if(code>0)human=code;
            }
        }
        return data.AnimationTimingIndex.Get(id,native->ModelContainer.ModelCharaId,human);
    }
    public unsafe bool TryGetClipTiming(ActorBinding binding,ushort id,out AnimationClipTiming? timing)
    {
        timing=null;if(ResolveActor(binding) is not { } actor)return false;
        timing=ReadClipTiming((Character*)actor.Address,id);
        return timing!=null;
    }
	public unsafe bool TryReadPlaybackSample(ActorBinding binding,uint slot,out AnimationPlaybackSample sample)
	{
		sample=default;if(slot>=14||ResolveActor(binding) is not { } actor)return false;
        return TryReadPlaybackSample((Character*)actor.Address, slot, out sample);
    }

    internal unsafe IReadOnlyList<ActorAnimationPhase> ReadMirrorPhases(ActorBinding binding,
        IReadOnlyList<ActorAnimationKeyframe> clips)
    {
        if (ResolveActor(binding) is not { } actor) return [];
        var native = (Character*)actor.Address;
        var phases = new List<ActorAnimationPhase>();
        foreach (var clip in clips)
            if (clip.ActionTimelineId != 0 && TryReadPlaybackSample(native, clip.Slot, out var sample) &&
                sample.HasScheduler && sample.TimelineId == clip.ActionTimelineId && sample.Timestamp >= 0)
                phases.Add(new(clip.Slot, clip.ActionTimelineId, sample.Timestamp, clip.Blend));
        return phases;
    }

    private static unsafe bool TryReadPlaybackSample(Character* native, uint slot, out AnimationPlaybackSample sample)
    {
        sample = default;
        var scheduler = native->Timeline.TimelineSequencer.GetSchedulerTimeline(slot);
        float time = scheduler == null ? 0 : scheduler->CurrentTimestamp;
        float speed = native->Timeline.OverallSpeed * native->Timeline.TimelineSequencer.GetSlotSpeed(slot);
        if (!float.IsFinite(time) || !float.IsFinite(speed)) return false;
        sample = new(ReadObservedTimeline(native, slot), time, scheduler != null, Math.Max(0, speed), slot);
        return true;
    }

    public unsafe bool TryReadTimelineSample(ActorBinding binding,ushort id,uint requestedSlot,out AnimationPlaybackSample sample)
    {
        sample=default;if(requestedSlot>=14||ResolveActor(binding) is not { } actor)return false;
        var native=(Character*)actor.Address;uint slot=FindActiveTimelineSlot(native,id,requestedSlot);
        var scheduler=native->Timeline.TimelineSequencer.GetSchedulerTimeline(slot);
        float time=scheduler==null?0:scheduler->CurrentTimestamp;
        float speed=native->Timeline.OverallSpeed*native->Timeline.TimelineSequencer.GetSlotSpeed(slot);
        if(!float.IsFinite(time)||!float.IsFinite(speed))return false;
        sample=new(ReadCurrentTimeline(native,slot),time,scheduler!=null,Math.Max(0,speed),slot);return true;
    }

	private unsafe bool ApplyAnimation(ActorBinding binding,ActorAnimationKeyframe frame,bool persistBase=true,bool restartOwnedEvent=false)
	{
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "动画播放目标角色当前不可用。";
			return false;
		}
		try
		{
			Character* address = (Character*)gameObject.Address;
			float speed = NormalizeSpeed(frame.Speed);
			OwnedAnimationState ownedAnimationState = CaptureState(gameObject, address);
			uint num = Math.Clamp(frame.Slot, 0u, 13u);
            ObservePendingAnimations(address, ownedAnimationState, advancing: false);
            ownedAnimationState.PendingEvents?.Remove((num, frame.Blend));
            if (!frame.Blend && restartOwnedEvent && frame.ActionTimelineId == 0 && num != 7)
            {
                if (num == 0)
                {
                    ReleaseBaseOverride(address, ownedAnimationState);
                    ownedAnimationState.OwnedBaseSlot = -1;
                }
                ClearOwnedNativePartition(address, ownedAnimationState, num);
                Status = $"结束动画：slot {num} ({gameObject.Name})";
                return true;
            }
			bool clearingLip = !frame.Blend && num == 7 && frame.ActionTimelineId == 0;
			if (!frame.Blend && !clearingLip) ApplyOverallSpeed(address, 1f, ownedAnimationState);
            if (restartOwnedEvent && frame.ActionTimelineId != 0 && num != 7)
                ReleaseRepeatedEvent(address, ownedAnimationState, frame);
			if (frame.Blend && frame.ActionTimelineId != 0)
			{
				// Exactly Brio's native blend call. Keep the current base animation,
				// base override and unrelated slot speeds intact.
				global::Brio.Game.Actor.TimelineBlend.BlendTimeline(address, frame.ActionTimelineId);
                uint blendSlot=FindActiveTimelineSlot(address,frame.ActionTimelineId,num);
                ClaimDispatchedAnimation(address, ownedAnimationState, blendSlot, frame, speed);
				Status = $"混合动画 ID：{frame.ActionTimelineId} slot {num} ({gameObject.Name})";
				return true;
			}
			if (frame.ActionTimelineId == 0)
			{
                if(num==0&&!frame.Blend&&ownedAnimationState.OwnedBaseSlot is >=0 and <14)
                {
                    uint previous=(uint)ownedAnimationState.OwnedBaseSlot;
                    if(ReadCurrentTimeline(address,previous)==ownedAnimationState.OwnedBaseAction)
                    {
                        address->Timeline.TimelineSequencer.SetSlotTimeline(previous,ownedAnimationState.OriginalTimelines[previous]);
                        ownedAnimationState.SpeedSlotMask&=~(1u<<(int)previous);
                        address->Timeline.TimelineSequencer.SetSlotSpeed(previous,ownedAnimationState.SlotSpeeds[previous]);
                    }
                    ownedAnimationState.OwnedBaseSlot=-1;
                }
				switch (num)
				{
				case 0u when !frame.Blend:
					ReleaseBaseOverride(address, ownedAnimationState);
					break;
				case 7u when !frame.Blend:
					address->Timeline.SetLipsOverrideTimeline(0);
					ownedAnimationState.HasLipsOverride = false;
					break;
				}
				address->Timeline.TimelineSequencer.SetSlotTimeline(num, 0);
				if (!clearingLip || !CurrentNativePause(gameObject.Address))
					address->Timeline.TimelineSequencer.SetSlotSpeed(num, speed);
				Status = $"结束动画：slot {num} ({gameObject.Name})";
				return true;
			}
			if (num == 7)
			{
				if (!ownedAnimationState.HasLipsOverride)
				{
					ownedAnimationState.LipsOverride = address->Timeline.LipsOverride;
				}
				ownedAnimationState.HasLipsOverride = true;
				address->Timeline.SetLipsOverrideTimeline(frame.ActionTimelineId);
				ownedAnimationState.LastLipsOverride = frame.ActionTimelineId;
			}
			if (num == 0)
			{
				bool prepareResidentBase = IsResidentBaseTimeline(frame.ActionTimelineId);
				// Brio can leave the actor in AnimLock with a base override. The
				// client then selects that override again after native dispatch.
				// Take over the override for this event and restore it on reset.
				bool hasAnimationLock = address->Mode == CharacterModes.AnimLock && address->Timeline.BaseOverride != 0;
				if (persistBase || hasAnimationLock || prepareResidentBase)
				{
					if (!ownedAnimationState.HasBaseOverride || address->Timeline.BaseOverride != ownedAnimationState.LastBaseOverride)
						ownedAnimationState.BaseOverride = address->Timeline.BaseOverride;
					ownedAnimationState.HasBaseOverride = true;
					ownedAnimationState.LastBaseOverride = frame.ActionTimelineId;
					address->Timeline.BaseOverride = frame.ActionTimelineId;
				}
				else ReleaseBaseOverride(address, ownedAnimationState);

				if (prepareResidentBase)
				{
					// Resident movement timelines use the base slot setup from AAA 1.0.2.12.
					// Event and overlay timelines still let the sequencer choose their slot.
					SetOwnedSlotSpeed(address, 0, speed, ownedAnimationState);
					address->Timeline.TimelineSequencer.SetSlotTimeline(0, frame.ActionTimelineId);
					if (ReadCurrentTimeline(address, 0) == frame.ActionTimelineId)
						ClaimSlot(ownedAnimationState, 0, frame);
				}

				// A one-shot must dispatch immediately.
				if (!persistBase || frame.Interrupt)
				{
					address->Timeline.TimelineSequencer.PlayTimeline(frame.ActionTimelineId, null);
				}
                uint actual=FindActiveTimelineSlot(address,frame.ActionTimelineId,0);
                if(ownedAnimationState.OwnedBaseSlot is >=0 and <14 && ownedAnimationState.OwnedBaseSlot!=(int)actual)
                {
                    uint previous=(uint)ownedAnimationState.OwnedBaseSlot;
                    if(ownedAnimationState.LastTimelines[previous]==ownedAnimationState.OwnedBaseAction)
                    {
                        ushort current=ReadCurrentTimeline(address,previous);
                        if(current==ownedAnimationState.OwnedBaseAction)address->Timeline.TimelineSequencer.SetSlotTimeline(previous,ownedAnimationState.OriginalTimelines[previous]);
                        ownedAnimationState.SpeedSlotMask&=~(1u<<(int)previous);
                        if(current==ownedAnimationState.OwnedBaseAction||current is 0 or 3)address->Timeline.TimelineSequencer.SetSlotSpeed(previous,ownedAnimationState.SlotSpeeds[previous]);
                    }
                }
                ownedAnimationState.OwnedBaseSlot=(int)actual;ownedAnimationState.OwnedBaseAction=frame.ActionTimelineId;
                ClaimDispatchedAnimation(address, ownedAnimationState, actual, frame, speed);
			}
            else
            {
                // LipsOverride already schedules its timeline, as in Brio.
                if(num!=7&&frame.ActionTimelineId!=0)address->Timeline.TimelineSequencer.PlayTimeline(frame.ActionTimelineId,null);
                uint actual=FindActiveTimelineSlot(address,frame.ActionTimelineId,num);
                ClaimDispatchedAnimation(address, ownedAnimationState, actual, frame, speed);
            }
			Status = $"触发动画 ID：{frame.ActionTimelineId} slot {num} ({gameObject.Name})";
			return true;
		}
		catch (Exception ex)
		{
			Status = "触发角色动画失败：" + ex.GetType().Name;
			log.Warning(ex, "触发角色 ActionTimeline 失败。");
			return false;
		}
	}

	public unsafe bool TryApplyOverallSpeed(ActorBinding binding, float speed)
	{
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "动画变速目标角色当前不可用。";
			return false;
		}
		try
		{
			Character* address = (Character*)gameObject.Address;
			float num = NormalizeSpeed(speed);
			ApplyOverallSpeed(address, num, CaptureState(gameObject, address));
			Status = $"动画总速度：{num:0.00}x ({gameObject.Name})";
			return true;
		}
		catch (Exception ex)
		{
			Status = "设置角色动画总速度失败：" + ex.GetType().Name;
			log.Warning(ex, "设置角色 ActionTimeline 总速度失败。");
			return false;
		}
	}

	public unsafe bool TryApplySpeed(ActorBinding binding, uint slot, float speed)
	{
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null)
		{
			Status = "动画变速目标角色当前不可用。";
			return false;
		}
		try
		{
			Character* address = (Character*)gameObject.Address;
			uint num = Math.Clamp(slot, 0u, 13u);
			float num2 = NormalizeSpeed(speed);
			OwnedAnimationState ownedAnimationState = CaptureState(gameObject, address);
			ownedAnimationState.LastSlotSpeeds[num] = num2;
            ownedAnimationState.SpeedSlotMask |= 1u << (int)num;
			address->Timeline.TimelineSequencer.SetSlotSpeed(num, num2);
			Status = $"动画速度：{num2:0.00}x slot {num} ({gameObject.Name})";
			return true;
		}
		catch (Exception ex)
		{
			Status = "设置角色动画速度失败：" + ex.GetType().Name;
			log.Warning(ex, "设置角色 ActionTimeline 速度失败。");
			return false;
		}
	}

	public unsafe bool TryReset(ActorBinding binding)
	{
		IGameObject gameObject = ResolveActor(binding);
        if (gameObject != null)
        {
            foreach (var seek in pendingSeeks.Values)
                if (ManualSame(seek.Binding, binding) && ActorResolver.SameLifetime(seek.Binding, gameObject))
                    ClaimActiveSeekSlot(gameObject, seek.Frame);
        }
        CancelSeek(binding);
        ResumeNativePause(binding);
		if (gameObject == null)
		{
			Status = "动画重置目标角色当前不可用。";
			return false;
		}
		try
		{
			Character* address = (Character*)gameObject.Address;
			if (!ownedStates.TryGetValue(gameObject.Address, out OwnedAnimationState value))
			{
				return true;
			}
			if (!ActorResolver.SameLifetime(value.Identity, gameObject))
			{
				ownedStates.Remove(gameObject.Address);
				return false;
			}
            ObservePendingAnimations(address, value, advancing: false, resetting: true);
			value.SuppressSpeedOverride = true;
			bool flag = value.HasBaseOverride && address->Timeline.BaseOverride == value.LastBaseOverride;
			bool flag2 = value.HasLipsOverride && address->Timeline.LipsOverride == value.LastLipsOverride;
			if (flag)
			{
				ReleaseBaseOverride(address, value);
			}
			if (flag2)
			{
				address->Timeline.SetLipsOverrideTimeline(value.LipsOverride);
			}
			if (address->Timeline.OverallSpeed == value.LastSpeed)
			{
				address->Timeline.OverallSpeed = value.OriginalSpeed;
			}
			foreach (uint item in ActorAnimationSlots.All)
			{
				if ((value.ChangedSlots & (uint)(1 << (int)item)) != 0 && (!value.HasBaseOverride || item != 0 || flag) && (!value.HasLipsOverride || item != 7 || flag2) && address->Timeline.TimelineSequencer.GetSlotTimeline(item) == value.LastTimelines[item])
				{
					address->Timeline.TimelineSequencer.SetSlotTimeline(item, value.OriginalTimelines[item]);
				}
				if ((value.SpeedSlotMask & (1u << (int)item)) != 0 &&
					address->Timeline.TimelineSequencer.GetSlotSpeed(item) == value.LastSlotSpeeds[item])
				{
					address->Timeline.TimelineSequencer.SetSlotSpeed(item, value.SlotSpeeds[item]);
				}
			}
			ownedStates.Remove(gameObject.Address);
			Status = $"已重置动画覆盖：{gameObject.Name}";
			return true;
		}
		catch (Exception ex)
		{
			Status = "重置角色动画失败：" + ex.GetType().Name;
			log.Warning(ex, "重置角色 ActionTimeline 失败。");
			return false;
		}
	}

	private IGameObject? ResolveActor(ActorBinding binding)
	{
		if (!(ActorResolver.Resolve(binding, objectTable, targetManager.Target) is ICharacter result))
		{
			return null;
		}
		return result;
	}

	private static float NormalizeSpeed(float speed)
	{
		return float.IsFinite(speed) && speed >= 0f ? Math.Clamp(speed, 0f, 8f) : 1f;
	}

	private static bool IsResidentBaseTimeline(ushort id)
	{
		if (GameDataProvider.Instance is not { } data || !data.ActionTimelines.TryGetRow(id, out var row) ||
            !IsResidentBaseTimeline(row))
			return false;
        return true;
	}

    private static bool IsResidentBaseTimeline(BrioActionTimeline row) =>
        row.Slot == 0 && row.ResidentPap == 2 &&
        (row.Key.ToString().StartsWith("normal/", StringComparison.Ordinal) ||
         row.Key.ToString().StartsWith("battle/", StringComparison.Ordinal));

    internal static bool IsContinuousTimeline(BrioActionTimeline row)
    {
        if (row.IsLoop || row.Resident || IsResidentBaseTimeline(row)) return true;
        string key = row.Key.ToString();
        return row.Slot == 13 && key.StartsWith("overlay/", StringComparison.Ordinal) &&
            key.EndsWith("_default", StringComparison.Ordinal);
    }

    public unsafe bool TryApplyTimelineSpeed(ActorBinding binding,ushort id,uint requestedSlot,float speed)
    {
        if(requestedSlot>=14||ResolveActor(binding) is not { } actor)return false;
        var native=(Character*)actor.Address;
        uint slot=FindActiveTimelineSlot(native,id,requestedSlot);
        // Never freeze/retime another action just because it shares an editor slot.
        if(id!=0&&ReadCurrentTimeline(native,slot)!=id)return false;
        var owned=CaptureState(actor,native);SetOwnedSlotSpeed(native,slot,NormalizeSpeed(speed),owned);return true;
    }
    private static void ClaimSlot(OwnedAnimationState owned, uint slot, ActorAnimationKeyframe frame)
    {
        owned.ChangedSlots |= 1u << (int)slot;
        owned.LastTimelines[slot] = frame.ActionTimelineId;
        owned.LastTimelineLanes[slot] = (frame.Slot, frame.Blend);
    }

    private static unsafe void ClaimDispatchedAnimation(Character* actor, OwnedAnimationState owned, uint slot,
        ActorAnimationKeyframe frame, float speed)
    {
        if (ReadCurrentTimeline(actor, slot) == frame.ActionTimelineId)
        {
            ClaimSlot(owned, slot, frame);
            SetOwnedSlotSpeed(actor, slot, speed, owned);
        }
        else
        {
            var pending = owned.PendingEvents ??= new();
            pending[(Math.Min(frame.Slot, 13u), frame.Blend)] = new(new ActorAnimationKeyframe
            {
                ActionTimelineId = frame.ActionTimelineId, Slot = frame.Slot, Blend = frame.Blend
            }, speed);
        }
    }

    private unsafe void ObservePendingAnimations(Character* actor, OwnedAnimationState owned, bool advancing, bool resetting = false)
    {
        if (owned.PendingEvents is not { Count: > 0 } pending) return;
        foreach (var (lane, request) in pending.ToArray())
        {
            var frame = request.Frame;
            uint slot = FindActiveTimelineSlot(actor, frame.ActionTimelineId, Math.Min(frame.Slot, 13u));
            if (ReadCurrentTimeline(actor, slot) == frame.ActionTimelineId)
            {
                if (!resetting && nativePauses.ContainsKey((nint)actor)) continue;
                ClaimSlot(owned, slot, frame);
                if (!frame.Blend && frame.Slot == 0 && owned.OwnedBaseAction == frame.ActionTimelineId)
                    owned.OwnedBaseSlot = (int)slot;
                if (!resetting) SetOwnedSlotSpeed(actor, slot, request.Speed, owned);
                pending.Remove(lane);
            }
            else if (resetting || (advancing && request.UpdatesRemaining == 1))
            {
                pending.Remove(lane);
                if (!resetting)
                    log.Debug("ActionTimeline {TimelineId} was not observed after dispatch on requested slot {Slot}.",
                        frame.ActionTimelineId, frame.Slot);
            }
            else if (advancing) pending[lane] = request with { UpdatesRemaining = request.UpdatesRemaining - 1 };
        }
    }

    private static unsafe void ClearOwnedNativePartition(Character* actor, OwnedAnimationState owned, uint lane)
    {
        foreach (uint slot in ActorAnimationSlots.All)
        {
            uint bit = 1u << (int)slot;
            ushort lastTimeline = owned.LastTimelines[slot];
            if ((owned.ChangedSlots & bit) == 0 || owned.LastTimelineLanes[slot] != (lane, false) || lastTimeline == 0)
                continue;

            ushort currentTimeline = ReadCurrentTimeline(actor, slot);
            bool wasActive = currentTimeline == lastTimeline;
            if (wasActive)
            {
                actor->Timeline.TimelineSequencer.SetSlotTimeline(slot, 0);
                owned.LastTimelines[slot] = 0;
            }

            if ((owned.SpeedSlotMask & bit) == 0)
                continue;
            owned.SpeedSlotMask &= ~bit;
            if ((wasActive || currentTimeline == 0) && actor->Timeline.TimelineSequencer.GetSlotSpeed(slot) == owned.LastSlotSpeeds[slot])
                actor->Timeline.TimelineSequencer.SetSlotSpeed(slot, owned.SlotSpeeds[slot]);
        }
    }

    private static unsafe void ReleaseRepeatedEvent(Character* actor, OwnedAnimationState owned, ActorAnimationKeyframe frame)
    {
        // A new authored event can reuse the same native ID as the preview or
        // previous key. Release only the slot this event lane already owns.
        var lane = (frame.Slot, frame.Blend);
        foreach (uint slot in ActorAnimationSlots.All)
            if ((owned.ChangedSlots & (1u << (int)slot)) != 0 && owned.LastTimelineLanes[slot] == lane &&
                owned.LastTimelines[slot] == frame.ActionTimelineId && ReadCurrentTimeline(actor, slot) == frame.ActionTimelineId)
                actor->Timeline.TimelineSequencer.SetSlotTimeline(slot, 0);
    }
    private static unsafe uint FindActiveTimelineSlot(Character* actor,ushort id,uint fallback)
    {
        if(ReadCurrentTimeline(actor,fallback)==id)return fallback;
        for(uint slot=0;slot<14;slot++)if(ReadCurrentTimeline(actor,slot)==id)return slot;
        return fallback;
    }
    private static unsafe void SetOwnedSlotSpeed(Character* actor,uint slot,float speed,OwnedAnimationState owned)
    {
        owned.LastSlotSpeeds[slot]=speed;owned.SpeedSlotMask|=1u<<(int)slot;
        actor->Timeline.TimelineSequencer.SetSlotSpeed(slot,speed);
    }
    private unsafe static void ApplyOverallSpeed(Character* character,float speed,OwnedAnimationState owned)
    {
        // Brio's overall override changes only the overall scalar. Do not claim
        // every slot or override client stop/transition speeds on unrelated layers.
        owned.LastSpeed=speed;owned.HasSpeedOverride=true;
        character->Timeline.OverallSpeed=speed;
    }

	private unsafe OwnedAnimationState CaptureState(IGameObject actor, Character* character)
	{
		if (ownedStates.TryGetValue(actor.Address, out OwnedAnimationState value) && ActorResolver.SameLifetime(value.Identity, actor))
		{
			return value;
		}
		value = new OwnedAnimationState
		{
			Identity = ActorResolver.Snapshot(actor),
			OriginalSpeed = character->Timeline.OverallSpeed,
			LastSpeed = character->Timeline.OverallSpeed
		};
		foreach (uint item in ActorAnimationSlots.All)
		{
			value.SlotSpeeds[item] = character->Timeline.TimelineSequencer.GetSlotSpeed(item);
			value.LastSlotSpeeds[item] = value.SlotSpeeds[item];
            value.OriginalTimelines[item]=character->Timeline.TimelineSequencer.GetSlotTimeline(item);
		}
		ownedStates[actor.Address] = value;
		return value;
	}

	private static unsafe void ReleaseBaseOverride(Character* character, OwnedAnimationState owned)
	{
		if (!owned.HasBaseOverride) return;
		if(character->Timeline.BaseOverride==owned.LastBaseOverride)character->Timeline.BaseOverride=owned.BaseOverride;
		owned.HasBaseOverride = false;
	}

	public void ResetAll() => ResetAllExcept(Array.Empty<ActorBinding>());

	public void ResetAllExcept(IReadOnlyCollection<ActorBinding> preservedBindings)
	{
		bool ShouldPreserve(ActorBinding binding) => preservedBindings.Any(preserved => ManualSame(binding, preserved));
		foreach (var paused in nativePauses.Values.ToArray())
			if (!ShouldPreserve(paused.Binding)) ResumeNativePause(paused.Binding);

		foreach (var keyValuePair in ownedStates.ToArray())
		{
			if (ShouldPreserve(keyValuePair.Value.Identity)) continue;
			IGameObject gameObject = ResolveActor(keyValuePair.Value.Identity);
			if (gameObject == null || gameObject.Address != keyValuePair.Key || !ActorResolver.SameLifetime(keyValuePair.Value.Identity, gameObject))
				ownedStates.Remove(keyValuePair.Key);
			else
				TryReset(keyValuePair.Value.Identity);
		}

		foreach (var seek in pendingSeeks.Values.ToArray())
			if (!ShouldPreserve(seek.Binding)) CancelSeek(seek.Binding);
	}
}
