#nullable enable
using System;
using System.IO;
using System.Text.Json;
using Dalamud.Plugin.Services;
using HMSync;
using HMSync.Services;

namespace TimelineRecorder.Game.Hyperborea;

internal sealed class HyCarpet : IDisposable
{
    private readonly IFramework framework;
    private readonly HyLocalActorAccess access;
    private readonly IPluginLog log;
    private readonly string settingsFile;
    private HyLocalActorAccess.Lease? lease;
    private bool disposed;

    private sealed record Settings(bool ShowRings, float Radius, float Step, int Trail, float LeadBase,
        float LeadPerSpeed, float Pitch, float DropOffset);

    internal HyCarpet(IObjectTable objects, IFramework framework, IPluginLog log, HyLocalActorAccess access,
        string configDirectory)
    {
        this.framework = framework;
        this.access = access;
        this.log = log;
        settingsFile = Path.Combine(configDirectory, "CarpetSettings.json");
        var config = new HMSyncConfig();
        try
        {
            if (File.Exists(settingsFile) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile)) is { } saved)
            {
                config.CarpetShowRings = saved.ShowRings;
                config.CarpetRadius = Math.Clamp(saved.Radius, CarpetService.MinRadius, 100);
                config.CarpetStep = Math.Clamp(saved.Step, CarpetService.MinStep, 50);
                config.CarpetTrail = Math.Clamp(saved.Trail, 1, CarpetService.MaxTrail);
                config.CarpetLeadBase = Math.Clamp(saved.LeadBase, 0, 50);
                config.CarpetLeadPerSpeed = Math.Clamp(saved.LeadPerSpeed, 0, 10);
                config.CarpetPitch = Math.Clamp(saved.Pitch, -50, 50);
                config.CarpetDropOffset = Math.Clamp(saved.DropOffset, -1000, 1000);
            }
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not load AAA carpet settings.");
        }

        Service = new CarpetService(objects, framework, log, config, SaveSettings);
        Service.Initialize();
    }

    internal CarpetService Service { get; }
    internal bool SceneUnavailable { get; private set; }

    internal void QueueEnabled(bool enable) => _ = framework.RunOnFrameworkThread(() =>
    {
        if (disposed) return;
        if (!enable)
        {
            Disable();
            return;
        }

        if (!access.Activate(out _, out lease)) return;
        try { Service.Enable(); }
        catch (Exception error) { log.Warning(error, "Could not enable AAA carpet collision."); }
        SceneUnavailable = !Service.On;
        if (SceneUnavailable) lease = null;
    });

    internal void Advance()
    {
        if (Service.On && (lease == null || access.Resolve(lease) == null)) Disable();
    }

    internal void Disable()
    {
        lease = null;
        SceneUnavailable = false;
        Service.Disable();
    }

    private void SaveSettings(HMSyncConfig config)
    {
        var snapshot = new Settings(config.CarpetShowRings, config.CarpetRadius, config.CarpetStep,
            config.CarpetTrail, config.CarpetLeadBase, config.CarpetLeadPerSpeed,
            config.CarpetPitch, config.CarpetDropOffset);
        try
        {
            string temporary = settingsFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot));
            File.Move(temporary, settingsFile, overwrite: true);
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not save AAA carpet settings.");
        }
    }

    public void Dispose()
    {
        disposed = true;
        Disable();
    }
}
