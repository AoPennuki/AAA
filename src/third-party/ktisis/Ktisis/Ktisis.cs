using System;
using System.Reflection;

using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.ImGuiNotification;

using Microsoft.Extensions.DependencyInjection;

using Ktisis.Core;
using Ktisis.Data.Config;
using Ktisis.Editor.Context;
using Ktisis.Editor.Context.Types;
using Ktisis.Interop.Ipc;
using Ktisis.Localization;
using Ktisis.Services.Plugin;

namespace Ktisis;

public sealed class Ktisis : IDisposable {
	public static LoggingService Log { get; private set; } = null!;
	public static INotificationManager Notification { get; private set; } = null!;

	public static LocaleManager Locale { get; private set; } = null!;

	private readonly ServiceProvider _services;

	public Ktisis(
		IPluginLog logger,
		INotificationManager notification,
		IDalamudPluginInterface dpi
	) {
		Log = new LoggingService(logger);
		Notification = notification;
		Locale = new LocaleManager(dpi);
		this._services = new ServiceComposer()
			.AddFromAttributes()
			.AddDalamudServices(dpi)
			.AddSingleton(Log)
			.AddSingleton(notification)
			.AddSingleton(Locale)
			.BuildProvider();

		try {
			this._services.GetRequiredService<PluginContext>().Initialize();
		} catch {
			this._services.Dispose();
			throw;
		}
	}

	public bool IsPosing => this._services.GetRequiredService<IpcProvider>().IsActive();
	public bool OpenEnvironment(Func<string?> recordKey, Func<Action?> observeEdits) =>
		this._services.GetRequiredService<IpcProvider>().OpenWorldEnvironment(recordKey, observeEdits);
	public (Scene.Modules.EnvOverride Channels, bool FreezeWater)? ReadEnvironmentEdits() =>
		this._services.GetRequiredService<IpcProvider>().ReadEnvironmentEdits();
	public void SetEnvironmentPlayback(bool active) =>
		this._services.GetRequiredService<IpcProvider>().SetEnvironmentPlayback(active);
	public void DisplayEnvironmentEdits(Scene.Modules.EnvOverride channels, bool freezeWater, bool displayClock, byte? weather, int? second, int? day) =>
		this._services.GetRequiredService<IpcProvider>().DisplayEnvironmentEdits(channels, freezeWater, displayClock, weather, second, day);
	public (bool Available, bool Locked, byte Weather, float Seconds, int Day) ReadEnvironment() =>
		this._services.GetRequiredService<IpcProvider>().ReadWorldEnvironment();
	public bool ApplyRoomWorld(byte? weather, int? seconds, int? day) =>
		this._services.GetRequiredService<IpcProvider>().ApplyRoomWorld(weather, seconds, day);

	// Version info

	public static string GetVersion() {
		return typeof(Ktisis).Assembly.GetName().Version!.ToString(fieldCount: 3);
	}



	// Notification defs (todo: load from util file?)
	// cred: vfxeditor notification implementation https://github.com/0ceal0t/Dalamud-VFXEditor/blob/main/VFXEditor/Dalamud.cs#L33
	public static void WarningNotification(string content) => Notification.AddNotification(new() {
		Content = content,
		Title = "[Warning] Ktisis",
		Type = NotificationType.Warning,
	});

	// Dispose

	public void Dispose() {
		try {
			this._services.Dispose();
		} catch (Exception err) {
			Log.Error($"Error occurred during disposal:\n{err}");
		}
	}
}
