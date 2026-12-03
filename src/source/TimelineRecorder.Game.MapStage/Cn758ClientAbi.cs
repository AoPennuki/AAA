#nullable enable
using System;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;

namespace Aaa.MapStageP1;

internal static unsafe class Cn758ClientAbi
{
    internal const string FileVersion = "2026.11.03.0000.0000";
    internal const string ClientHash = "52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98";
    internal static readonly Guid SdkMvid = new("b29d3404-a611-4132-9b93-d1e60340bec1");
    private const int FestivalEntryRva = 0x715E40;
    private static ReadOnlySpan<byte> FestivalEntry => [0x40, 0x53, 0x45, 0x33, 0xD2, 0x4C, 0x8D, 0x41, 0x40];

    internal static nint CheckFestivalEntry()
    {
        if (sizeof(GameMain.Festival) != 4) return 0;
        var baseAddress = CheckClientModule(FestivalEntryRva + FestivalEntry.Length);
        if (baseAddress == 0) return 0;
        var address = baseAddress + FestivalEntryRva;
        return LayoutManager.Addresses.SetActiveFestivals.Value == address && Matches(address, FestivalEntry) ? address : 0;
    }

    internal static nint CheckClientModule(int requiredSize)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            typeof(LayoutManager).Module.ModuleVersionId != SdkMvid) return 0;

        using var process = Process.GetCurrentProcess();
        var module = process.MainModule;
        if (module == null || !string.Equals(module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase) ||
            module.ModuleMemorySize < requiredSize) return 0;

        try
        {
            using var file = File.OpenRead(module.FileName);
            return Convert.ToHexString(SHA256.HashData(file)).Equals(ClientHash, StringComparison.Ordinal)
                ? module.BaseAddress : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    internal static bool Matches(nint address, ReadOnlySpan<byte> bytes) =>
        new ReadOnlySpan<byte>((void*)address, bytes.Length).SequenceEqual(bytes);
}
