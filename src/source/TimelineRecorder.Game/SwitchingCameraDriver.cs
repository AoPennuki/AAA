using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game.Camera.NativeControl;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class SwitchingCameraDriver : ICameraDriver, IInspectableCameraDriver, IDisposable
{
	private readonly ICameraDriver safeBackend;

	private readonly ICameraDriver experimentalBackend;

	private readonly IPluginLog log;

	private bool experimentalFailed;

	private string? fallbackReason;

	public bool UseSafeCameraBackend { get; set; } = true;

	public bool EnableExperimentalCameraHooks { get; set; }

	public bool IsUsingExperimentalBackend
	{
		get
		{
			if (!UseSafeCameraBackend && EnableExperimentalCameraHooks)
			{
				return !experimentalFailed;
			}
			return false;
		}
	}

	public bool IsAvailable => ActiveBackend.IsAvailable;

	public string Status
	{
		get
		{
			string text = (IsUsingExperimentalBackend ? "Experimental camera backend enabled: " : "Safe camera backend active: ");
			if (fallbackReason != null)
			{
				return text + ActiveBackend.Status + " Fallback: " + fallbackReason;
			}
			return text + ActiveBackend.Status;
		}
	}

	public bool IsFreeCameraEnabled
	{
		get
		{
			if (IsUsingExperimentalBackend)
			{
				return experimentalBackend.IsFreeCameraEnabled;
			}
			return false;
		}
	}

	private ICameraDriver ActiveBackend
	{
		get
		{
			if (!IsUsingExperimentalBackend)
			{
				return safeBackend;
			}
			return experimentalBackend;
		}
	}

	public SwitchingCameraDriver(ICameraDriver safeBackend, ICameraDriver experimentalBackend, IPluginLog log)
	{
		this.safeBackend = safeBackend;
		this.experimentalBackend = experimentalBackend;
		this.log = log;
	}

	public IReadOnlyList<CameraPointerDiagnostic> GetCameraPointerDiagnostics()
	{
		if (experimentalBackend is IInspectableCameraDriver inspectableCameraDriver)
		{
			return inspectableCameraDriver.GetCameraPointerDiagnostics();
		}
		return Array.Empty<CameraPointerDiagnostic>();
	}

	public NativeCameraSnapshot GetCameraSnapshot()
	{
		if (experimentalBackend is IInspectableCameraDriver inspectableCameraDriver)
		{
			return inspectableCameraDriver.GetCameraSnapshot();
		}
		return NativeCameraSnapshot.Unavailable("当前相机后端没有原生相机诊断快照。");
	}

	public bool TryRead(out CameraKeyframe frame)
	{
		if (!IsUsingExperimentalBackend)
		{
			return safeBackend.TryRead(out frame);
		}
		try
		{
			return experimentalBackend.TryRead(out frame);
		}
		catch (Exception ex)
		{
			FailExperimental(ex, "Experimental camera backend read failed.");
			return safeBackend.TryRead(out frame);
		}
	}

	public bool TryApply(CameraKeyframe frame)
	{
		if (!IsUsingExperimentalBackend)
		{
			return safeBackend.TryApply(frame);
		}
		try
		{
			if (experimentalBackend.TryApply(frame))
			{
				return true;
			}
			FailExperimental(new InvalidOperationException(experimentalBackend.Status), "Experimental camera backend apply failed.");
			return false;
		}
		catch (Exception ex)
		{
			FailExperimental(ex, "Experimental camera backend apply threw.");
			return false;
		}
	}

	public bool TryPreview(CameraKeyframe frame)
	{
		if (!IsUsingExperimentalBackend)
		{
			return safeBackend.TryPreview(frame);
		}
		try
		{
			if (experimentalBackend.TryPreview(frame))
			{
				return true;
			}
			FailExperimental(new InvalidOperationException(experimentalBackend.Status), "Experimental camera backend preview failed.");
			return false;
		}
		catch (Exception ex)
		{
			FailExperimental(ex, "Experimental camera backend preview threw.");
			return false;
		}
	}

	public bool TrySetManualFrame(CameraKeyframe frame)
	{
		if (!IsUsingExperimentalBackend) return safeBackend.TrySetManualFrame(frame);
		return TryExperimental(driver => driver.TrySetManualFrame(frame));
	}

	public bool TryRestoreDefaults()
	{
		// A defaults reset must reach the native camera even in read-only mode.
		return TryExperimental(driver => driver.TryRestoreDefaults());
	}

	public bool SetFreeCameraCharacterLock(bool enabled) =>
		experimentalBackend.SetFreeCameraCharacterLock(enabled);

	public bool IsFocusTargetViewEnabled => experimentalBackend.IsFocusTargetViewEnabled;

	public bool SetFocusTargetView(bool enabled) => experimentalBackend.SetFocusTargetView(enabled);

	public void SetFreeCameraEnabled(bool enabled)
	{
		if (!enabled)
		{
			TryExperimental(driver => driver.SetFreeCameraEnabled(false));
			return;
		}
		if (!IsUsingExperimentalBackend)
		{
			safeBackend.SetFreeCameraEnabled(enabled);
			return;
		}
		TryExperimental((ICameraDriver x) =>
		{
			x.SetFreeCameraEnabled(enabled);
		});
	}

	public void UpdateFreeCamera(float deltaSeconds)
	{
		if (IsUsingExperimentalBackend)
		{
			TryExperimental((ICameraDriver x) =>
			{
				x.UpdateFreeCamera(deltaSeconds);
			});
		}
	}

	public void StopPlayback()
	{
		try { safeBackend.StopPlayback(); }
		finally
		{
			try { experimentalBackend.StopPlayback(); }
			catch (Exception ex) { FailExperimental(ex, "Experimental camera backend failed while stopping playback."); }
		}
	}

	public void Dispose()
	{
		StopPlayback();
		if (experimentalBackend is IDisposable disposable)
		{
			try
			{
				disposable.Dispose();
			}
			catch (Exception exception)
			{
				log.Warning(exception, "Experimental camera backend dispose failed.");
			}
		}
	}

	public void ResetExperimentalFailure()
	{
		experimentalFailed = false;
		fallbackReason = null;
	}

	private bool TryExperimental(Func<ICameraDriver, bool> action)
	{
		try
		{
			return action(experimentalBackend);
		}
		catch (Exception ex)
		{
			FailExperimental(ex, "Experimental camera backend call failed.");
			return false;
		}
	}

	private void TryExperimental(Action<ICameraDriver> action)
	{
		try
		{
			action(experimentalBackend);
		}
		catch (Exception ex)
		{
			FailExperimental(ex, "Experimental camera backend call failed.");
		}
	}

	private void FailExperimental(Exception ex, string message)
	{
		experimentalFailed = true;
		UseSafeCameraBackend = true;
		EnableExperimentalCameraHooks = false;
		fallbackReason = ex.Message;
		log.Warning(ex, message);
		try
		{
			experimentalBackend.SetFreeCameraEnabled(enabled: false);
			experimentalBackend.StopPlayback();
		}
		catch
		{
		}
	}
}
