// Sky and ambient fields adapted from Ktisis EnvState, EnvLighting and EnvModule at
// ae50257292a700cdc813e0c239ece7ec51df56ac. See LICENSES/Ktisis-0.4.1.2.txt.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Brio.Resources;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal enum EnvironmentReadStatus
{
    Ready, DriverUnavailable, NotLoggedIn, SceneLoading, NativeUnavailable, UnsupportedPlatform,
    UnsupportedSdk, UnsupportedClient, NativeEntryChanged
}

internal sealed unsafe partial class KtisisEnvironmentDriver(IClientState client, IGameInteropProvider interop,
    IPluginLog log, ISigScanner? scanner = null) : IDisposable
{
    private delegate nint CopyEnvironment(nint destination, nint source);
    private readonly record struct Scene(nint Environment, nint Layout, uint Territory, uint Filter, bool GPose);
    private sealed record Override(WorldEnvironment Settings, Scene Scene);
    private Override? held;
    private Override? lastNativeCopy;
    private Hook<CopyEnvironment>? hook;
    private nint? copyAddress;
    private long retryHookAt;
    private EnvironmentReadStatus nativeStatus = EnvironmentReadStatus.NativeUnavailable;
    private bool waterClocksAvailable;
    private readonly ConcurrentDictionary<string, bool> textureAvailability = new(StringComparer.Ordinal);

    internal WorldEnvironment? Read(out EnvironmentReadStatus status)
    {
        if (!client.IsLoggedIn) { status = EnvironmentReadStatus.NotLoggedIn; return null; }
        if (ResolveCopy() == 0) { status = nativeStatus; return null; }
        if (ReadScene() is not { } scene)
        {
            status = LayoutWorld.Addresses.Instance.Value == 0 || EnvManager.Addresses.Instance.Value == 0
                ? EnvironmentReadStatus.NativeUnavailable : EnvironmentReadStatus.SceneLoading;
            return null;
        }
        status = EnvironmentReadStatus.Ready;
        return ((EnvironmentFields*)scene.Environment)->Read() with
        {
            IndoorBrightness = ReadIndoorBrightness(),
            Water = waterClocksAvailable ? ReadWaterPhase() : null
        };
    }

    internal bool Apply(WorldEnvironment? settings)
    {
        if (settings?.HasOverrides != true) { Reset(); return true; }
        if (!settings.IsValid || Environment.TickCount64 < retryHookAt) { Reset(); return false; }
        try
        {
            if (ResolveCopy() == 0 || ReadScene() is not { } scene) { Reset(); return false; }
            var verified = VerifyEnvironmentTextures(settings);
            bool supported = verified == settings && (settings.Water == null || waterClocksAvailable);
            if (!verified.HasOverrides) { Reset(); return supported; }
            if (held is { } prior && prior.Settings == verified && prior.Scene == scene) return supported;
            hook ??= interop.HookFromAddress<CopyEnvironment>(copyAddress!.Value, CopyDetour);
            if (!hook.IsEnabled) hook.Enable();
            Volatile.Write(ref held, new(verified, scene));
            // Ktisis edits the active state in the UI before its next native copy. A change
            // may also be made while the game is interpolating between two weather states.
            ((EnvironmentFields*)scene.Environment)->Apply(verified);
            return supported;
        }
        catch (Exception error)
        {
            Reset();
            retryHookAt = Environment.TickCount64 + 5000;
            log.Warning(error, "AAA could not start the sky and ambient lighting controls.");
            return false;
        }
    }

    private WorldEnvironment VerifyEnvironmentTextures(WorldEnvironment settings)
    {
        var clouds = settings.Clouds;
        var particles = settings.Particles;
        return settings with
        {
            SkyTextureId = ExistingTexture(settings.SkyTextureId, WorldEnvironment.SkyTexturePath),
            Clouds = clouds == null ? null : clouds with
            {
                TopTexture = ExistingTexture(clouds.TopTexture, WorldEnvironment.CloudTexturePath),
                SideTexture = ExistingTexture(clouds.SideTexture, WorldEnvironment.CloudSideTexturePath)
            },
            Particles = particles == null ? null : particles with
            {
                Texture = ExistingTexture(particles.Texture, WorldEnvironment.ParticleTexturePath)
            }
        };

        uint? ExistingTexture(uint? id, Func<uint, string> path) =>
            id is { } number && TextureAvailable(path(number)) ? number : null;
    }

    internal void UpdateLocalOverrides()
    {
        if (Volatile.Read(ref held) is not { } control || ReadScene() != control.Scene)
        {
            RestoreIndoorBrightness();
            return;
        }
        // During a weather transition the game can blend directly into EnvState and
        // skip EnvStateCopy. Keep the same authored fields through those frames.
        if (!ReferenceEquals(Interlocked.Exchange(ref lastNativeCopy, null), control))
            ((EnvironmentFields*)control.Scene.Environment)->Apply(control.Settings);
        ApplyIndoorBrightness(control.Settings.IndoorBrightness);
        if (waterClocksAvailable && control.Settings.Water is { } water) ApplyWaterPhase(water);
    }

    private bool TextureAvailable(string path) => textureAvailability.GetOrAdd(path,
        static resource => GameDataProvider.Instance.FileExists(resource));

    private nint CopyDetour(nint destination, nint source)
    {
        var result = hook!.Original(destination, source);
        if (Volatile.Read(ref held) is { } control && destination == control.Scene.Environment && ReadScene() == control.Scene)
        {
            ((EnvironmentFields*)destination)->Apply(control.Settings);
            Volatile.Write(ref lastNativeCopy, control);
        }
        return result;
    }

    private Scene? ReadScene()
    {
        if (!client.IsLoggedIn || LayoutWorld.Addresses.Instance.Value == 0 || EnvManager.Addresses.Instance.Value == 0)
            return null;
        var world = LayoutWorld.Instance();
        var manager = EnvManager.Instance();
        if (world == null || manager == null) return null;
        var active = world->ActiveLayout;
        if (active == null || active == world->PrefetchLayout || active->InitState != 7 || active->InsideFestivalTransitionLayerUpdate)
            return null;
        return new((nint)(&manager->EnvState), (nint)active, client.TerritoryType, active->LayerFilterKey, client.IsGPosing);
    }

    private nint ResolveCopy()
    {
        if (copyAddress is { } cached) return cached;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return Reject(EnvironmentReadStatus.UnsupportedPlatform);
        if (scanner == null || !string.Equals(scanner.Module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase))
            return Reject(EnvironmentReadStatus.UnsupportedClient);
        if (sizeof(EnvState) != 0x2F8 || Marshal.OffsetOf<EnvManager>(nameof(EnvManager.EnvState)) != 0x58)
            return Reject(EnvironmentReadStatus.UnsupportedSdk);

        // Dalamud snapshots the original text before plugins load. A Ktisis hook can already
        // own the live entry. Install our verified callback through the same hook manager.
        if (scanner.TextSectionBase == 0 || scanner.TextSectionSize <= 0 ||
            scanner.TextSectionOffset < 0 || scanner.TextSectionOffset > scanner.Module.ModuleMemorySize - (long)scanner.TextSectionSize)
            return Reject(EnvironmentReadStatus.NativeEntryChanged);
        var text = new ReadOnlySpan<byte>((void*)scanner.TextSectionBase, scanner.TextSectionSize);
        if (!EnvironmentBindings.TryFindStateCopy(text, out int target))
            return Reject(EnvironmentReadStatus.NativeEntryChanged);
        waterClocksAvailable = EnvironmentBindings.HasWaterClocks(text);
        nint entry = scanner.Module.BaseAddress + (nint)scanner.TextSectionOffset + target;
        nativeStatus = EnvironmentReadStatus.Ready;
        copyAddress = entry;
        return entry;
    }

    private nint Reject(EnvironmentReadStatus reason)
    {
        nativeStatus = reason;
        copyAddress = 0;
        log.Information("AAA environment unavailable. Reason={Reason}; SDK={Sdk}", reason, typeof(EnvManager).Module.ModuleVersionId);
        return 0;
    }

    internal void Reset()
    {
        Volatile.Write(ref held, null);
        Volatile.Write(ref lastNativeCopy, null);
    }

    public void Dispose()
    {
        Reset();
        RestoreIndoorBrightness();
        hook?.Dispose();
        hook = null;
    }
}
