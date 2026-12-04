extern alias AaaKtisis;
using System;
using System.IO;
using Aaa.MapStageP1;
using Aaa.MapStageRebuild;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Game.Camera.NativeControl;
using TimelineRecorder.Recording;
using TimelineRecorder.Mirror;
using TimelineRecorder.Ui;

namespace TimelineRecorder;

#if AAA_HMAPSYNC_IMMEDIATE_STAGE_QA
public sealed class Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IFramework framework,
	IGameInteropProvider gameInteropProvider, ISigScanner sigScanner, IClientState clientState, ITargetManager targetManager,
	IObjectTable objectTable, IGameConfig gameConfig, ITextureProvider textureProvider, IDataManager dataManager,
	IPluginLog log, ICondition condition, INotificationManager notifications) : IAsyncDalamudPlugin
{
	internal const string BuildVersion = PluginRuntime.BuildVersion;
	internal const string ProductName = PluginRuntime.ProductName;
	internal const string DisplayVersion = PluginRuntime.DisplayVersion;
	internal static bool BoneEditingVisible => PluginRuntime.BoneEditingVisible;
	private PluginRuntime? runtime;

	public System.Threading.Tasks.Task LoadAsync(System.Threading.CancellationToken cancellationToken) =>
		framework.RunOnFrameworkThread(() =>
		{
			cancellationToken.ThrowIfCancellationRequested();
			runtime = new PluginRuntime(pluginInterface, commandManager, framework, gameInteropProvider, sigScanner,
				clientState, targetManager, objectTable, gameConfig, textureProvider, dataManager, log, condition, notifications);
		});

	public System.Threading.Tasks.ValueTask DisposeAsync() =>
		System.Threading.Interlocked.Exchange(ref runtime, null)?.DisposeAsync() ?? default;
}

internal sealed class PluginRuntime
#else
public sealed class Plugin : IDalamudPlugin, IDisposable
#endif
{
	internal const string BuildVersion = "3.0.6.3";
	internal const string ProductName = "AAA-造物主";
	internal const string DisplayVersion = "R40 · " + BuildVersion;

#if HIDE_BONE_EDITING
	internal static bool BoneEditingVisible => false;
#else
	internal static bool BoneEditingVisible => true;
#endif

	private const string CommandName = "/tlrec";
	private const string VisibilityCommand = "/AAA";
	private const string LowercaseVisibilityCommand = "/aaa";

	private readonly IDalamudPluginInterface pluginInterface;

	private readonly ICommandManager commandManager;

	private readonly IFramework framework;

	private readonly IClientState clientState;
	private readonly ICondition condition;

	private readonly IPluginLog log;
	private AaaKtisis::Ktisis.Ktisis? ktisis;

	private readonly TimelineController controller;

	private readonly PluginWindow window;
	private readonly AaaStarRoomRuntime mirror;
	private readonly AaaMirrorRuntime relayMirror;
	private bool roomShutdownStarted;
	private readonly MirrorLoadedLayout mirrorLayout = new();
	private readonly MapStageRuntime mapStage;
#if AAA_EMBED_HMAPSYNC
	private readonly MapNativeStageQa nativeMapStages;
#endif

#if AAA_HMAPSYNC_IMMEDIATE_STAGE_QA
	internal PluginRuntime(
#else
	public Plugin(
#endif
		IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IFramework framework, IGameInteropProvider gameInteropProvider, ISigScanner sigScanner, IClientState clientState, ITargetManager targetManager, IObjectTable objectTable, IGameConfig gameConfig, ITextureProvider textureProvider, IDataManager dataManager, IPluginLog log, ICondition condition, INotificationManager notifications)
	{
		this.pluginInterface = pluginInterface;
		this.commandManager = commandManager;
		this.framework = framework;
		this.clientState = clientState;
		this.condition = condition;
		this.log = log;
		log.Information("AAA {Version} build {BuildId}", DisplayVersion, typeof(Plugin).Module.ModuleVersionId);
		Directory.CreateDirectory(this.pluginInterface.ConfigDirectory.FullName);
		UiText.Load(this.pluginInterface.ConfigDirectory.FullName, log);
		LocalReferenceData.Initialize(this.pluginInterface.ConfigDirectory.FullName, log);
		UiLayout.Initialize(this.pluginInterface.ConfigDirectory.FullName,log);
		Brio.Resources.GameDataProvider.Initialize(dataManager, this.pluginInterface.ConfigDirectory.FullName);
		Brio.UI.Controls.Stateless.ImBrio.Textures = textureProvider;
		SafeCameraBackend safeBackend = new SafeCameraBackend(log);
		var nativeCameraBackend = new AaaCameraDriver(gameInteropProvider, sigScanner, clientState, log, targetManager);
		SwitchingCameraDriver cameraDriver = new SwitchingCameraDriver(safeBackend, nativeCameraBackend, log);
		ActorRootDriver nativeDriver = new ActorRootDriver(targetManager, objectTable, log);
		BrioActorRootDriver brioDriver = new BrioActorRootDriver(pluginInterface, log);
		CompositeActorRootDriver actorDriver = new CompositeActorRootDriver(nativeDriver, brioDriver);
		ActorAnimationDriver actorAnimationDriver = new ActorAnimationDriver(targetManager, objectTable, log, sigScanner, gameInteropProvider);
		bool OpenEnvironment()
		{
			if (!framework.IsInFrameworkUpdateThread || !clientState.IsLoggedIn ||
				condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) return false;
			try
			{
				ktisis ??= new(log, notifications, pluginInterface);
				bool opened = ktisis.OpenEnvironment(controller.AddEnvironmentKeyAtCursor, controller.ObserveEnvironmentEditor);
				if (opened) controller.RefreshEnvironmentEditorDisplay();
				return opened;
			}
			catch (Exception error)
			{
				log.Warning(error, "AAA could not open the environment editor.");
				return false;
			}
		}
		bool IsKtisisPoseActive() => ktisis?.IsPosing == true;
		GposeActorGazeDriver actorGazeDriver = new GposeActorGazeDriver(sigScanner, clientState, targetManager, objectTable, log, gameInteropProvider,
            () => nativeCameraBackend.TryGetHeldPosition(out var position) ? position : ReadKtisisGazeCameraPosition(),
            IsKtisisPoseActive);

		GposeCameraDofDriver cameraDofDriver = new GposeCameraDofDriver(clientState, log, scanner: sigScanner, interop: gameInteropProvider);
        var sceneObjectDriver=new BrioSceneObjectDriver(clientState,objectTable,sigScanner,gameInteropProvider,log);
        sceneObjectDriver.ConfigureEtheirysMaterialPause(pluginInterface, dataManager);
        var actorVfxDriver = new OwnedActorVfxDriver(sceneObjectDriver,clientState,targetManager);
		controller = new TimelineController(cameraDriver, actorDriver, actorAnimationDriver, actorGazeDriver, cameraDofDriver, actorVfxDriver, this.pluginInterface.ConfigDirectory.FullName, log, new NativeEyeDriver(clientState, gameConfig, sigScanner, log, objectTable, targetManager), new AnamnesisWorldDriver(clientState, log, sigScanner, gameInteropProvider), new ActorParameterDriver(clientState, log, objectTable, targetManager, sigScanner, gameInteropProvider), new BrioActorSpawnDriver(clientState, objectTable, log), new BrioActorAppearanceDriver(clientState,objectTable,log,framework:framework,glamourer:new BrioGlamourerCompatibility(pluginInterface,log),scanner:sigScanner,interop:gameInteropProvider));
        controller.SetFreeCameraCharacterLock(UiLayout.Current.LockCharacterInFreeCamera);
		controller.ReadExternalWorld = () => ktisis?.ReadEnvironment() ?? default;
		controller.ApplyExternalWorld = (weather, second, day) => ktisis?.ApplyRoomWorld(weather, second, day) == true;
		controller.ReadEnvironmentEditorEdits = () => ktisis?.ReadEnvironmentEdits();
		controller.SetEnvironmentEditorPlayback = active => ktisis?.SetEnvironmentPlayback(active);
		controller.DisplayEnvironmentEditorEdits = (channels, water, displayClock, weather, second, day) =>
			ktisis?.DisplayEnvironmentEdits(channels, water, displayClock, weather, second, day);
        controller.AttachSceneObjectDriver(sceneObjectDriver);
        controller.AttachActorBoneDriver(new BrioActorBoneDriver(clientState, objectTable, sigScanner, gameInteropProvider, log));
        controller.AttachActorSceneBindings(clientState, objectTable, targetManager);
		ISharedImmediateTexture fromManifestResource = textureProvider.GetFromManifestResource(typeof(Plugin).Assembly, "TimelineRecorder.Assets.kofi_symbol.png");
		mirror = new AaaStarRoomRuntime(controller, log,
			pluginInterface.AssemblyLocation.DirectoryName ?? throw new InvalidOperationException("AAA runtime directory is unavailable."));
		mirror.SetOwnRootDisplay(UiLayout.Current.OwnMirrorDisplay);
		relayMirror = new AaaMirrorRuntime(controller, log, () => objectTable.LocalPlayer?.Name.TextValue,
			localPlayer: controller.ReadMirrorPlayerBinding,
			selectedGameTarget: () => targetManager.Target is Dalamud.Game.ClientState.Objects.Types.ICharacter target
				? ActorResolver.Snapshot(target) : null);
		relayMirror.SetAutoRemoveDespawnedActors(UiLayout.Current.AutoRemoveDespawnedRoomActors);
		mapStage = new MapStageRuntime(framework, log);
#if AAA_EMBED_HMAPSYNC
		HMSync.Services.ZoneLoadService? sceneLoader = null;
#if AAA_HMAPSYNC_IMMEDIATE_STAGE_QA
		sceneLoader = new HMSync.Services.ZoneLoadService(objectTable, log, sigScanner, gameInteropProvider, framework, dataManager);
#endif
		nativeMapStages = new MapNativeStageQa(sceneLoader, dataManager, log, PrepareNativeStageLoad);
#endif
		window = new PluginWindow(controller, fromManifestResource)
		{
			ActorMirror = mirror,
			RelayMirror = relayMirror,
			MapStage = mapStage,
			OpenExternalEnvironment = OpenEnvironment,
#if AAA_EMBED_HMAPSYNC
			NativeMapStages = nativeMapStages,
#endif
		};
		nativeCameraBackend.OwnsViewportDrag = () => window.OwnsFreeCameraDrag;
		nativeCameraBackend.AllowsViewportWheel = () => window.AllowsFreeCameraWheel;
		this.framework.Update += OnFrameworkUpdate;
		this.clientState.TerritoryChanged += OnTerritoryChanged;
		this.clientState.Logout += OnLogout;
		this.pluginInterface.UiBuilder.Draw += OnDraw;
		this.pluginInterface.UiBuilder.HideUi += window.OnHostUiHidden;
		this.pluginInterface.UiBuilder.OpenMainUi += window.Toggle;
		this.pluginInterface.UiBuilder.OpenConfigUi += window.Toggle;
		this.commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
		{
			HelpMessage = UiText.T("打开 AAA-造物主。", "Open AAA Creator."),
			ShowInHelp = true
		});
		this.commandManager.AddHandler(VisibilityCommand, new CommandInfo(OnVisibilityCommand)
		{
			HelpMessage = UiText.T("/AAA on 打开面板，/AAA off 关闭面板。", "/AAA on opens the panel. /AAA off hides it."),
			ShowInHelp = true
		});
		this.commandManager.AddHandler(LowercaseVisibilityCommand, new CommandInfo(OnVisibilityCommand) { ShowInHelp = false });
		Brio.Resources.GameDataProvider.Instance.StartWorldIndex();
	}

	// Ktisis GameCameraEx.GetActive / Position (offset 0x60), used for gaze
	// targets. The scene camera is a separate object and can lag this value.
	private static unsafe System.Numerics.Vector3? ReadKtisisGazeCameraPosition()
	{
		var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
		if (manager == null) return null;
		var camera = manager->GetActiveCamera();
		return camera == null ? null : *(System.Numerics.Vector3*)((byte*)camera + 0x60);
	}

	private void DetachCallbacks()
	{
		Brio.Resources.GameDataProvider.Instance.StopWorldIndex();
		commandManager.RemoveHandler(LowercaseVisibilityCommand);
		commandManager.RemoveHandler(VisibilityCommand);
		commandManager.RemoveHandler(CommandName);
		pluginInterface.UiBuilder.OpenConfigUi -= window.Toggle;
		pluginInterface.UiBuilder.OpenMainUi -= window.Toggle;
		pluginInterface.UiBuilder.Draw -= OnDraw;
		pluginInterface.UiBuilder.HideUi -= window.OnHostUiHidden;
		framework.Update -= OnFrameworkUpdate;
		clientState.TerritoryChanged -= OnTerritoryChanged;
		clientState.Logout -= OnLogout;
	}

#if AAA_HMAPSYNC_IMMEDIATE_STAGE_QA
	public async System.Threading.Tasks.ValueTask DisposeAsync()
	{
		try
		{
			if (framework.IsFrameworkUnloading) DetachCallbacks();
			else
			{
				await framework.RunOnFrameworkThread(() =>
				{
					DetachCallbacks();
					ShutdownRoomsOnFramework();
				}).ConfigureAwait(false);
				try
				{
					await System.Threading.Tasks.Task.WhenAll(relayMirror.ShutdownCompletion, mirror.ShutdownCompletion)
						.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
				}
				catch (Exception error)
				{
					log.Warning(error, "AAA room transport cleanup did not finish normally before map restoration.");
				}
				await nativeMapStages.RestoreForUnloadAsync(framework, () => clientState.IsLoggedIn &&
					!condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51]
					? new(clientState.TerritoryType, clientState.MapId, clientState.IsGPosing) : null,
					PrepareNativeStageLoad).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (framework.IsFrameworkUnloading) { }
		finally
		{
			void ReleaseAll()
			{
				try { ReleaseRuntime(); }
				finally { controller.Dispose(); }
			}
			if (framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading) ReleaseAll();
			else await framework.RunOnFrameworkThread(ReleaseAll).ConfigureAwait(false);
		}
	}
#else
	public void Dispose()
	{
		DetachCallbacks();
		try
		{
			if (framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading) ReleaseRuntime();
			else framework.RunOnFrameworkThread(ReleaseRuntime).GetAwaiter().GetResult();
		}
		finally { controller.Dispose(); }
	}
#endif

	private void ShutdownRoomsOnFramework()
	{
		if (roomShutdownStarted) return;
		roomShutdownStarted = true;
		try { relayMirror.ShutdownOnFramework(); }
		finally { mirror.ShutdownOnFramework(); }
	}

	private void ReleaseRuntime()
	{
		ktisis?.Dispose();
		ktisis = null;
		try { ShutdownRoomsOnFramework(); }
		finally
		{
			try
			{
#if AAA_EMBED_HMAPSYNC
				nativeMapStages.Dispose();
#endif
			}
			finally
			{
				if (!mapStage.Restore()) log.Warning("AAA could not confirm map stage restoration during unload.");
			}
		}
	}

	private void OnTerritoryChanged(uint territory)
	{
		ReleaseScenePlayback();
	}

	private void OnLogout(int type, int code)
	{
#if AAA_EMBED_HMAPSYNC
		nativeMapStages.Reset();
#endif
		mirror.Leave();
		relayMirror.Leave();
		ReleaseScenePlayback();
	}

	private bool ReleaseScenePlayback()
	{
		try
		{
			controller.LocalMapLayers.Invalidate();
			controller.InvalidateLoadedMapLayers();
			controller.StopForSceneChange();
			return true;
		}
		catch (Exception exception)
		{
			log.Warning(exception, "Releasing timeline playback during a scene change failed.");
			return false;
		}
	}

#if AAA_EMBED_HMAPSYNC
	private bool PrepareNativeStageLoad()
	{
		return !relayMirror.NeedsLayout && relayMirror.ShutdownCompletion.IsCompleted &&
			!mirror.NeedsLayout && mirror.ShutdownCompletion.IsCompleted &&
			mapStage.ReleaseForNativeSceneLoad() && ReleaseScenePlayback();
	}
#endif

	private void OnVisibilityCommand(string command, string arguments)
	{
		var mode = arguments.Trim();
		if (mode.Equals("on", StringComparison.OrdinalIgnoreCase))
			window.SetInterfaceVisible(true);
		else if (mode.Equals("off", StringComparison.OrdinalIgnoreCase))
			window.SetInterfaceVisible(false);
	}

	private void OnCommand(string command, string arguments)
	{
		if (arguments.Trim().Equals("camtrace", StringComparison.OrdinalIgnoreCase))
		{
			if (!AaaCameraTrace.Enabled)
			{
				AaaCameraTrace.Start();
				log.Information("AAA camera trace started");
			}
			else
			{
				var path = Path.Combine(pluginInterface.ConfigDirectory.FullName, $"camera-trace-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.csv");
				try { log.Information("AAA camera trace wrote {Count} samples to {Path}", AaaCameraTrace.Stop(path), path); }
				catch (IOException error) { log.Warning(error, "AAA camera trace could not be saved"); }
			}
			return;
		}
		if (arguments.Trim().Equals("mirrortrace", StringComparison.OrdinalIgnoreCase))
		{
			mirror.TraceOwnRoot = !mirror.TraceOwnRoot;
			log.Information("AAA own mirror root trace {Enabled}", mirror.TraceOwnRoot);
			return;
		}
		if (arguments.Trim().Equals("iktrace", StringComparison.OrdinalIgnoreCase))
		{
			window.TraceBoneIkDrag = !window.TraceBoneIkDrag;
			log.Information("AAA IK viewport trace {Enabled}", window.TraceBoneIkDrag);
			return;
		}
		window.Toggle();
	}

	private void OnDraw()
	{
		if (!AaaCameraTrace.Enabled)
		{
			window.Draw();
			return;
		}
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		try { window.Draw(); }
		finally
		{
			AaaCameraTrace.Record(AaaCameraTrace.Stage.UiDraw, start,
				a: (float)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds);
		}
	}

	private void OnFrameworkUpdate(IFramework framework)
	{
		try
		{
			float elapsed = (float)framework.UpdateDelta.TotalSeconds;
			AaaCameraTrace.Record(AaaCameraTrace.Stage.Framework, a: elapsed);
			if (window.HostUiHidden)
			{
				bool focused = controller.IsCameraFreeCamEnabled && clientState.IsLoggedIn &&
					!condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] &&
					!pluginInterface.UiBuilder.CutsceneActive && DirectorInput.IsGameForeground();
				window.RouteHiddenFreeCameraInput(focused,
					focused && (DirectorInput.IsNativeKeyDown(0x01) || DirectorInput.IsNativeKeyDown(0x02)),
					focused && DirectorInput.IsGameTextInputActive(), focused && DirectorInput.IsGamePointerOnUi());
			}
			controller.Update(elapsed);
		}
		catch (Exception exception)
		{
			log.Error(exception, "AAA 动画批发更新时间轴失败。");
			try
			{
				controller.StopAllAndResetActorState();
			}
			catch (Exception exception2)
			{
				log.Error(exception2, "AAA 动画批发应急释放相机和角色状态失败。");
			}
		}
		bool loading = !clientState.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
#if !HIDE_MAP_TOOLS
		LoadedMapLayers.Scene? activeMap = loading ? null : new(clientState.TerritoryType, clientState.MapId, clientState.IsGPosing);
		try { mapStage.Advance(activeMap); }
		catch (Exception exception) { log.Error(exception, "AAA map stage update failed."); }
#if AAA_EMBED_HMAPSYNC
		try { nativeMapStages.Advance(activeMap); }
		catch (Exception exception) { log.Error(exception, "AAA HMapSync stage update failed."); }
#endif
		try { controller.UpdateLoadedMapLayers(loading, clientState.TerritoryType, clientState.MapId, clientState.IsGPosing); }
		catch (Exception exception) { log.Debug(exception, "Reading loaded AAA map layers failed."); }
#endif
		try { controller.UpdateIndoorFurnitureCopy(loading); }
		catch (Exception exception) { log.Debug(exception, "Copying AAA indoor furniture failed."); }
		try
		{
			var layout = mirror.NeedsLayout || relayMirror.NeedsLayout || controller.HasWaitingRoomPlacements ? mirrorLayout.Read(loading) : default;
			mirror.AdvanceWithLayout(layout, window.IsMirrorPoseMode, sceneReady: !loading);
			relayMirror.Advance(layout.Identity, window.IsMirrorPoseMode, layout.Readiness);
		}
		catch (Exception exception)
		{
			log.Error(exception, "AAA 角色镜像读取场景或更新失败。");
			mirror.ReleaseOnFramework();
			relayMirror.ReleaseOnFramework();
		}
	}
}
