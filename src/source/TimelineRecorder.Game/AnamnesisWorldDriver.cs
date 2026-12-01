using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Anamnesis.Memory;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// Native bindings from Anamnesis TimeService/TerritoryService, using the same
// Framework time and WeatherManager+0x50/EnvManager+0x27 fields in-process.
// Brio's original territory-weather hook prevents the server update from
// overwriting a selected weather. Sky and ambient edits use a separate scoped override.
public sealed unsafe class AnamnesisWorldDriver : IWorldDriver
{
	private readonly IClientState client;
	private readonly ISigScanner? scanner;
	private readonly IGameInteropProvider? interop;
	private readonly IPluginLog log;
	private readonly Func<nint> getFramework, getEnvironment, getWeather;
	private readonly KtisisEnvironmentDriver? sceneEnvironment;
	private readonly List<NopHook> timePatches = new();
	private Hook<WeatherUpdate>? weatherHook;
	private delegate void WeatherUpdate(nint manager);
	private bool disposed, ownedTime, ownedWeather, ownedGpose, yielded;
	private nint ownedFramework, ownedEnvironment, ownedManager;
	private uint ownedTerritory;
	private long originalTime, originalOverride, lastTime;
	private bool originalOverridden;
	private byte originalWeather, originalNext, lastWeather;
	private float originalTransition;
	public string Status { get; private set; } = "尚未读取天气与时间。";
	public uint TerritoryType => client.TerritoryType;
	internal uint LoggedInTerritory => client.IsLoggedIn ? TerritoryType : 0;

	public AnamnesisWorldDriver(IClientState client, IPluginLog log, ISigScanner? scanner = null, IGameInteropProvider? interop = null,
		Func<nint>? getFramework = null, Func<nint>? getEnvironment = null, Func<nint>? getWeather = null)
	{
		this.client = client; this.log = log; this.scanner = scanner; this.interop = interop;
		this.getFramework = getFramework ?? (() => (nint)Framework.Instance());
		this.getEnvironment = getEnvironment ?? (() => (nint)EnvManager.Instance());
		this.getWeather = getWeather ?? (() => (nint)WeatherManager.Instance());
		if (interop != null) sceneEnvironment = new(client, interop, log);
	}
	internal WorldEnvironment? ReadEnvironment(out EnvironmentReadStatus status)
	{
		status = EnvironmentReadStatus.DriverUnavailable;
		return sceneEnvironment?.Read(out status);
	}
	private bool HasScene => !disposed && (client.IsLoggedIn || client.IsGPosing);
	public bool TryRead(out WorldKeyframe frame)
	{
		frame = new();
		if (!HasScene || getFramework() == 0 || getEnvironment() == 0) { Status = "当前没有可读取的场景天气与时间。"; return false; }
		var framework = (Framework*)getFramework();
		long seconds = framework->ClientTime.IsEorzeaTimeOverridden ? framework->ClientTime.EorzeaTimeOverride : framework->ClientTime.EorzeaTime;
		long month = ((seconds % 2764800) + 2764800) % 2764800;
		frame.MinuteOfDay = (int)(month % 86400 / 60);
		frame.DayOfMonth = (int)(month / 86400 + 1);
		frame.WeatherId = ((EnvManager*)getEnvironment())->ActiveWeather;
		Status = "已读取客户端实时天气与艾欧泽亚时间。";
		return true;
	}
	private bool PrepareTime()
	{
		if (scanner == null) return true; // injected offline memory fixture
		if (timePatches.Count != 0) return true;
		// 7.58 has two copies of this exact instruction, both write Framework
		// EorzeaTime+0x1778. Patch only the seven-byte write, as Anamnesis does;
		// never skip the whole Framework update function.
		var addresses = FindTimeWriteAddresses(scanner);
		foreach (nint address in addresses) timePatches.Add(new NopHook(address, 7));
		return true;
	}
	private static List<nint> FindTimeWriteAddresses(ISigScanner scan)
	{
		byte[] text = new byte[scan.TextSectionSize];
		Marshal.Copy(scan.TextSectionBase, text, 0, text.Length);
		byte[] pattern = { 0x48,0x89,0x87,0x78,0x17,0,0,0x48,0x69,0xC0 };
		var addresses = new List<nint>();
		for (int i = 0; i <= text.Length - pattern.Length; i++)
			if (text.AsSpan(i, pattern.Length).SequenceEqual(pattern))
			{
				// SigScanner.TextSectionBase belongs to its search copy when IsCopy
				// is true. Only Module.BaseAddress refers to the executable image.
				nint live = scan.Module.BaseAddress + (nint)scan.TextSectionOffset + i;
				var bytes = new byte[pattern.Length]; Marshal.Copy(live, bytes, 0, bytes.Length);
				if (!bytes.AsSpan().SequenceEqual(pattern)) throw new InvalidOperationException("时间指令已被其他工具修改，未覆盖。");
				addresses.Add(live);
			}
		if (addresses.Count is < 1 or > 2) throw new InvalidOperationException("未定位 7.58 原生时间写入指令，未修改内存。");
		return addresses;
	}
	private bool PrepareWeather()
	{
		if (scanner == null || interop == null || weatherHook != null) return true;
		nint address = scanner.ScanText("48 89 5C 24 ?? 55 56 57 48 83 EC ?? 48 8B F9 48 8D 0D");
		weatherHook = interop.HookFromAddress<WeatherUpdate>(address, manager =>
		{
			if (!ownedWeather || !SameScene || manager != ownedManager) weatherHook!.Original(manager);
			// Brio EnvironmentService.UpdateTerritoryWeatherDetour: DO NOTHING
		});
		return true;
	}
	public bool TryApply(WorldKeyframe frame)
	{
		if (!HasScene || getFramework() == 0 || getEnvironment() == 0 || getWeather() == 0) { Status = "当前场景不可写入天气／时间。"; return false; }
		RefreshTimeWeather();
		if (yielded) return false;
		try
		{
			if (frame.ApplyTime) PrepareTime();
			if (frame.ApplyWeather) PrepareWeather();
			if ((ownedTime || ownedWeather) && (ownedGpose != client.IsGPosing || ownedFramework != getFramework() || ownedEnvironment != getEnvironment() || ownedManager != getWeather())) Reset();
			ownedGpose = client.IsGPosing; ownedTerritory = client.TerritoryType;
			ownedFramework = getFramework(); ownedEnvironment = getEnvironment(); ownedManager = getWeather();
			var framework = (Framework*)ownedFramework; var environment = (EnvManager*)ownedEnvironment;
			// Native environment updates are expected while control is explicitly owned.
			// A changed value alone does not prove a foreign writer (Anamnesis holds
			// these same live parameters continuously until the user releases control).
			if (frame.ApplyTime)
			{
				if (!ownedTime)
				{
					originalTime = framework->ClientTime.EorzeaTime;
					originalOverride = framework->ClientTime.EorzeaTimeOverride;
					originalOverridden = framework->ClientTime.IsEorzeaTimeOverridden;
					foreach (var patch in timePatches) patch.Enabled = true;
					ownedTime = true;
				}
				lastTime = Anamnesis.TimePlayback.ToEorzeaSeconds(frame.MinuteOfDay, frame.DayOfMonth);
				framework->ClientTime.EorzeaTime = lastTime;
				if (framework->ClientTime.IsEorzeaTimeOverridden) framework->ClientTime.EorzeaTimeOverride = lastTime;
			}
			else ReleaseTime();
			if (frame.ApplyWeather)
			{
				if (!ownedWeather)
				{
					originalWeather = environment->ActiveWeather; originalNext = *((byte*)ownedManager + 0x50);
					originalTransition = environment->TransitionTime; ownedWeather = true; weatherHook?.Enable();
				}
				if (environment->ActiveWeather != frame.WeatherId) { environment->ActiveWeather = frame.WeatherId; environment->TransitionTime = .5f; }
				if (!ownedGpose) *((byte*)ownedManager + 0x50) = frame.WeatherId;
				lastWeather = frame.WeatherId;
			}
			else ReleaseWeather();
			bool environmentApplied = sceneEnvironment?.Apply(frame.Environment) ?? (frame.Environment?.HasOverrides != true);
			Status = "正在写入客户端环境参数。";
			return environmentApplied;
		}
		catch (Exception ex) { Reset(); Status = "天气／时间控制未启用：" + ex.Message; log.Warning(ex, "Unable to acquire world parameters"); return false; }
	}
	private bool SameScene => HasScene && ownedGpose == client.IsGPosing && ownedTerritory == client.TerritoryType && getFramework() == ownedFramework && getEnvironment() == ownedEnvironment && getWeather() == ownedManager;
	private void ReleaseTime()
	{
		if (ownedTime && SameScene)
		{
			var f = (Framework*)ownedFramework;
			if (f->ClientTime.EorzeaTime == lastTime) f->ClientTime.EorzeaTime = originalTime;
			if (originalOverridden && f->ClientTime.IsEorzeaTimeOverridden && f->ClientTime.EorzeaTimeOverride == lastTime) f->ClientTime.EorzeaTimeOverride = originalOverride;
		}
		ownedTime = false;
		foreach (var patch in timePatches) if (patch.Enabled) { try { patch.Enabled = false; } catch { /* Preserve an external patch. */ } }
	}
	private void ReleaseWeather()
	{
		weatherHook?.Disable();
		if (ownedWeather && SameScene)
		{
			var env = (EnvManager*)ownedEnvironment;
			if (env->ActiveWeather == lastWeather) { env->ActiveWeather = originalWeather; env->TransitionTime = originalTransition; }
			if (!ownedGpose && *((byte*)ownedManager + 0x50) == lastWeather) *((byte*)ownedManager + 0x50) = originalNext;
		}
		ownedWeather = false;
	}
	public void Update()
	{
		RefreshTimeWeather();
		sceneEnvironment?.UpdateLocalOverrides();
	}

	private void RefreshTimeWeather()
	{
		if ((ownedTime || ownedWeather) && !SameScene) { Reset(); yielded = true; return; }
		if (ownedTime)
		{
			var f = (Framework*)ownedFramework;
			f->ClientTime.EorzeaTime = lastTime;
			if (f->ClientTime.IsEorzeaTimeOverridden) f->ClientTime.EorzeaTimeOverride = lastTime;
		}
		if (ownedWeather)
		{
			var env = (EnvManager*)ownedEnvironment;
			if (env->ActiveWeather != lastWeather) { env->ActiveWeather = lastWeather; env->TransitionTime = .5f; }
			if (!ownedGpose) *((byte*)ownedManager + 0x50) = lastWeather;
		}
	}
	public void Reset() { ReleaseTime(); ReleaseWeather(); sceneEnvironment?.Reset(); yielded = false; }
	public void Dispose()
	{
		if (disposed) return;
		Reset(); disposed = true;
		sceneEnvironment?.Dispose();
		foreach (var patch in timePatches) patch.Dispose();
		timePatches.Clear(); weatherHook?.Dispose(); weatherHook = null;
	}
}
