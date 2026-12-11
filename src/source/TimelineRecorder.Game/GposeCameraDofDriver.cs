using System;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

/// <summary>Reads and writes the same live PostEffectManager state used by GPose.</summary>
public sealed unsafe class GposeCameraDofDriver : ICameraDofDriver
{
	private readonly IClientState clientState;
	private readonly IPluginLog log;
	private readonly Func<nint> getManager, getGraphics, getEnvironment;
	private readonly ISigScanner? scanner;
	private readonly IGameInteropProvider? interop;
	[UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void ApplyEnvironmentDelegate(nint source);
	private Hook<ApplyEnvironmentDelegate>? environmentHook;
	private bool hookAttempted, sourceObserved;
	private string? hookError;
	private SourceState lastSource;
	private readonly record struct SourceState(float FNumber, float FocusOverride, float EffectMask, byte Updated, byte Manual, byte Active);
	private volatile bool captured, yielded, disposed;
	private nint ownedManager, ownedGraphics;
	private bool ownedGpose;
	private NativeState original, lastWritten;
	private sealed record RenderOverride(NativeState State, nint Manager, nint Graphics);
	private volatile RenderOverride? renderOverride;
	private bool originalGraphicsEnabled, lastGraphicsEnabled;

	private readonly record struct NativeState(
		bool Enabled,
		bool UpdatedRendering,
		bool ManualFocus,
		bool FocusDistanceOverride,
		float NearFocusDistance,
		float FarFocusDistance,
		float FarBlurDistance,
		float NearBlurRate,
		float FarBlurRate,
		float EffectMaskRate,
		float FocusDistance,
		float FNumber);

	public string Status { get; private set; } = "场景景深轨道尚未启用。";
	public bool IsGPosing => clientState.IsGPosing;
	private bool HasScene => IsGPosing || clientState.IsLoggedIn;
	public bool IsAvailable => !disposed && HasScene && getManager() != 0 && getGraphics() != 0;
    private bool focusDistanceAvailable;
	public bool FocusDistanceAvailable { get => !disposed && HasScene && focusDistanceAvailable; private set => focusDistanceAvailable = value; }

	public GposeCameraDofDriver(IClientState clientState, IPluginLog log, Func<nint>? getManager = null, Func<nint>? getGraphics = null, ISigScanner? scanner = null, IGameInteropProvider? interop = null, Func<nint>? getEnvironment = null)
	{
		this.clientState = clientState;
		this.log = log;
		this.scanner = scanner;
		this.interop = interop;
		this.getManager = getManager ?? (() => (nint)PostEffectManager.Instance());
		this.getGraphics = getGraphics ?? (() => (nint)GraphicsConfig.Instance());
		this.getEnvironment = getEnvironment ?? (() => (nint)EnvManager.Instance());
	}

	private bool EnsureEnvironmentHook()
	{
		if (scanner == null || interop == null) return true; // injectable offline fixture
		if (environmentHook != null) return true;
		if (hookAttempted) { Status = hookError ?? "景深原生更新入口不可用。"; return false; }
		hookAttempted = true;
		try
		{
			nint update = scanner.ScanText("E8 ?? ?? ?? ?? 0F 28 05 ?? ?? ?? ?? 49 8D 57 10");
			if (update == 0) throw new InvalidOperationException("Native environment update was not found.");
			environmentHook = interop.HookFromAddress<ApplyEnvironmentDelegate>(update, EnvironmentDetour);
			environmentHook.Enable();
			return true;
		}
		catch (Exception ex)
		{
			environmentHook?.Dispose(); environmentHook = null;
			Status = hookError = "未能定位景深原生更新入口：" + ex.GetType().Name;
			log.Warning(ex, "Failed to initialize native depth-of-field update hook.");
			return false;
		}
	}

	// 7.58 client copies EnvManager+0x358 into PostEffectManager in this call.
	// Apply the selected timeline sample after the original update, so the
	// client cannot immediately overwrite it. Do not alter the environment.
	private void EnvironmentDetour(nint source)
	{
		try
		{
			environmentHook!.Original(source);
			ApplyAfterEnvironment(source);
		}
		catch (Exception ex) { log.Warning(ex, "Failed to update native depth-of-field after environment update."); }
	}

	private void ApplyAfterEnvironment(nint source)
	{
			if (!captured || yielded || disposed || !HasScene || source == 0) return;
			if (IsGPosing != ownedGpose) { captured = false; yielded = true; renderOverride = null; return; }
			nint env = getEnvironment();
			if (IsGPosing)
			{
				if (env == 0 || source != env + 0x358) return;
				var current = ReadSource(source);
				if (sourceObserved && !SameSource(current, lastSource))
				{
					yielded = true;
					Status = "检测到游戏景深参数变化，已让出景深控制。";
					return;
				}
				lastSource = current; sourceObserved = true;
			}
			// Ordinary scenes use the same post-effect update. Do not interpret
			// their source memory as GPose settings; reapply only our owned output.
			var currentOverride = renderOverride;
			if (currentOverride == null) return;
			if (getManager() != currentOverride.Manager || getGraphics() != currentOverride.Graphics) { yielded = true; return; }
			Write((PostEffectManager*)currentOverride.Manager, (GraphicsConfig*)currentOverride.Graphics, currentOverride.State);
	}

	private static SourceState ReadSource(nint source)
	{
		byte* p = (byte*)source;
		return new SourceState(*(float*)(p+0x30), *(float*)(p+0x34), *(float*)(p+0x38), p[0x3C], p[0x3D], p[0xFB]);
	}

	private static bool SameSourceValue(float a, float b) => a.Equals(b) || (float.IsFinite(a) && float.IsFinite(b) && Near(a,b));
	private static bool SameSource(SourceState a, SourceState b) =>
		SameSourceValue(a.FNumber, b.FNumber) && SameSourceValue(a.EffectMask, b.EffectMask) &&
		a.Manual == b.Manual && a.Active == b.Active &&
		(a.Manual == 0 || SameSourceValue(a.FocusOverride, b.FocusOverride));

	private bool TryGetNative(out PostEffectManager* manager, out GraphicsConfig* graphics)
	{
		manager = null;
		graphics = null;
		if (disposed || !HasScene)
		{
            FocusDistanceAvailable = false;
			Status = "当前没有可读取的场景景深参数。";
			return false;
		}
		manager = (PostEffectManager*)getManager();
		graphics = (GraphicsConfig*)getGraphics();
		if (manager == null || graphics == null)
		{
            FocusDistanceAvailable = false;
			manager = null;
			graphics = null;
			Status = "当前场景的景深后期管理器尚未就绪。";
			return false;
		}
		if (captured && (IsGPosing != ownedGpose || (nint)manager != ownedManager || (nint)graphics != ownedGraphics))
		{
			captured = false;
			yielded = true;
			renderOverride = null;
			Status = "GPose 景深管理器已更换；已释放旧对象控制权。";
		}
		return true;
	}

	private static NativeState Read(PostEffectManager* manager)
	{
		PostEffectDepthOfFieldParameters* d = &manager->DepthOfField;
		return new NativeState(
			(manager->Flags & PostEffectFlags.DepthOfField) != PostEffectFlags.None,
			d->UseUpdatedDepthOfField,
			d->UseManualDepthOfField,
			d->UseFocusDistanceOverride,
			d->NearFocusDistance,
			d->FarFocusDistance,
			d->FarBlurDistance,
			d->NearBlurRate,
			d->FarBlurRate,
			d->EffectMaskRate,
			d->FocusDistance,
			d->FNumber);
	}

	private void Observe(PostEffectManager* manager, GraphicsConfig* graphics)
	{
		if (!captured || yielded) return;
		// The environment copies fresh values into this render buffer every frame.
		// Once the hook owns output, that copy is not an external edit. The hook
		// separately reads the GPose source and detects edits to its controls.
		if (environmentHook != null) return;
		NativeState current = Read(manager);
		// Automatic focus changes every frame. It is game-owned unless the take
		// explicitly selected manual focus or focus-distance override.
		bool focusIsOwned = lastWritten.ManualFocus || lastWritten.FocusDistanceOverride;
		if (!SameExceptAutomaticFocus(current, lastWritten, focusIsOwned)
			|| graphics->DepthOfField != lastGraphicsEnabled)
		{
			yielded = true;
			Status = "检测到 GPose 或其他插件改写景深；已让出控制权以保留外部状态。";
		}
	}

	private static bool SameExceptAutomaticFocus(NativeState a, NativeState b, bool compareFocus)
	{
		return a.Enabled == b.Enabled
			&& a.UpdatedRendering == b.UpdatedRendering
			&& a.ManualFocus == b.ManualFocus
			&& a.FocusDistanceOverride == b.FocusDistanceOverride
			&& Near(a.NearFocusDistance, b.NearFocusDistance)
			&& Near(a.FarFocusDistance, b.FarFocusDistance)
			&& Near(a.FarBlurDistance, b.FarBlurDistance)
			&& Near(a.NearBlurRate, b.NearBlurRate)
			&& Near(a.FarBlurRate, b.FarBlurRate)
			&& Near(a.EffectMaskRate, b.EffectMaskRate)
			&& Near(a.FNumber, b.FNumber)
			&& (!compareFocus || Near(a.FocusDistance, b.FocusDistance));
	}

	private static bool Near(float a, float b) => Math.Abs(a - b) <= 0.0001f;

	public bool TryRead(out CameraDofKeyframe frame)
	{
		frame = new CameraDofKeyframe();
		if (!TryGetNative(out PostEffectManager* manager, out GraphicsConfig* graphics)) return false;
		try
		{
			Observe(manager, graphics);
			NativeState state = Read(manager);
            if (!IsFinite(state))
            {
                FocusDistanceAvailable = false;
                Status = "客户端景深参数无效；未读取或保存该状态。";
                return false;
            }
			frame.Enabled = state.Enabled;
			frame.UpdatedRendering = state.UpdatedRendering;
			frame.ManualFocus = state.ManualFocus;
			frame.FocusDistanceOverride = state.FocusDistanceOverride;
			frame.NearFocusDistance = state.NearFocusDistance;
			frame.FarFocusDistance = state.FarFocusDistance;
			frame.FarBlurDistance = state.FarBlurDistance;
			frame.NearBlurRate = state.NearBlurRate;
			frame.FarBlurRate = state.FarBlurRate;
			frame.EffectMaskRate = state.EffectMaskRate;
			frame.FocusDistance = state.FocusDistance;
			frame.FNumber = state.FNumber;
			FocusDistanceAvailable = state.ManualFocus || state.FocusDistanceOverride;
			Status = hookError != null ? "已读取景深，但写入入口不可用：" + hookError : yielded
				? "已读取游戏当前景深；原生景深控制已让给游戏或其他插件。"
				: IsGPosing?"已读取 GPose 原生景深：开关、手动对焦、效果、焦距与 F 值。":"已读取普通场景景深参数：开关、手动对焦、效果、焦距与 F 值。";
			return true;
		}
		catch (Exception ex)
		{
            FocusDistanceAvailable = false;
			Status = "读取 GPose 原生景深失败：" + ex.GetType().Name;
			log.Warning(ex, "Failed to read native GPose depth-of-field state.");
			return false;
		}
	}

	public void Update()
	{
        if (!HasScene) focusDistanceAvailable = false;
		if (!captured) return;
		if (!TryGetNative(out PostEffectManager* manager, out GraphicsConfig* graphics))
		{
			captured = false;
			yielded = true;
			return;
		}
		Observe(manager, graphics);
	}

	public bool TryApply(CameraDofKeyframe frame)
	{
		if (frame == null || !float.IsFinite(frame.FocusDistance) || frame.FocusDistance < 0 || frame.FocusDistance > 1000
			|| !FiniteOptional(frame.NearFocusDistance) || !FiniteOptional(frame.FarFocusDistance)
			|| !FiniteOptional(frame.FarBlurDistance) || !FiniteOptional(frame.NearBlurRate)
			|| !FiniteOptional(frame.FarBlurRate) || !FiniteOptional(frame.EffectMaskRate) || !FiniteOptional(frame.FNumber))
		{
			Status = "景深参数无效，未写入游戏。";
			return false;
		}
		if (!TryGetNative(out PostEffectManager* manager, out GraphicsConfig* graphics)) return false;
		if (!EnsureEnvironmentHook()) return false;
		try
		{
			Observe(manager, graphics);
			if (yielded)
			{
				// An explicit edit or playback sample takes control again using
				// the latest client state as its new restoration baseline.
				captured = false;
				yielded = false;
			}
			NativeState current = Read(manager);
			if (!captured)
			{
				original = current;
				originalGraphicsEnabled = graphics->DepthOfField;
				ownedManager = (nint)manager;
				ownedGraphics = (nint)graphics;
				ownedGpose = IsGPosing;
				nint environment = getEnvironment();
				sourceObserved = IsGPosing && environment != 0;
				if (sourceObserved) lastSource = ReadSource(environment + 0x358);
			}
			NativeState target = Merge(current, frame);
			Write(manager, graphics, target);
			lastWritten = target;
			lastGraphicsEnabled = target.Enabled;
			renderOverride = new RenderOverride(target, (nint)manager, (nint)graphics);
			captured = true;
			FocusDistanceAvailable = target.ManualFocus || target.FocusDistanceOverride;
			Status = "已写入当前场景的原生景深参数。";
			return true;
		}
		catch (Exception ex)
		{
			Status = "应用 GPose 原生景深失败：" + ex.GetType().Name;
			log.Warning(ex, "Failed to apply native GPose depth-of-field state.");
			return false;
		}
	}

	private static NativeState Merge(NativeState current, CameraDofKeyframe frame) => new(
		frame.Enabled,
		frame.UpdatedRendering ?? current.UpdatedRendering,
		frame.ReplayRecordedFocus || (frame.ManualFocus ?? current.ManualFocus),
		frame.ReplayRecordedFocus || (frame.FocusDistanceOverride ?? current.FocusDistanceOverride),
		Finite(frame.NearFocusDistance, current.NearFocusDistance),
		Finite(frame.FarFocusDistance, current.FarFocusDistance),
		Finite(frame.FarBlurDistance, current.FarBlurDistance),
		Finite(frame.NearBlurRate, current.NearBlurRate),
		Finite(frame.FarBlurRate, current.FarBlurRate),
		Finite(frame.EffectMaskRate, current.EffectMaskRate),
		frame.FocusDistance,
		Finite(frame.FNumber, current.FNumber));

	private static float Finite(float? value, float fallback) => value.HasValue && float.IsFinite(value.Value) ? value.Value : fallback;
	private static bool FiniteOptional(float? value) => !value.HasValue || float.IsFinite(value.Value);

	private static bool IsFinite(NativeState s) =>
		float.IsFinite(s.NearFocusDistance) && float.IsFinite(s.FarFocusDistance) && float.IsFinite(s.FarBlurDistance)
		&& float.IsFinite(s.NearBlurRate) && float.IsFinite(s.FarBlurRate) && float.IsFinite(s.EffectMaskRate)
		&& float.IsFinite(s.FocusDistance) && float.IsFinite(s.FNumber);

	private static void Write(PostEffectManager* manager, GraphicsConfig* graphics, NativeState s)
	{
		PostEffectDepthOfFieldParameters* d = &manager->DepthOfField;
		d->UseUpdatedDepthOfField = s.UpdatedRendering;
		d->UseManualDepthOfField = s.ManualFocus;
		d->UseFocusDistanceOverride = s.FocusDistanceOverride;
		d->NearFocusDistance = s.NearFocusDistance;
		d->FarFocusDistance = s.FarFocusDistance;
		d->FarBlurDistance = s.FarBlurDistance;
		d->NearBlurRate = s.NearBlurRate;
		d->FarBlurRate = s.FarBlurRate;
		d->EffectMaskRate = s.EffectMaskRate;
		if (s.ManualFocus || s.FocusDistanceOverride) d->FocusDistance = s.FocusDistance;
		d->FNumber = s.FNumber;
		if (s.Enabled) manager->Flags |= PostEffectFlags.DepthOfField;
		else manager->Flags &= ~PostEffectFlags.DepthOfField;
		graphics->DepthOfField = s.Enabled;
		graphics->UpdateFlags |= 1u;
	}

    public void SuspendPlayback()
    {
        // Stop owning the timeline output without restoring an earlier picture.
        renderOverride=null;captured=false;yielded=false;sourceObserved=false;
        ownedManager=ownedGraphics=0;
    }

	public void Reset()
	{
		renderOverride = null;
		if (!captured)
		{
			yielded = false;
			return;
		}
		try
		{
			if (!yielded && HasScene && IsGPosing == ownedGpose && getManager() == ownedManager && getGraphics() == ownedGraphics)
			{
				PostEffectManager* manager = (PostEffectManager*)ownedManager;
				GraphicsConfig* graphics = (GraphicsConfig*)ownedGraphics;
				Observe(manager, graphics);
				if (!yielded) Write(manager, graphics, original);
				if (!yielded) graphics->DepthOfField = originalGraphicsEnabled;
				if (!yielded) graphics->UpdateFlags |= 1u;
			}
			Status = yielded ? "已保留游戏或其他插件后来写入的景深状态。" : "原生景深控制已恢复并释放。";
		}
		catch (Exception ex) { log.Warning(ex, "Failed to restore native GPose depth of field."); }
		finally
		{
			captured = false;
			yielded = false;
			sourceObserved = false;
			ownedManager = ownedGraphics = 0;
		}
	}

	public void Dispose()
	{
		if (disposed) return;
		Reset();
		environmentHook?.Dispose(); environmentHook = null;
		disposed = true;
	}
}
