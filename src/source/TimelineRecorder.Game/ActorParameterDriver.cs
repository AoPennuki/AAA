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
	private bool HasScene => !disposed && (client.IsLoggedIn || client.IsGPosing);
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
			if (state != null && (!Current(state) || Read(state.Target, state.Channel) != state.Last)) { state.Yielded = true; wetModels.TryRemove(model, out _); state = null; }
			nint result = wetHook!.Original(model);
			if (state != null && HasScene && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType) Write(state, state.Last);
			return result;
		});
		wetHook.Enable();
	}
	public bool TryApply(ActorBinding binding, ActorParameterKeyframe frame)
	{
		if (!Valid(frame)) { Status = "特殊参数超出范围，未写入。"; return false; }
		nint actor = HasScene ? resolve(binding) : 0;
		if (actor == 0) return false;
		nint target = Locate(actor, frame.Channel, out nint model);
		if (target == 0) { Status = "当前角色／主副手没有可写入的显示模型。"; return false; }
		try
		{
			if (frame.Channel == ActorParameterChannel.Wetness) PrepareWetness();
			var key = (actor, frame.Channel);
			owned.TryGetValue(key, out var state);
			if (state?.Yielded == true && state.Target == target && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType) { Status = "检测到外部参数修改，已释放该通道；重置后可重新接管。"; return false; }
			if (state == null || state.Target != target || state.Model != model || state.Gpose != client.IsGPosing || state.Territory != client.TerritoryType)
			{
				state = new() { Binding = binding, Actor = actor, Target = target, Model = model, Channel = frame.Channel, Original = Read(target, frame.Channel), Territory = client.TerritoryType, Gpose = client.IsGPosing, OriginalModelScale = *(Vector3*)(model + 0x70) };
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
	private bool Current(Owned state) => HasScene && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType && resolve(state.Binding) == state.Actor
		&& Locate(state.Actor, state.Channel, out nint model) == state.Target && model == state.Model;
	private void Release(Owned state)
	{
		bool sameActor = HasScene && state.Gpose == client.IsGPosing && state.Territory == client.TerritoryType && resolve(state.Binding) == state.Actor;
		bool current = sameActor && Locate(state.Actor, state.Channel, out _) == state.Target;
		if (current && Read(state.Target, state.Channel) == state.Last)
		{
			if (state.Channel is ActorParameterChannel.Opacity or ActorParameterChannel.Size) *(float*)state.Target = state.Original.X;
			else *(Vector3*)state.Target = state.Original;
			if (state.Channel == ActorParameterChannel.Size && Current(state) && *(Vector3*)(state.Model + 0x70) == state.LastModelScale) *(Vector3*)(state.Model + 0x70) = state.OriginalModelScale;
		}
		if (state.Channel == ActorParameterChannel.Wetness) wetModels.TryRemove(state.Model, out _);
	}
	public void Reset(ActorBinding binding, ActorParameterChannel? channel = null)
	{
		stale.Clear();
		foreach (var pair in owned) if ((channel == null || channel == pair.Value.Channel) && pair.Value.Binding.GameObjectId == binding.GameObjectId && pair.Value.Binding.ObjectIndex == binding.ObjectIndex) { Release(pair.Value); stale.Add(pair.Key); }
		foreach (var key in stale) owned.Remove(key);
	}
	public void ResetAll() { foreach (var state in owned.Values) Release(state); owned.Clear(); wetModels.Clear(); wetHook?.Disable(); }
	public void ResetAllExcept(IReadOnlyCollection<ActorBinding> preserved)
	{
		if (preserved.Count == 0) { ResetAll(); return; }
		var identities = preserved.Select(binding => (binding.GameObjectId, binding.ObjectIndex)).ToHashSet();
		stale.Clear();
		foreach (var pair in owned)
		{
			var binding = pair.Value.Binding;
			if (identities.Contains((binding.GameObjectId, binding.ObjectIndex))) continue;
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
			if (Read(state.Target, state.Channel) != state.Last) { state.Yielded = true; if (state.Channel == ActorParameterChannel.Wetness) wetModels.TryRemove(state.Model, out _); continue; }
			if (state.Channel != ActorParameterChannel.Wetness) Write(state, state.Last);
		}
		foreach (var key in stale) owned.Remove(key);
	}
	public void Dispose() { if (disposed) return; ResetAll(); disposed = true; wetHook?.Dispose(); wetHook = null; }
}
