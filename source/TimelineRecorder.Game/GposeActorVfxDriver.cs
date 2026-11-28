using System;
using System.Text;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Vfx;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

public sealed class GposeActorVfxDriver : IActorVfxDriver, IDisposable
{
	private const string CreateActorVfxSignature = "E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 74 ?? 0F B6 57 ?? 48 8B C8 C0 EA";

	private readonly ISigScanner scanner;

	private readonly IClientState clientState;

	private readonly ITargetManager targetManager;

	private readonly IObjectTable objectTable;

	private readonly IPluginLog log;

	private unsafe delegate* unmanaged<byte*, GameObject*, GameObject*, float, byte, ushort, byte, VfxData*> createActorVfx;

	private bool initializationAttempted;

	public string Status { get; private set; } = "GPose VFX 事件播放尚未启用。";

	public bool IsGPosing => clientState.IsGPosing;

	public GposeActorVfxDriver(ISigScanner scanner, IClientState clientState, ITargetManager targetManager, IObjectTable objectTable, IPluginLog log)
	{
		this.scanner = scanner;
		this.clientState = clientState;
		this.targetManager = targetManager;
		this.objectTable = objectTable;
		this.log = log;
	}

	public unsafe bool TryPlay(ActorBinding binding, ActorVfxEventKeyframe frame)
	{
		if (!IsGPosing)
		{
			Status = "VFX 事件仅在 GPose 中播放。";
			return false;
		}
		if (string.IsNullOrWhiteSpace(frame.ResourcePath) || frame.ResourcePath.Contains('\0') || !frame.ResourcePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
		{
			Status = "VFX 事件需要有效的 .avfx 资源路径；数字 ID 仅作为标签。";
			return false;
		}
		if (!EnsureInitialized())
		{
			return false;
		}
		IGameObject gameObject = ResolveActor(binding);
		if (gameObject == null || gameObject.Address == IntPtr.Zero)
		{
			Status = "找不到 VFX 事件绑定的角色。";
			return false;
		}
		IGameObject gameObject2 = ((frame.TargetMode == ActorVfxTargetMode.CurrentTarget) ? targetManager.Target : gameObject);
		if (gameObject2 == null || gameObject2.Address == IntPtr.Zero)
		{
			gameObject2 = gameObject;
		}
		try
		{
			byte[] bytes = Encoding.UTF8.GetBytes(frame.ResourcePath + "\0");
			VfxData* ptr2;
			fixed (byte* ptr = bytes)
			{
				ptr2 = createActorVfx(ptr, (GameObject*)gameObject.Address, (GameObject*)gameObject2.Address, -1f, 0, 0, 0);
			}
			if (ptr2 == null)
			{
				Status = "VFX 创建失败：" + frame.ResourcePath;
				return false;
			}
			Status = ((frame.DisplayId == 0) ? ("已触发 VFX：" + frame.ResourcePath) : $"已触发 VFX #{frame.DisplayId}：{frame.ResourcePath}");
			return true;
		}
		catch (Exception ex)
		{
			Status = "VFX 播放失败：" + ex.GetType().Name;
			log.Warning(ex, "Failed to play actor VFX event.");
			return false;
		}
	}

	public void Reset()
	{
		Status = "VFX 事件触发状态已重置；已生成特效由游戏资源生命周期结束。";
	}

	public void Dispose()
	{
		Reset();
	}

	private unsafe bool EnsureInitialized()
	{
		if (createActorVfx != (delegate* unmanaged<byte*, GameObject*, GameObject*, float, byte, ushort, byte, VfxData*>)null)
		{
			return true;
		}
		if (initializationAttempted)
		{
			return false;
		}
		initializationAttempted = true;
		try
		{
			createActorVfx = (delegate* unmanaged<byte*, GameObject*, GameObject*, float, byte, ushort, byte, VfxData*>)scanner.ScanText("E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 74 ?? 0F B6 57 ?? 48 8B C8 C0 EA");
			Status = "GPose VFX 播放入口已就绪。";
			return createActorVfx != (delegate* unmanaged<byte*, GameObject*, GameObject*, float, byte, ushort, byte, VfxData*>)null;
		}
		catch (Exception exception)
		{
			Status = "当前客户端未找到 VFX 播放入口。";
			log.Warning(exception, "Actor VFX signature was not found.");
			return false;
		}
	}

	private IGameObject? ResolveActor(ActorBinding binding)
	{
		return ActorResolver.Resolve(binding, objectTable, targetManager.Target);
	}
}
