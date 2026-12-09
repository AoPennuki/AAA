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
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Ui;

namespace TimelineRecorder;

public sealed class Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IFramework framework,
	IGameInteropProvider gameInteropProvider, ISigScanner sigScanner, IClientState clientState, ITargetManager targetManager,
	IObjectTable objectTable, IGameConfig gameConfig, ITextureProvider textureProvider, IDataManager dataManager,
	IPluginLog log, ICondition condition, INotificationManager notifications
	, IKeyState keyState, INamePlateGui namePlateGui
	) : IAsyncDalamudPlugin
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
				clientState, targetManager, objectTable, gameConfig, textureProvider, dataManager, log, condition, notifications
				, keyState, namePlateGui
				);
		});

	public System.Threading.Tasks.ValueTask DisposeAsync() =>
		System.Threading.Interlocked.Exchange(ref runtime, null)?.DisposeAsync() ?? default;
}

internal sealed class PluginRuntime
{
	internal const string BuildVersion = "3.0.6.6";
	internal const string ProductName = "AAA-造物主";
	internal const string DisplayVersion = "R41 · " + BuildVersion;

	internal static bool BoneEditingVisible => true;

	private const string CommandName = "/tlrec";
	private const string VisibilityCommand = "/AAA";
	private const string LowercaseVisibilityCommand = "/aaa";
	private const string DutyReplayCommand = "/aaadutyreplay";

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
	private readonly NativeDutyLayerEvidence dutyLayerEvidence;
	private readonly NativeDutyReplay nativeDutyReplay;
	private bool roomShutdownStarted;
	private readonly MirrorLoadedLayout mirrorLayout = new();
	private readonly MapStageRuntime mapStage;
	private const string HyWorldCommand = "/aaaworld";
	private const string SpawnStressCommand = "/aaaspawnstress";
	private const string WorldPresetCommand = "/aaaworldpreset";
	private readonly Game.Hyperborea.HyLocalActorAccess hyAccess;
	private readonly Game.Hyperborea.HyWorldRuntime hyWorld;
	private readonly Game.Hyperborea.HyMotion hyMotion;
	private readonly Game.Hyperborea.HyMounts hyMounts;
	private readonly MapNativeStageQa nativeMapStages;

	internal PluginRuntime(
		IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IFramework framework, IGameInteropProvider gameInteropProvider, ISigScanner sigScanner, IClientState clientState, ITargetManager targetManager, IObjectTable objectTable, IGameConfig gameConfig, ITextureProvider textureProvider, IDataManager dataManager, IPluginLog log, ICondition condition, INotificationManager notifications
		, IKeyState keyState, INamePlateGui namePlateGui
		)
	{
		this.pluginInterface = pluginInterface;
		this.commandManager = commandManager;
		this.framework = framework;
		this.clientState = clientState;
		this.condition = condition;
		this.log = log;
		nativeDutyReplay = new(gameInteropProvider, sigScanner, log);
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
		bool OpenKtisis(bool environment, bool close = false)
		{
			if (!framework.IsInFrameworkUpdateThread || !clientState.IsLoggedIn && !hyAccess.CanWriteScene() ||
				condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) return false;
			try
			{
				if (close && ktisis == null) return true;
				ktisis ??= new(log, notifications, pluginInterface,
					() => hyWorld?.HasSceneIsolation == true);
				return environment ? ktisis.OpenEnvironment() : ktisis.OpenWorkspace(close);
			}
			catch (Exception error)
			{
				log.Warning(error, "AAA could not open the integrated Ktisis workspace.");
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
		hyAccess = new Game.Hyperborea.HyLocalActorAccess(framework, clientState, condition, objectTable,
			() => hyWorld?.CanControlActor == true, () => hyWorld?.HasSceneIsolation == true);
		var actorSpawnDriver = new BrioActorSpawnDriver(clientState, objectTable, log)
		{
			CanSampleDetachedLocalPlayer = hyAccess.CanWriteScene
		};
		var nativeRoomEntities = new LocalRoomEntityDriver(clientState, objectTable, condition, framework, dataManager, log, targetManager)
		{
			CanReadDetachedScene = hyAccess.CanWriteScene,
		};
		nativeRoomEntities.EnableRemotePresentation(gameInteropProvider);
		nativeRoomEntities.AttachRemoteNameplates(namePlateGui);
		nativeRoomEntities.ReleaseRemoteEffects = actorVfxDriver.ReleaseRemotePresentationEffects;
		actorGazeDriver.ReadReadyRemoteTarget = nativeRoomEntities.ReadReadyRemoteTarget;
		actorGazeDriver.OwnsNativeGazeTarget = nativeRoomEntities.OwnsNativeGazeTarget;
		var appearance = new BrioActorAppearanceDriver(clientState, objectTable, log, framework: framework,
			glamourer: new BrioGlamourerCompatibility(pluginInterface, log), scanner: sigScanner, interop: gameInteropProvider)
		{
			CanAccessDetachedActor = binding => hyAccess.CanWriteScene() && (nativeRoomEntities.Owns(binding) ||
				objectTable.LocalPlayer is { } player && ActorResolver.SameLifetime(binding, player)),
			ResolveAppearanceCarrier = nativeRoomEntities.ResolveAppearanceCarrier,
			UsesRemotePresentation = nativeRoomEntities.OwnsRemotePresentation,
		};
		nativeRoomEntities.IsRemoteAppearanceRedrawing = appearance.IsRedrawing;
		var parameters = new ActorParameterDriver(clientState, log, objectTable, targetManager, sigScanner, gameInteropProvider)
		{
			CanReadDetachedScene = hyAccess.CanWriteScene,
			ReadRemoteModelRevision = nativeRoomEntities.ReadRemoteModelRevision,
		};
		controller = new TimelineController(cameraDriver, actorDriver, actorAnimationDriver, actorGazeDriver, cameraDofDriver,
			actorVfxDriver, this.pluginInterface.ConfigDirectory.FullName, log,
			new NativeEyeDriver(clientState, gameConfig, sigScanner, log, objectTable, targetManager),
			new AnamnesisWorldDriver(clientState, log, sigScanner, gameInteropProvider), parameters, actorSpawnDriver, appearance);
		controller.LocalRoomEntities = nativeRoomEntities;
        nativeCameraBackend.ReadLocalObservation = controller.ReadLocalMirrorObservation;
        controller.LocalRoomEntities.ReleasePresentation = actorVfxDriver.ReleaseLocalTargetPreview;
        actorDriver.LocalRoomEntities = controller.LocalRoomEntities;
        controller.SetFreeCameraCharacterLock(UiLayout.Current.LockCharacterInFreeCamera);
		controller.ReadExternalWorld = () => ktisis?.ReadEnvironment() ?? default;
		controller.ReadExternalEnvironment = () => KtisisEnvironmentDriver.ReadEditorOverrides(ktisis?.ReadRoomEnvironmentEdits());
		controller.RestoreExternalEnvironment = () => ktisis?.RestoreRoomEnvironmentEdits();
		controller.ApplyExternalWorld = (weather, second, day) => ktisis?.ApplyRoomWorld(weather, second, day) == true;
        controller.AttachSceneObjectDriver(sceneObjectDriver);
		var nativeSceneVfx = new NativeSceneVfxCapture(sceneObjectDriver.ReadOwnedStaticVfxGraphics,
			sceneObjectDriver.ReadOwnedSceneGroups);
		controller.ReadNativeSceneVfx = take =>
		{
			if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) return null;
			if (!clientState.IsLoggedIn && !hyAccess.CanReadScene()) return null;
			return nativeSceneVfx.Read(take, includeModels: true);
		};
		controller.AttachActorBoneDriver(new BrioActorBoneDriver(clientState, objectTable, sigScanner, gameInteropProvider, log)
		{
			CanReadRemoteCarrier = controller.IsReadyRemoteCarrier,
			CanReadDetachedScene = hyAccess.CanWriteScene,
		});
        controller.AttachActorSceneBindings(clientState, objectTable, targetManager);
		ISharedImmediateTexture fromManifestResource = textureProvider.GetFromManifestResource(typeof(Plugin).Assembly, "TimelineRecorder.Assets.kofi_symbol.png");
		mirror = new AaaStarRoomRuntime(controller, log,
			pluginInterface.AssemblyLocation.DirectoryName ?? throw new InvalidOperationException("AAA runtime directory is unavailable."));
		mirror.SetOwnRootDisplay(UiLayout.Current.OwnMirrorDisplay);
		relayMirror = new AaaMirrorRuntime(controller, log, () => objectTable.LocalPlayer?.Name.TextValue,
			localPlayer: controller.ReadMirrorPlayerBinding);
		relayMirror.SetAutoRemoveDespawnedActors(UiLayout.Current.AutoRemoveDespawnedRoomActors);
		relayMirror.SetHostSpectatorsHidden(UiLayout.Current.HideDutySpectators);
		dutyLayerEvidence = new NativeDutyLayerEvidence(dataManager, log)
		{
			ReadOwnedVfxGraphics = sceneObjectDriver.ReadOwnedStaticVfxGraphics
		};
		relayMirror.CaptureDutyEffects = dutyLayerEvidence.Capture;
		relayMirror.ObserveDutyScheduler = dutyLayerEvidence.ObserveScheduler;
		relayMirror.ResetDutyScheduler = dutyLayerEvidence.ResetScheduler;
		mapStage = new MapStageRuntime(framework, log);
		hyMotion = new Game.Hyperborea.HyMotion(framework, hyAccess, gameInteropProvider, sigScanner, log, keyState,
			() => hyWorld?.CanControlActor == true,
			() => hyWorld?.CanControlActor == true,
			() => hyWorld?.MapVisitSerial ?? 0,
			() => controller.IsCameraFreeCamEnabled || controller.IsDirectorPlaying ||
				controller.IsActorPlaying || controller.IsActorAnimationPlaying || controller.IsMultiActorAnimationPlaying ||
				controller.IsActorWorkspacePlaying,
			() => window?.HyTextInputActive == true);
		hyMounts = new Game.Hyperborea.HyMounts(framework, hyAccess, dataManager,
			() => hyWorld?.Busy == true || controller.IsDirectorPlaying || controller.IsActorWorkspacePlaying);
		var hyIsolation = new Game.Hyperborea.HySceneIsolation(sigScanner, gameInteropProvider, log);
		hyWorld = new Game.Hyperborea.HyWorldRuntime(framework, clientState, objectTable, condition, dataManager,
			sigScanner, log, PrepareHyMapLoad, new(gameInteropProvider), hyIsolation);
		relayMirror.ApplyRoomDutyEffects = hyWorld.ApplyRoomDutyEffects;
		sceneObjectDriver.CanReadDetachedDutyScene = hyAccess.CanReadScene;
		var roomDutyVfx = new RoomDutyVfxPlayback(sceneObjectDriver);
		var roomSchedulerVfx = new RoomDutyVfxPlayback(sceneObjectDriver, scheduler: true);
		var publishedSceneVfx = new NativeSceneVfxCapture(sceneObjectDriver.ReadOwnedStaticVfxGraphics);
		relayMirror.ReadPublishedSceneVfx = visit =>
			publishedSceneVfx.Read(visit, AaaDutyVfx.Capacity, AaaDutyVfx.SchedulerCapacity);
		var localSceneVfx = new NativeSceneVfxCapture(sceneObjectDriver.ReadOwnedStaticVfxGraphics,
			sceneObjectDriver.ReadOwnedSceneGroups);
		var roomModels = new RoomNativeSceneModels(sceneObjectDriver, dataManager.FileExists);
		var publishedModels = new NativeSceneModels(sceneObjectDriver.ReadOwnedSceneGroups);
		relayMirror.ReadPublishedSceneModels = visit => hyAccess.CanReadScene()
			? roomModels.Capture(visit, publishedModels.Read(visit)) : null;
		relayMirror.ApplyRoomDutyVfx = (local, remote) =>
		{
			var native = local != null && remote != null && hyAccess.CanReadScene()
				? localSceneVfx.Read(remote.Effects.Visit, includeModels: remote.Effects.SceneModels is { Length: > 0 }) : null;
			long now = Environment.TickCount64;
			roomDutyVfx.Update(native?.Layout ?? 0, remote, native?.Placed, now);
			roomSchedulerVfx.Update(native?.Layout ?? 0, remote, native?.Scheduled, now, native?.Pulses);
			roomModels.Apply(remote?.Effects.Visit, remote?.Effects.SceneModels, native?.Models, now);
		};
		hyWorld.DutyLayers = dutyLayerEvidence;
		var sceneLoader = new HMSync.Services.ZoneLoadService(objectTable, log, sigScanner, gameInteropProvider, framework, dataManager);
		nativeMapStages = new MapNativeStageQa(sceneLoader, dataManager, log, PrepareNativeStageLoad,
			() => hyWorld.HasSceneIsolation);
		window = new PluginWindow(controller, fromManifestResource)
		{
			ActorMirror = mirror,
			RelayMirror = relayMirror,
			MapStage = mapStage,
			OpenExternalEnvironment = () => OpenKtisis(environment: true),
			OpenKtisisWorkspace = () => OpenKtisis(environment: false),
			HyWorld = new HyWorldPanel(hyWorld, hyMotion, hyMounts, textureProvider, nativeDutyReplay, arguments => RunDutyReplay(arguments, notifications)),
			NativeMapStages = nativeMapStages,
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
		this.commandManager.AddHandler(DutyReplayCommand, new CommandInfo((_, arguments) => RunDutyReplay(arguments, notifications))
		{
			HelpMessage = UiText.T("输入原生录像的完整路径，留空查看状态，输入 off 停止。",
				"Enter the full replay path, leave it blank for status, or enter off to stop.",
				"リプレイのフルパスを入力します。空欄で状態を表示し、off で停止します。")
		});
		this.commandManager.AddHandler("/aaaktisis", new CommandInfo((_, arguments) =>
		{
			if (!OpenKtisis(environment: false, close: arguments.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)))
				notifications.AddNotification(new() { Content = "Ktisis 工作区暂不可用，请确认地图已加载。", Type = NotificationType.Warning });
		}) { HelpMessage = "打开 Ktisis 工作区。/aaaktisis off 退出。" });
		this.commandManager.AddHandler("/aaanative", new CommandInfo((_, _) => window.ToggleNativeTests())
		{
			HelpMessage = "打开无需加入房间的原生载体测试。"
		});
		this.commandManager.AddHandler(HyWorldCommand, new CommandInfo((_, _) => window.OpenHyWorld())
		{
			HelpMessage = "打开自由世界地图面板。",
			ShowInHelp = true
		});
		this.commandManager.AddHandler(SpawnStressCommand, new CommandInfo((_, arguments) =>
		{
			int total = 240, step = 16;
			var parts = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length > 0 && int.TryParse(parts[0], out var parsedTotal)) total = parsedTotal;
			if (parts.Length > 1 && int.TryParse(parts[1], out var parsedStep)) step = parsedStep;
			var report = controller.RunSpawnStress(total, step);
			log.Info(report);
			notifications.AddNotification(new() { Content = "原生角色生成压力测试完成，结果已写入日志。", Type = NotificationType.Info });
		}) { HelpMessage = "生成/删除原生角色压力测试。/aaaspawnstress 240 16", ShowInHelp = true });
		this.commandManager.AddHandler(WorldPresetCommand, new CommandInfo((_, arguments) =>
		{
			var path = arguments.Trim().Trim('"');
			if (path.Length == 0)
			{
				notifications.AddNotification(new() { Content = "用法：/aaaworldpreset <输出路径>", Type = NotificationType.Warning });
				return;
			}
			var player = objectTable.LocalPlayer;
			var position = player?.Position ?? System.Numerics.Vector3.Zero;
			var rotation = player?.Rotation ?? 0f;
			var message = controller.ExportWorldPreset(path, (ushort)clientState.TerritoryType, position, rotation,
				clientState.TerritoryType.ToString(), typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "");
			log.Info(message);
			notifications.AddNotification(new() { Content = message, Type = NotificationType.Info });
		}) { HelpMessage = "导出无头房主世界预设。/aaaworldpreset D:\\preset.json", ShowInHelp = true });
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
		commandManager.RemoveHandler(DutyReplayCommand);
		commandManager.RemoveHandler("/aaaktisis");
		commandManager.RemoveHandler("/aaanative");
		commandManager.RemoveHandler(LowercaseVisibilityCommand);
		commandManager.RemoveHandler(VisibilityCommand);
		commandManager.RemoveHandler(CommandName);
		commandManager.RemoveHandler(HyWorldCommand);
		commandManager.RemoveHandler(SpawnStressCommand);
		commandManager.RemoveHandler(WorldPresetCommand);
		pluginInterface.UiBuilder.OpenConfigUi -= window.Toggle;
		pluginInterface.UiBuilder.OpenMainUi -= window.Toggle;
		pluginInterface.UiBuilder.Draw -= OnDraw;
		pluginInterface.UiBuilder.HideUi -= window.OnHostUiHidden;
		framework.Update -= OnFrameworkUpdate;
		clientState.TerritoryChanged -= OnTerritoryChanged;
		clientState.Logout -= OnLogout;
	}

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
				await nativeMapStages.RestoreForUnloadAsync(framework, ActiveMapScene,
					PrepareNativeStageLoad).ConfigureAwait(false);
				var restored = await framework.RunOnFrameworkThread(() =>
				{
					if (hyMotion.PrepareSceneChange()) hyMounts.RequestRestore();
					hyWorld.RequestReturn();
					return !hyWorld.HasVisit && !hyMounts.HasState;
				})
					.ConfigureAwait(false);
				long deadline = Environment.TickCount64 + 15_000;
				while (!restored && !framework.IsFrameworkUnloading && Environment.TickCount64 < deadline)
				{
					await System.Threading.Tasks.Task.Delay(30).ConfigureAwait(false);
					restored = await framework.RunOnFrameworkThread(() =>
					{
						if (hyMotion.PrepareSceneChange()) hyMounts.RequestRestore();
						hyMounts.Advance();
						hyWorld.Advance();
						return !hyWorld.HasVisit && !hyMounts.HasState;
					})
						.ConfigureAwait(false);
				}
				if (!restored) log.Warning("AAA HY could not confirm original map or mount restoration during unload.");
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

	private void ShutdownRoomsOnFramework()
	{
		if (roomShutdownStarted) return;
		roomShutdownStarted = true;
		try { relayMirror.ShutdownOnFramework(); }
		finally { mirror.ShutdownOnFramework(); }
	}

	private void ReleaseRuntime()
	{
		nativeDutyReplay.Dispose();
		ktisis?.Dispose();
		ktisis = null;
		try { ShutdownRoomsOnFramework(); }
		finally
		{
			hyMotion.Dispose();
			hyWorld.Clear();
			hyWorld.Dispose();
			controller.LocalRoomEntities?.Dispose();
			try
			{
				nativeMapStages.Dispose();
			}
			finally
			{
				if (!mapStage.Restore()) log.Warning("AAA could not confirm map stage restoration during unload.");
			}
		}
	}

	private void RunDutyReplay(string arguments, INotificationManager notifications) =>
		_ = framework.RunOnFrameworkThread(() =>
		{
			string input = arguments.Trim().Trim('"');
			try
			{
				if (input.Equals("off", StringComparison.OrdinalIgnoreCase)) nativeDutyReplay.Stop();
				else if (input.Length != 0) nativeDutyReplay.LoadReplay(input);
				notifications.AddNotification(new() { Content = nativeDutyReplay.Status, Type = NotificationType.Info });
			}
			catch (Exception error)
			{
				log.Warning(error, "AAA could not open native duty-replay input.");
				notifications.AddNotification(new() { Content = error.Message, Type = NotificationType.Warning });
			}
		});

	private void OnTerritoryChanged(uint territory)
	{
		controller.LocalRoomEntities?.InvalidateScene();
		hyMotion.Stop();
		hyMounts.Forget();
		ReleaseScenePlayback();
	}

	private void OnLogout(int type, int code)
	{
		nativeDutyReplay.Stop();
		controller.LocalRoomEntities?.InvalidateScene();
		hyWorld.Clear();
		hyWorld.ReleaseAfterLogout();
		hyMotion.Stop();
		hyMounts.Forget();

		nativeMapStages.Reset();
		mirror.Leave();
		relayMirror.Leave();
		ReleaseScenePlayback();
	}

	private bool PrepareHyMapLoad()
	{
		if (!nativeMapStages.ReleaseForTravel()) return false;
		if (!hyMotion.PrepareSceneChange()) return false;
		hyMounts.RequestRestore();
		if (hyMounts.HasState || !mapStage.ReleaseForNativeSceneLoad()) return false;
		AdvanceRoomConnections(loading: true);
		return ReleaseScenePlayback() && controller.LocalRoomEntities?.ReleaseForSceneLoad() != false;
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

	private bool PrepareNativeStageLoad()
	{
		if (!hyWorld.HasSceneIsolation || !hyMotion.PrepareSceneChange()) return false;
		hyMounts.RequestRestore();
		if (hyMounts.HasState || !mapStage.ReleaseForNativeSceneLoad()) return false;
		AdvanceRoomConnections(loading: true);
		return ReleaseScenePlayback() && controller.LocalRoomEntities?.ReleaseForSceneLoad() != false;
	}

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
		if (hyWorld.Busy || nativeMapStages.IsTransitioning)
		{
			window.HyWorld?.Draw();
			return;
		}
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
			hyMounts.Advance();
			hyMotion.Advance();
		}
		catch (Exception ex)
		{
			log.Error(ex, "AAA HY free action update failed.");
			hyMotion.Stop();
			hyMounts.RequestRestore();
		}
		var activeMap = ActiveMapScene();
		try { nativeMapStages.Advance(activeMap); }
		catch (Exception exception) { log.Error(exception, "AAA HMapSync stage update failed."); }
		try
		{
			hyWorld.TrackRoomArea(relayMirror.ActiveRoomId);
			hyWorld.Advance();
		}
		catch (Exception ex)
		{
			log.Error(ex, "AAA HY failed while checking the native scene.");
			hyWorld.RequestReturn();
			AdvanceRoomConnections(loading: true);
			return;
		}
		if (hyWorld.Busy)
		{
			AdvanceRoomConnections(loading: true);
			return;
		}
		try
		{
			controller.UpdateLocalRoomEntities(UiLayout.Current.ShowVirtualActorOutline, UiLayout.Current.ClickModelToGaze);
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
		try { mapStage.Advance(activeMap); }
		catch (Exception exception) { log.Error(exception, "AAA map stage update failed."); }
		try { controller.UpdateLoadedMapLayers(loading, activeMap?.Territory ?? clientState.TerritoryType, clientState.MapId, clientState.IsGPosing); }
		catch (Exception exception) { log.Debug(exception, "Reading loaded AAA map layers failed."); }
		try { controller.UpdateIndoorFurnitureCopy(loading); }
		catch (Exception exception) { log.Debug(exception, "Copying AAA indoor furniture failed."); }
		if (loading && !clientState.IsLoggedIn && !condition[ConditionFlag.BetweenAreas] &&
            !condition[ConditionFlag.BetweenAreas51] && hyAccess.CanReadScene()) loading = false;
		AdvanceRoomConnections(loading);
	}

	private LoadedMapLayers.Scene? ActiveMapScene() =>
		(!clientState.IsLoggedIn && !hyAccess.CanReadScene()) ||
		condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]
			? null : new(hyWorld.HasVisit ? hyWorld.Destination?.Id ?? clientState.TerritoryType : clientState.TerritoryType,
				clientState.MapId, clientState.IsGPosing);

	private void AdvanceRoomConnections(bool loading)
	{
		try
		{
			bool needsMirrorLayout = mirror.NeedsLayout || relayMirror.NeedsLayout || controller.SceneObjects.Count != 0 ||
				controller.HasWaitingRoomPlacements;
			var layout = needsMirrorLayout ? mirrorLayout.Read(loading) : default;
			controller.UpdateSceneObjectLayout(layout.Identity, loading || needsMirrorLayout && layout.Identity == null);
			mirror.AdvanceWithLayout(layout, window.IsMirrorPoseMode, sceneReady: !loading);
			bool duty = !clientState.IsGPosing && (condition[ConditionFlag.BoundByDuty] ||
				condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95]);
			duty &= !hyWorld.HasVisit;
			relayMirror.Advance(layout.Identity, window.IsMirrorPoseMode, layout.Readiness,
				MirrorDutyScene.Read(layout, duty, clientState.TerritoryType), followedArea: hyWorld.RoomAreaView);
		}
		catch (Exception exception)
		{
			log.Error(exception, "AAA 角色镜像读取场景或更新失败。");
			mirror.ReleaseOnFramework();
			relayMirror.ReleaseOnFramework();
		}
	}
}
