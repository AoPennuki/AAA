using System;
using System.Linq;

using Dalamud.Hooking;
using Dalamud.Utility.Signatures;

using FFXIVClientStructs.FFXIV.Client.System.Framework;

using Ktisis.Interface.Components.Environment.Editors;
using Ktisis.Interop.Hooking;
using Ktisis.Scene.Types;
using Ktisis.Structs.Env;

namespace Ktisis.Scene.Modules;

[Flags]
public enum EnvOverride {
	None = 0x000,
	TimeWeather = 0x001,
	SkyId = 0x002,
	Lighting = 0x04,
	Stars = 0x008,
	Fog = 0x010,
	Clouds = 0x020,
	Rain = 0x040,
	Dust = 0x080,
	Wind = 0x100,
	Housing = 0x200,
}

public interface IEnvModule : IHookModule {
	public EnvOverride Override { get; set; }
	
	public float Time { get; set; }
	public int Day { get; set; }
	public byte Weather { get; set; }
}

public class EnvModule : SceneModule, IEnvModule {
	public EnvModule(
		IHookMediator hook,
		ISceneManager scene,
		WaterEditor water
	) : base(hook, scene) {
		this._water = water;
	}

	private readonly WaterEditor _water;
	internal bool IsWaterFrozen => this._water.Frozen;
	internal bool TimelineEnvironment { get; private set; }
	private EnvState? _manualEnvironment;
	private (EnvOverride Channels, bool Water, byte Weather, float Seconds, int Day) _manualEdits;

	internal unsafe void SetTimelineEnvironment(bool active) {
		if (this.TimelineEnvironment == active) return;
		this.TimelineEnvironment = active;
		var environment = this.Scene.IsValid ? EnvManagerEx.Instance() : null;
		if (active) {
			this._manualEnvironment = environment == null ? null : environment->EnvState;
			this._manualEdits = (this.Override, this._water.Frozen, this.Weather, this.Time, this.Day);
		} else {
			(this.Override, this._water.Frozen, this.Weather, this.Time, this.Day) = this._manualEdits;
			if (environment != null && this._manualEnvironment is { } manual)
				this.ApplyState(&environment->EnvState, manual);
			this._manualEnvironment = null;
		}
	}

	internal void DisplayEdits(EnvOverride channels, bool freezeWater, bool displayClock, byte? weather, int? second, int? day) {
		var clock = displayClock
			? (weather.HasValue || second.HasValue ? EnvOverride.TimeWeather : EnvOverride.None)
			: this.Override & EnvOverride.TimeWeather;
		this.Override = channels | clock;
		this._water.Frozen = freezeWater;
		if (!displayClock) return;
		if (weather is { } selectedWeather) this.Weather = selectedWeather;
		if (second is { } secondOfDay) this.Time = secondOfDay;
		if (day is { } dayOfMonth) this.Day = dayOfMonth;
	}
	protected override bool OnInitialize() {
		this.EnableAll();
		return true;
	}
	
	// EnvState

	public EnvOverride Override { get; set; } = EnvOverride.None;

	public float Time { get; set; }
	public int Day { get; set; }

	public byte Weather { get; set; }

	private byte? _roomWeather;
	private int? _roomSeconds;
	private int? _roomDay;

	internal bool SetRoomWorld(byte? weather, int? seconds, int? day) {
		if (seconds is < 0 or >= 86400 || day is < 0 or > 31) return false;
		this._roomWeather = weather;
		this._roomSeconds = seconds;
		this._roomDay = day;
		return true;
	}
	
	private unsafe void ApplyState(EnvState* dest, EnvState state) {
		var flags = Enum.GetValues<EnvOverride>()
			.Where(flag => flag > EnvOverride.TimeWeather && this.Override.HasFlag(flag));

		foreach (var flag in flags) {
			switch (flag) {
				case EnvOverride.SkyId:
					dest->SkyId = state.SkyId;
					break;
				case EnvOverride.Lighting:
					dest->Lighting = state.Lighting;
					break;
				case EnvOverride.Stars:
					dest->Stars = state.Stars;
					break;
				case EnvOverride.Fog:
					dest->Fog = state.Fog;
					break;
				case EnvOverride.Clouds:
					dest->Clouds = state.Clouds;
					break;
				case EnvOverride.Rain:
					dest->Rain = state.Rain;
					break;
				case EnvOverride.Dust:
					dest->Dust = state.Dust;
					break;
				case EnvOverride.Wind:
					dest->Wind = state.Wind;
					break;
			}
		}
	}
	
	// Hooks
	
	private unsafe delegate nint EnvStateCopyDelegate(EnvState* dest, EnvState* src);
	private unsafe delegate nint EnvManagerUpdateDelegate(EnvManagerEx* env, float a2, float a3);
	private delegate void UpdateTimeDelegate(nint a1);
	private delegate nint UpdateWaterDelegate(nint a1);

	[Signature("E8 ?? ?? ?? ?? 49 3B F5 75 0D 80 7B 26 00", DetourName = nameof(EnvStateCopyDetour))]
	private Hook<EnvStateCopyDelegate> EnvStateCopyHook = null!;
	private unsafe nint EnvStateCopyDetour(EnvState* dest, EnvState* src) {
		EnvState? original = null;
		if (this.Scene.IsValid && !this.TimelineEnvironment && this.Override != 0)
			original = *dest;
		var exec = this.EnvStateCopyHook.Original(dest, src);
		if (original != null)
			this.ApplyState(dest, original.Value);
		return exec;
	}

	[Signature("40 53 48 83 EC 30 48 8B 05 ?? ?? ?? ?? 48 8B D9 0F 29 74 24 ??", DetourName = nameof(EnvUpdateDetour))]
	private Hook<EnvManagerUpdateDelegate> EnvUpdateHook = null!;
	private unsafe nint EnvUpdateDetour(EnvManagerEx* env, float a2, float a3) {
		if (this.Scene.IsValid) {
			bool locked = this.Override.HasFlag(EnvOverride.TimeWeather);
			if (this._roomSeconds is { } seconds) env->_base.DayTimeSeconds = seconds;
			else if (locked) env->_base.DayTimeSeconds = this.Time;
			if (this._roomWeather is { } weather) env->_base.ActiveWeather = weather;
			else if (locked) env->_base.ActiveWeather = this.Weather;
		}
		return this.EnvUpdateHook.Original(env, a2, a3);
	}

	[Signature("48 89 5C 24 ?? 57 48 83 EC 30 4C 8B 15 ?? ?? ?? ??", DetourName = nameof(UpdateTimeDetour))]
	private Hook<UpdateTimeDelegate> UpdateTimeHook = null!;
	private unsafe void UpdateTimeDetour(nint a1) {
		bool locked = this.Override.HasFlag(EnvOverride.TimeWeather);
		if (this.Scene.IsValid && (locked || this._roomSeconds.HasValue || this._roomDay.HasValue)) {
			var clientTime = &Framework.Instance()->ClientTime;
			var nativeTime = clientTime->EorzeaTime;
			long seconds = this._roomSeconds ?? (locked ? (long)this.Time : nativeTime % 86400L);
			long day = this._roomDay ?? (locked ? this.Day : nativeTime / 86400L);
			var currentTime = day * 86400L + seconds;
			clientTime->EorzeaTime = currentTime;
			clientTime->EorzeaTimeOverride = currentTime;
		}
		this.UpdateTimeHook.Original(a1);
	}

	[Signature("48 8B C4 48 89 58 18 57 48 81 EC ?? ?? ?? ?? 0F B6 B9 ?? ?? ?? ??", DetourName = nameof(UpdateWaterDetour))]
	private Hook<UpdateWaterDelegate> UpdateWaterHook = null!;
	private nint UpdateWaterDetour(nint a1) {
		if (!this.TimelineEnvironment && this._water.Frozen)
			return 0;
		return this.UpdateWaterHook.Original(a1);
	}
}
