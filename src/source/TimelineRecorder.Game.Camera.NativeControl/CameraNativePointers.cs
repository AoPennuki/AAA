using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Math;

namespace TimelineRecorder.Game.Camera.NativeControl;

public sealed class CameraNativePointers
{
	private readonly IPluginLog log;

	public unsafe FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager* CameraManager { get; private set; }

	public unsafe FFXIVClientStructs.FFXIV.Client.Game.Camera* WorldCamera { get; private set; }

	public unsafe FFXIVClientStructs.FFXIV.Client.Game.Camera* ActiveCamera { get; private set; }

	public unsafe LobbyCamera* MenuCamera { get; private set; }

	public unsafe FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera* RenderCamera { get; private set; }

	public unsafe Framework* GameFramework { get; private set; }

	public unsafe bool HasCameraManager => CameraManager != null;

	public unsafe bool HasWorldCamera => WorldCamera != null;

	public unsafe bool HasActiveCamera => ActiveCamera != null;

	public unsafe bool HasMenuCamera => MenuCamera != null;

	public unsafe bool HasRenderCamera => RenderCamera != null;

	public unsafe bool HasFrameworkInputBuffers => GameFramework != null;

	public string LastValidationStatus { get; private set; } = "Camera native pointers not validated.";

	public CameraNativePointers(IPluginLog log)
	{
		this.log = log;
	}

	public unsafe bool Refresh()
	{
		try
		{
			CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
			GameFramework = Framework.Instance();
			WorldCamera = null;
			ActiveCamera = null;
			MenuCamera = null;
			RenderCamera = null;
			if (CameraManager != null)
			{
				WorldCamera = CameraManager->Camera;
				ActiveCamera = CameraManager->GetActiveCamera();
				MenuCamera = CameraManager->LobbyCamera;
			}
			FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager* ptr = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
			if (ptr != null)
			{
				RenderCamera = ptr->CurrentCamera;
			}
			LastValidationStatus = $"CameraManager:{Format(CameraManager)} WorldCamera:{Format(WorldCamera)} ActiveCamera:{Format(ActiveCamera)} MenuCamera:{Format(MenuCamera)} RenderCamera:{Format(RenderCamera)} FrameworkInput:{Format(GameFramework)}";
			return HasCameraManager && (HasActiveCamera || HasRenderCamera);
		}
		catch (Exception ex)
		{
			LastValidationStatus = "Camera native pointer validation failed: " + ex.GetType().Name;
			log.Debug(ex, "Camera native pointer validation failed.");
			return false;
		}
	}

	public unsafe FFXIVClientStructs.FFXIV.Client.Game.Camera* SelectGameCamera()
	{
		if (WorldCamera != null)
		{
			return WorldCamera;
		}
		return ActiveCamera;
	}

	public unsafe IReadOnlyList<CameraPointerDiagnostic> GetDiagnostics()
	{
		Refresh();
		return new _003C_003Ez__ReadOnlyArray<CameraPointerDiagnostic>(new CameraPointerDiagnostic[6]
		{
			CreateDiagnostic("CameraManager", CameraManager, "相机总入口", "FFXIVClientStructs Client.Game.Control.CameraManager.Instance()", "FFXIVClientStructs Common.CameraManager 提供 world/menu 相机入口。"),
			CreateDiagnostic("WorldCamera", WorldCamera, "大世界相机", "CameraManager->Camera", "登录后的游戏镜头通常来自 Common.CameraManager->worldCamera。"),
			CreateDiagnostic("ActiveCamera", ActiveCamera, "当前活动 GameCamera", "CameraManager->GetActiveCamera()", "用于确认当前实际更新的是 world/menu/其他相机。"),
			CreateDiagnostic("SceneCamera", RenderCamera, "渲染相机", "Client.Graphics.Scene.CameraManager.Instance()->CurrentCamera", "用于检查最终渲染层 Position / LookAtVector 是否存在。"),
			CreateDiagnostic("MenuCamera", MenuCamera, "标题/菜单相机", "CameraManager->LobbyCamera", "主菜单镜头由 menuCamera 提供。"),
			CreateDiagnostic("InputData", GameFramework, "输入系统入口", "Framework.Instance() input owner", "输入拦截通过 FFXIVClientStructs 的 InputManager 公共成员函数完成。")
		});
	}

	public unsafe NativeCameraSnapshot GetSnapshot()
	{
		if (!Refresh())
		{
			return NativeCameraSnapshot.Unavailable(LastValidationStatus);
		}
		return new NativeCameraSnapshot(HasCameraManager && (HasWorldCamera || HasActiveCamera || HasRenderCamera), LastValidationStatus, Format(CameraManager), Format(WorldCamera), Format(ActiveCamera), Format(MenuCamera), Format(RenderCamera), CreateGameSnapshot("WorldCamera", WorldCamera), CreateGameSnapshot("ActiveCamera", ActiveCamera), CreateSceneSnapshot("RenderCamera", RenderCamera));
	}

	private unsafe static string Format(void* pointer)
	{
		if (pointer != null)
		{
			nint num = (nint)pointer;
			return "0x" + ((IntPtr)num).ToString("X");
		}
		return "null";
	}

	private unsafe CameraPointerDiagnostic CreateDiagnostic(string name, void* pointer, string role, string source, string note)
	{
		nint vTableAddress = ReadVTableCandidate(pointer);
		return new CameraPointerDiagnostic(name, pointer != null, (nint)pointer, vTableAddress, role, source, note);
	}

	private unsafe NativeGameCameraSnapshot? CreateGameSnapshot(string name, FFXIVClientStructs.FFXIV.Client.Game.Camera* camera)
	{
		if (camera == null)
		{
			return null;
		}
		return new NativeGameCameraSnapshot(name, ToSystem(camera->SceneCamera.Position), ToSystem(camera->SceneCamera.LookAtVector), camera->DirH, camera->DirV, camera->FoV, camera->Distance, camera->InterpDistance, camera->MinDistance, camera->MaxDistance, camera->ShouldResetAngles);
	}

	private unsafe static NativeSceneCameraSnapshot? CreateSceneSnapshot(string name, FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera* camera)
	{
		if (camera == null)
		{
			return null;
		}
		return new NativeSceneCameraSnapshot(name, ToSystem(camera->Position), ToSystem(camera->LookAtVector), ToSystem(camera->Rotation));
	}

	private unsafe nint ReadVTableCandidate(void* pointer)
	{
		if (pointer == null)
		{
			return IntPtr.Zero;
		}
		try
		{
			return *(nint*)pointer;
		}
		catch (Exception exception)
		{
			log.Debug(exception, "Failed to read camera pointer vtable candidate.");
			return IntPtr.Zero;
		}
	}

	private static System.Numerics.Vector3 ToSystem(FFXIVClientStructs.FFXIV.Common.Math.Vector3 value)
	{
		return new System.Numerics.Vector3(value.X, value.Y, value.Z);
	}

	private static System.Numerics.Vector4 ToSystem(FFXIVClientStructs.FFXIV.Common.Math.Quaternion value)
	{
		return new System.Numerics.Vector4(value.X, value.Y, value.Z, value.W);
	}
}
