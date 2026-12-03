// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace HMSync.Compatibility;

internal static class Cn758SceneEntries
{
    internal const string ImageHash = "52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98";
    internal static readonly Guid SdkMvid = new("b29d3404-a611-4132-9b93-d1e60340bec1");
    private const int FileSize = 51_961_600;
    private const int ImageSize = 58_839_040;
    internal const int LoadZoneRva = 0x603DA0;
    internal const int CreateSceneRva = 0x754910;
    internal const int SetupTerritoryRva = 0xB81280;
    internal const int UnloadPrefetchRva = 0x754A60;
    private const int NativeLoadCallRva = 0x603F09;
    private const int LoadFilterInputRva = 0x603DC2;
    private const int LoadFilterForwardRva = 0x603EF0;
    private const int LoadFilterStoreRva = 0x603F0E;
    private const int LoadFilterCommitRva = 0x603007;
    private const int OtherSceneCallRva = 0x5C1076;
    private const int UnloadPrefetchCallRva = 0x8631AA;

    private static ReadOnlySpan<byte> LoadZoneEntry => [0x40, 0x55, 0x56, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57, 0x48, 0x81, 0xEC, 0x90, 0, 0, 0];
    private static ReadOnlySpan<byte> CreateSceneEntry => [0x40, 0x53, 0x48, 0x83, 0xEC, 0x40, 0x8B, 0x84, 0x24, 0x80, 0, 0, 0, 0x4C, 0x8B, 0xC1];
    private static ReadOnlySpan<byte> SetupTerritoryEntry => [0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x7C, 0x24, 0x20, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20];
    private static ReadOnlySpan<byte> LoadFilterInput => [0x45, 0x0F, 0xB6, 0xE1, 0x8B, 0xCA, 0x45, 0x8B, 0xF8];
    private static ReadOnlySpan<byte> LoadFilterForward =>
    [
        0x45, 0x85, 0xFF, 0x89, 0x5C, 0x24, 0x28, 0x45, 0x8B, 0xCF, 0x48, 0x89, 0x74, 0x24, 0x20, 0x0F,
        0x44, 0xD5, 0x45, 0x0F, 0xB6, 0xC4, 0x48, 0x8B, 0xC8
    ];
    private static ReadOnlySpan<byte> LoadFilterStore => [0x89, 0xAE, 0x18, 0x41, 0, 0, 0x44, 0x89, 0xBE, 0x1C, 0x41, 0, 0];
    private static ReadOnlySpan<byte> LoadFilterCommit =>
        [0x8B, 0x83, 0x1C, 0x41, 0, 0, 0x89, 0x8B, 0x08, 0x41, 0, 0, 0x89, 0x83, 0x10, 0x41, 0, 0];
    private static ReadOnlySpan<byte> UnloadPrefetchEntry =>
    [
        0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x1D, 0xF3, 0xEA, 0x35, 0x02, 0x48, 0x8B, 0x43,
        0x30, 0x48, 0x85, 0xC0, 0x74, 0x17, 0x44, 0x8B, 0x40, 0x20, 0x48, 0x8B, 0xCB, 0x8B, 0x50, 0x10,
        0xE8, 0x8B, 0x8E, 0xFB, 0xFF, 0x48, 0xC7, 0x43, 0x30, 0x00, 0x00, 0x00, 0x00, 0x48, 0x83, 0xC4,
        0x20, 0x5B, 0xC3
    ];

    internal readonly record struct Addresses(nint LoadZone, nint CreateScene, nint SetupTerritory, nint UnloadPrefetch);

    internal static bool VerifyImage(Stream stream)
    {
        if (!stream.CanRead || !stream.CanSeek || stream.Length != FileSize) return false;
        stream.Position = 0;
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), ImageHash, StringComparison.Ordinal)) return false;
        stream.Position = 0;

        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader?.SizeOfImage != ImageSize) return false;
        var text = pe.PEHeaders.SectionHeaders.Single(header => header.Name == ".text");
        if ((text.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) return false;
        var code = pe.GetSectionData(text.VirtualAddress).GetContent().AsSpan();
        return VerifyText(code, text.VirtualAddress);
    }

    internal static unsafe bool TryResolveCurrent(Guid clientStructsMvid, out Addresses addresses)
    {
        addresses = default;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || clientStructsMvid != SdkMvid) return false;
        using var process = Process.GetCurrentProcess();
        var module = process.MainModule;
        if (module == null || !string.Equals(module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase) ||
            module.ModuleMemorySize != ImageSize) return false;

        using var file = File.OpenRead(module.FileName);
        if (!VerifyImage(file)) return false;
        // Verify the live entry prologues and callers as well. A detour installed by
        // another plugin can change them even when the executable is the right build.
        if (!VerifyText(new ReadOnlySpan<byte>((void*)module.BaseAddress, module.ModuleMemorySize), 0)) return false;
        addresses = new(module.BaseAddress + LoadZoneRva, module.BaseAddress + CreateSceneRva,
            module.BaseAddress + SetupTerritoryRva, module.BaseAddress + UnloadPrefetchRva);
        return true;
    }

    internal static bool VerifyText(ReadOnlySpan<byte> code, int firstRva) =>
        At(code, firstRva, LoadZoneRva, LoadZoneEntry.Length).SequenceEqual(LoadZoneEntry) &&
        At(code, firstRva, CreateSceneRva, CreateSceneEntry.Length).SequenceEqual(CreateSceneEntry) &&
        At(code, firstRva, SetupTerritoryRva, SetupTerritoryEntry.Length).SequenceEqual(SetupTerritoryEntry) &&
        At(code, firstRva, UnloadPrefetchRva, UnloadPrefetchEntry.Length).SequenceEqual(UnloadPrefetchEntry) &&
        At(code, firstRva, LoadFilterInputRva, LoadFilterInput.Length).SequenceEqual(LoadFilterInput) &&
        At(code, firstRva, LoadFilterForwardRva, LoadFilterForward.Length).SequenceEqual(LoadFilterForward) &&
        At(code, firstRva, LoadFilterStoreRva, LoadFilterStore.Length).SequenceEqual(LoadFilterStore) &&
        At(code, firstRva, LoadFilterCommitRva, LoadFilterCommit.Length).SequenceEqual(LoadFilterCommit) &&
        CallsEntry(code, firstRva, NativeLoadCallRva, CreateSceneRva) &&
        CallsEntry(code, firstRva, OtherSceneCallRva, CreateSceneRva) &&
        CallsEntry(code, firstRva, UnloadPrefetchCallRva, UnloadPrefetchRva);

    internal static unsafe bool VerifyUnloadEntry(nint address) => address != 0 &&
        new ReadOnlySpan<byte>((void*)address, UnloadPrefetchEntry.Length).SequenceEqual(UnloadPrefetchEntry);

    private static bool CallsEntry(ReadOnlySpan<byte> code, int firstRva, int callRva, int entryRva)
    {
        var instruction = At(code, firstRva, callRva, 5);
        return instruction.Length == 5 && instruction[0] == 0xE8 &&
            callRva + 5L + BinaryPrimitives.ReadInt32LittleEndian(instruction[1..]) == entryRva;
    }

    private static ReadOnlySpan<byte> At(ReadOnlySpan<byte> code, int firstRva, int rva, int length)
    {
        int offset = rva - firstRva;
        return offset < 0 || offset > code.Length - length ? default : code.Slice(offset, length);
    }
}
