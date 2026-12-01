// Sky and ambient fields adapted from Ktisis EnvState, EnvLighting and EnvModule at
// ae50257292a700cdc813e0c239ece7ec51df56ac. See LICENSES/Ktisis-0.4.1.2.txt.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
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
    UnsupportedSdk, UnsupportedClient, NativeEntryChanged, ImageReadFailed
}

internal sealed unsafe partial class KtisisEnvironmentDriver(IClientState client, IGameInteropProvider interop, IPluginLog log) : IDisposable
{
    internal const int CopyRva = 0x69D40;
    private const string ImageHash = "52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98";
    private static readonly Guid SdkMvid = new("b29d3404-a611-4132-9b93-d1e60340bec1");
    internal static ReadOnlySpan<byte> CopyEntry =>
        [0x0F, 0x10, 0x42, 0x08, 0x0F, 0x11, 0x41, 0x08, 0xF2, 0x0F, 0x10, 0x4A, 0x18, 0xF2, 0x0F, 0x11, 0x49, 0x18];

    private delegate nint CopyEnvironment(nint destination, nint source);
    private readonly record struct Scene(nint Environment, nint Layout, uint Territory, uint Filter, bool GPose);
    private sealed record Override(WorldEnvironment Settings, Scene Scene);
    private Override? held;
    private Hook<CopyEnvironment>? hook;
    private nint? copyAddress;
    private EnvironmentReadStatus nativeStatus = EnvironmentReadStatus.NativeUnavailable;
    private long nextImageRead;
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
            Water = ReadWaterPhase()
        };
    }

    internal bool Apply(WorldEnvironment? settings)
    {
        if (settings?.HasOverrides != true) { Reset(); return true; }
        if (!settings.IsValid || ResolveCopy() == 0 || ReadScene() is not { } scene) { Reset(); return false; }
        try
        {
            if (held is { } prior && prior.Settings == settings && prior.Scene == scene) return true;
            if (settings.SkyTextureId is { } sky && !TextureAvailable(WorldEnvironment.SkyTexturePath(sky)) ||
                settings.Clouds?.TopTexture is { } top && !TextureAvailable(WorldEnvironment.CloudTexturePath(top)) ||
                settings.Clouds?.SideTexture is { } side && !TextureAvailable(WorldEnvironment.CloudSideTexturePath(side)) ||
                settings.Particles?.Texture is { } dust && !TextureAvailable(WorldEnvironment.ParticleTexturePath(dust)))
            {
                Reset();
                return false;
            }
            hook ??= interop.HookFromAddress<CopyEnvironment>(copyAddress!.Value, CopyDetour);
            if (!hook.IsEnabled) hook.Enable();
            Volatile.Write(ref held, new(settings, scene));
            return true;
        }
        catch (Exception error)
        {
            Reset();
            copyAddress = 0;
            nativeStatus = EnvironmentReadStatus.NativeUnavailable;
            log.Warning(error, "AAA could not start the sky and ambient lighting controls.");
            return false;
        }
    }

    internal void UpdateLocalOverrides()
    {
        if (Volatile.Read(ref held) is not { } control || ReadScene() != control.Scene)
        {
            RestoreIndoorBrightness();
            return;
        }
        ApplyIndoorBrightness(control.Settings.IndoorBrightness);
        if (control.Settings.Water is { } water) ApplyWaterPhase(water);
    }

    private bool TextureAvailable(string path) => textureAvailability.GetOrAdd(path,
        static resource => GameDataProvider.Instance.FileExists(resource));

    private nint CopyDetour(nint destination, nint source)
    {
        var result = hook!.Original(destination, source);
        if (Volatile.Read(ref held) is { } control && destination == control.Scene.Environment && ReadScene() == control.Scene)
            ((EnvironmentFields*)destination)->Apply(control.Settings);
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
        if (Environment.TickCount64 < nextImageRead) return 0;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return Reject(EnvironmentReadStatus.UnsupportedPlatform);
        if (typeof(EnvManager).Module.ModuleVersionId != SdkMvid)
            return Reject(EnvironmentReadStatus.UnsupportedSdk);
        try
        {
            using var process = Process.GetCurrentProcess();
            var module = process.MainModule;
            if (module == null || !string.Equals(module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase) ||
                module.ModuleMemorySize <= CopyRva + CopyEntry.Length)
                return Reject(EnvironmentReadStatus.UnsupportedClient);
            using var file = File.OpenRead(module.FileName);
            if (Convert.ToHexString(SHA256.HashData(file)) != ImageHash)
                return Reject(EnvironmentReadStatus.UnsupportedClient);
            nint entry = module.BaseAddress + CopyRva;
            if (!new ReadOnlySpan<byte>((void*)entry, CopyEntry.Length).SequenceEqual(CopyEntry))
                return Reject(EnvironmentReadStatus.NativeEntryChanged);
            nativeStatus = EnvironmentReadStatus.Ready;
            copyAddress = entry;
            return entry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (nativeStatus != EnvironmentReadStatus.ImageReadFailed)
                log.Warning("AAA environment image check failed. ErrorType={Type}", error.GetType().Name);
            nativeStatus = EnvironmentReadStatus.ImageReadFailed;
            nextImageRead = Environment.TickCount64 + 5000;
            return 0;
        }
    }

    private nint Reject(EnvironmentReadStatus reason)
    {
        nativeStatus = reason;
        copyAddress = 0;
        log.Information("AAA environment unavailable. Reason={Reason}; SDK={Sdk}", reason, typeof(EnvManager).Module.ModuleVersionId);
        return 0;
    }

    internal void Reset() => Volatile.Write(ref held, null);

    public void Dispose()
    {
        Reset();
        RestoreIndoorBrightness();
        hook?.Dispose();
        hook = null;
    }
}
