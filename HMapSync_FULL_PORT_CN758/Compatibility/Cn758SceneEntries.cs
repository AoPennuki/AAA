// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;

namespace HMSync.Compatibility;

internal static class Cn758SceneEntries
{
    internal readonly record struct Rvas(int LoadZone, int CreateScene, int SetupTerritory, int UnloadPrefetch,
        int OtherSceneCall, int UnloadPrefetchCall);
    private static readonly Rvas[] Candidates =
    [
        new(0x603DA0, 0x754910, 0xB81280, 0x754A60, 0x5C1076, 0x8631AA),
        new(0x602FF0, 0x753B60, 0xB80490, 0x753CB0, 0x5C02C6, 0x8620FA),
    ];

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
        if (!stream.CanRead || !stream.CanSeek) return false;
        stream.Position = 0;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64) return false;
        foreach (var section in pe.PEHeaders.SectionHeaders)
            if (section.Name == ".text" && (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0)
                return TryResolveText(pe.GetSectionData(section.VirtualAddress).GetContent().AsSpan(),
                    section.VirtualAddress, out _);
        return false;
    }

    internal static unsafe bool TryResolveCurrent(out Addresses addresses)
    {
        addresses = default;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return false;
        using var process = Process.GetCurrentProcess();
        var module = process.MainModule;
        if (module == null || !string.Equals(module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var file = File.OpenRead(module.FileName);
            using var pe = new PEReader(file);
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64) return false;
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                int start = section.VirtualAddress;
                int size = Math.Min(section.VirtualSize, section.SizeOfRawData);
                if (section.Name != ".text" || (section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0 ||
                    start < 0 || size <= 0 || start > module.ModuleMemorySize - size) continue;
                var code = new ReadOnlySpan<byte>((void*)(module.BaseAddress + start), size);
                if (!TryResolveText(code, start, out var rvas)) return false;
                addresses = new(module.BaseAddress + rvas.LoadZone, module.BaseAddress + rvas.CreateScene,
                    module.BaseAddress + rvas.SetupTerritory, module.BaseAddress + rvas.UnloadPrefetch);
                return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    internal static bool TryResolveText(ReadOnlySpan<byte> code, int firstRva, out Rvas resolved)
    {
        foreach (var rva in Candidates)
        {
            if (!VerifyText(code, firstRva, rva)) continue;
            resolved = rva;
            return true;
        }
        resolved = default;
        return false;
    }

    private static bool VerifyText(ReadOnlySpan<byte> code, int firstRva, Rvas rva) =>
        At(code, firstRva, rva.LoadZone, LoadZoneEntry.Length).SequenceEqual(LoadZoneEntry) &&
        At(code, firstRva, rva.CreateScene, CreateSceneEntry.Length).SequenceEqual(CreateSceneEntry) &&
        At(code, firstRva, rva.SetupTerritory, SetupTerritoryEntry.Length).SequenceEqual(SetupTerritoryEntry) &&
        VerifyUnload(At(code, firstRva, rva.UnloadPrefetch, UnloadPrefetchEntry.Length)) &&
        At(code, firstRva, rva.LoadZone + 0x22, LoadFilterInput.Length).SequenceEqual(LoadFilterInput) &&
        At(code, firstRva, rva.LoadZone + 0x150, LoadFilterForward.Length).SequenceEqual(LoadFilterForward) &&
        At(code, firstRva, rva.LoadZone + 0x16E, LoadFilterStore.Length).SequenceEqual(LoadFilterStore) &&
        At(code, firstRva, rva.LoadZone - 0xD99, LoadFilterCommit.Length).SequenceEqual(LoadFilterCommit) &&
        CallsEntry(code, firstRva, rva.LoadZone + 0x169, rva.CreateScene) &&
        CallsEntry(code, firstRva, rva.OtherSceneCall, rva.CreateScene) &&
        CallsEntry(code, firstRva, rva.UnloadPrefetchCall, rva.UnloadPrefetch);

    // Exclude only the RIP displacement of the process-global layout-world load.
    private static bool VerifyUnload(ReadOnlySpan<byte> code) =>
        code.Length == UnloadPrefetchEntry.Length && code[..9].SequenceEqual(UnloadPrefetchEntry[..9]) &&
        code[13..].SequenceEqual(UnloadPrefetchEntry[13..]);

    internal static unsafe bool VerifyUnloadEntry(nint address) => address != 0 &&
        VerifyUnload(new ReadOnlySpan<byte>((void*)address, UnloadPrefetchEntry.Length));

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
