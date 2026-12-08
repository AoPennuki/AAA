using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Ktisis.Structs.Characters;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// Ktisis wetness struct/assignment and Anamnesis ActorMemory.Transparency,
// GameObjectMemory.Scale and WeaponMemory.Model.Transform.Scale, in-process.
public sealed unsafe class ActorParameterDriver : IActorParameterDriver
{
	private sealed class Owned
	{
		public ActorBinding Binding = null!;
		public ActorParameterChannel Channel;
		public nint Actor, Target, Model;
		public Vector3 Original, Last, OriginalModelScale, LastModelScale;
		public long? RemoteModelRevision;
		public uint Territory;
		public bool Gpose;
		public volatile bool Yielded;
	}
	private readonly IClientState client;
	private readonly IPluginLog log;
	private readonly ISigScanner? scanner;
	private readonly IGameInteropProvider? interop;
	private readonly Func<ActorBinding, nint> resolve;
	private readonly Dictionary<(nint, ActorParameterChannel), Owned> owned = new();
	private readonly ConcurrentDictionary<nint, Owned> wetModels = new();
	private readonly List<(nint, ActorParameterChannel)> stale = new();
	private delegate nint WetnessUpdate(nint model);
	private Hook<WetnessUpdate>? wetHook;
	private bool disposed;
	public string Status { get; private set; } = "尚未读取角色特殊参数。";
	public ActorParameterDriver(IClientState client, IPluginLog log, IObjectTable? objects = null, ITargetManager? targets = null,
		ISigScanner? scanner = null, IGameInteropProvider? interop = null, Func<ActorBinding, nint>? resolve = null)
	{
		this.client = client; this.log = log; this.scanner = scanner; this.interop = interop;
		this.resolve = resolve ?? (binding => { var actor = ActorResolver.Resolve(binding, objects!, targets?.Target); return actor is Dalamud.Game.ClientState.Objects.Types.ICharacter ? actor.Address : 0; });
	}
	internal Func<bool>? CanReadDetachedScene { private get; init; }
	internal Func<ActorBinding, long?>? ReadRemoteModelRevision { private get; init; }
	private bool HasScene => !disposed && (client.IsLoggedIn || client.IsGPosing || CanReadDetachedScene?.Invoke() == true);
	private static (ulong Object, ushort Slot, nint Address, long Generation) OwnerIdentity(ActorBinding binding) =>
		(binding.GameObjectId, binding.ObjectIndex, binding.LocalEntityGeneration == 0 ? 0 : binding.NativeAddress,
			binding.LocalEntityGeneration);
	private nint Locate(nint actor, ActorParameterChannel channel, out nint model)
	{
		var character = (Character*)actor; model = (nint)character->GameObject.DrawObject;
		if (model == 0) return 0;
		return channel switch
		{
			ActorParameterChannel.Wetness => model + 0x2E0,
			ActorParameterChannel.Opacity => (nint)(&character->Alpha),
			ActorParameterChannel.Size => (nint)(&character->GameObject.Scale),
			ActorParameterChannel.MainHandSize => Hand(character, 0),
			ActorParameterChannel.OffHandSize => Hand(character, 1),
			_ => 0
		};
	}
	private static nint Hand(Character* character, int hand)
	{
		var weapon = character->DrawData.WeaponData[hand].DrawData.DrawObject;
		return weapon == null ? 0 : (nint)weapon + 0x70;
	}
	private static Vector3 Read(nint target, ActorParameterChannel channel) => channel is ActorParameterChannel.Opacity or ActorParameterChannel.Size ? new(*(float*)target, 0, 0) : *(Vector3*)target;
	private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
	internal static bool Valid(ActorParameterKeyframe f) => Finite(f.Value) && f.Channel switch
	{
		ActorParameterChannel.Wetness => f.Value.X >= 0 && f.Value.X <= 10 && f.Value.Y >= 0 && f.Value.Y <= 10 && f.Value.Z >= 0 && f.Value.Z <= 10,
		ActorParameterChannel.Opacity => f.Value.X >= 0 && f.Value.X <= 3,
		ActorParameterChannel.Size => f.Value.X > 0 && f.Value.X <= 100,
		_ => f.Value.X >= 0 && f.Value.Y >= 0 && f.Value.Z >= 0 && f.Value.X <= 100 && f.Value.Y <= 100 && f.Value.Z <= 100
	};
	public bool TryRead(ActorBinding binding, ActorParameterChannel channel, out ActorParameterKeyframe frame)
	{
		frame = new() { Channel = channel };
		nint actor = HasScene ? resolve(binding) : 0;
		if (actor == 0) { Status = "当前角色不可用。"; return false; }
		nint target = Locate(actor, channel, out _);
		if (target == 0) { Status = "当前角色／主副手没有可读取的显示模型。"; return false; }
		frame.Value = Read(target, channel);
		if (!Finite(frame.Value)) { Status = "客户端参数无效，未替换已保存的数据。"; return false; }
		Status = "已读取客户端角色特殊参数（普通场景 / GPose）。"; return true;
	}
	private void PrepareWetness()
	{
		if (wetHook != null) { wetHook.Enable(); return; }
		if (scanner == null || interop == null) return;
		nint address = scanner.ScanText("40 53 48 83 EC ?? 48 8B 01 48 8B D9 FF 90 ?? ?? ?? ?? 48 85 C0 74 ?? 48 8B 03 48 8B CB 48 83 C4");
		wetHook = interop.HookFromAddress<WetnessUpdate>(address, model =>
		{
			// Retain native behavior for every actor, then apply only AAA's owned
			// model. Ordinary scene support has no GPose-only early return.
			wetModels.TryGetValue(model, out Owned? state);
			if (state != null)
			{
				bool current = Current(state);
				// A native carrier can only be verified on the framework thread. An
				// unverified callback must neither write nor cancel its current owner.
				if (!current && state.RemoteModelRevision.HasValue) state = null;
				else if (!current || Read(state.Target, state.Channel) != state.Last)
				{
					state.Yielded = true;
					ForgetWetness(state);
					state = null;
				}
			}
			nint result = wetHook!.Original(model);
			if (state != null && HasScene && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType &&
				(!state.RemoteModelRevision.HasValue || Current(state))) Write(state, state.Last);
			return result;
		});
		wetHook.Enable();
	}
	public bool TryApply(ActorBinding binding, ActorParameterKeyframe frame) => Apply(binding, frame, remoteModel: null);

	internal bool TryApplyRemote(ActorBinding binding, ActorParameterKeyframe frame) =>
		ReadRemoteModelRevision?.Invoke(binding) is { } model && Apply(binding, frame, model);

	internal bool HasRemoteValue(ActorBinding binding, ActorParameterChannel channel) =>
		owned.TryGetValue((binding.NativeAddress, channel), out var state) && state.RemoteModelRevision.HasValue &&
		OwnerIdentity(state.Binding) == OwnerIdentity(binding) && Current(state);

	private bool Apply(ActorBinding binding, ActorParameterKeyframe frame, long? remoteModel)
	{
		if (!Valid(frame)) { Status = "特殊参数超出范围，未写入。"; return false; }
		nint actor = HasScene ? remoteModel.HasValue ? binding.NativeAddress : resolve(binding) : 0;
		if (actor == 0) return false;
		nint target = Locate(actor, frame.Channel, out nint model);
		if (target == 0) { Status = "当前角色／主副手没有可写入的显示模型。"; return false; }
		try
		{
			if (frame.Channel == ActorParameterChannel.Wetness) PrepareWetness();
			var key = (actor, frame.Channel);
			owned.TryGetValue(key, out var state);
			if (state != null && (state.RemoteModelRevision.HasValue || remoteModel.HasValue) &&
				(state.RemoteModelRevision != remoteModel || OwnerIdentity(state.Binding) != OwnerIdentity(binding)))
			{
				ForgetWetness(state);
				state = null;
			}
			if (state?.Yielded == true && state.Target == target && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType) { Status = "检测到外部参数修改，已释放该通道；重置后可重新接管。"; return false; }
			if (state == null || state.Target != target || state.Model != model || state.Gpose != client.IsGPosing || state.Territory != client.TerritoryType)
			{
				if (state?.RemoteModelRevision != null) ForgetWetness(state);
				state = new() { Binding = binding, Actor = actor, Target = target, Model = model, Channel = frame.Channel, Original = Read(target, frame.Channel), Territory = client.TerritoryType, Gpose = client.IsGPosing, OriginalModelScale = *(Vector3*)(model + 0x70), RemoteModelRevision = remoteModel };
				owned[key] = state;
			}
			Write(state, frame.Value);
			if (frame.Channel == ActorParameterChannel.Wetness) wetModels[model] = state;
			Status = "正在写入客户端角色特殊参数（普通场景 / GPose）。"; return true;
		}
		catch (Exception ex) { Status = "特殊参数未启用：" + ex.GetType().Name; log.Warning(ex, "Failed to apply actor parameters"); return false; }
	}
	private static void Write(Owned state, Vector3 value)
	{
		if (state.Channel == ActorParameterChannel.Wetness)
			*(WetnessState*)state.Target = new() { WeatherWetness = value.X, SwimmingWetness = value.Y, WetnessDepth = value.Z };
		else if (state.Channel is ActorParameterChannel.Opacity or ActorParameterChannel.Size) *(float*)state.Target = value.X;
		else { *(Vector3*)state.Target = value; *(ulong*)(state.Target - 0x70 + 0x38) |= 2; }
		if (state.Channel == ActorParameterChannel.Size)
		{
			state.LastModelScale = state.OriginalModelScale * (state.Original.X > 0 ? value.X / state.Original.X : value.X);
			*(Vector3*)(state.Model + 0x70) = state.LastModelScale; *(ulong*)(state.Model + 0x38) |= 2;
		}
		state.Last = value;
	}
	private bool SameOwner(Owned state) => HasScene && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType &&
		(state.RemoteModelRevision is { } model ? ReadRemoteModelRevision?.Invoke(state.Binding) == model : resolve(state.Binding) == state.Actor);
	private bool Current(Owned state) => SameOwner(state)
		&& Locate(state.Actor, state.Channel, out nint model) == state.Target && model == state.Model;
	private void ForgetWetness(Owned state)
	{
		if (state.Channel == ActorParameterChannel.Wetness)
			wetModels.TryRemove(new KeyValuePair<nint, Owned>(state.Model, state));
	}
	private void Release(Owned state)
	{
		bool sameActor = SameOwner(state);
		bool current = sameActor && Locate(state.Actor, state.Channel, out _) == state.Target;
		if (current && Read(state.Target, state.Channel) == state.Last)
		{
			if (state.Channel is ActorParameterChannel.Opacity or ActorParameterChannel.Size) *(float*)state.Target = state.Original.X;
			else *(Vector3*)state.Target = state.Original;
			if (state.Channel == ActorParameterChannel.Size && Current(state) && *(Vector3*)(state.Model + 0x70) == state.LastModelScale) *(Vector3*)(state.Model + 0x70) = state.OriginalModelScale;
		}
		ForgetWetness(state);
	}
	public void Reset(ActorBinding binding, ActorParameterChannel? channel = null)
	{
		stale.Clear();
		var identity = OwnerIdentity(binding);
		foreach (var pair in owned) if ((channel == null || channel == pair.Value.Channel) && OwnerIdentity(pair.Value.Binding) == identity) { Release(pair.Value); stale.Add(pair.Key); }
		foreach (var key in stale) owned.Remove(key);
	}
	public void ResetAll() { foreach (var state in owned.Values) Release(state); owned.Clear(); wetModels.Clear(); wetHook?.Disable(); }
	public void ResetAllExcept(IReadOnlyCollection<ActorBinding> preserved)
	{
		if (preserved.Count == 0) { ResetAll(); return; }
		var identities = preserved.Select(OwnerIdentity).ToHashSet();
		stale.Clear();
		foreach (var pair in owned)
		{
			var binding = pair.Value.Binding;
			if (identities.Contains(OwnerIdentity(binding))) continue;
			Release(pair.Value);
			stale.Add(pair.Key);
		}
		foreach (var key in stale) owned.Remove(key);
		if (wetModels.IsEmpty) wetHook?.Disable();
	}
	public void Update()
	{
		stale.Clear();
		foreach (var pair in owned)
		{
			var state = pair.Value;
			if (!Current(state)) { Release(state); stale.Add(pair.Key); continue; }
			if (state.Yielded) continue;
			if (Read(state.Target, state.Channel) != state.Last) { state.Yielded = true; ForgetWetness(state); continue; }
			if (state.Channel != ActorParameterChannel.Wetness) Write(state, state.Last);
		}
		foreach (var key in stale) owned.Remove(key);
	}
	public void Dispose() { if (disposed) return; ResetAll(); disposed = true; wetHook?.Dispose(); wetHook = null; }
}
