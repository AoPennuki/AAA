#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace TimelineRecorder.Game.Hyperborea;

// Hyperborea Memory.cs native map calls (1279c624, BSD-3-Clause).
internal sealed unsafe class HyNativeEntries
{
    private readonly record struct MapEntries(int Load, int Territory, int ContentCall, int Content, int Finish);
    private static readonly MapEntries Entries758 = new(0x603DA0, 0xB81280, 0xB3F55B, 0xB80E40, 0xB80E70);
    private static readonly MapEntries Entries759 = new(0x602FF0, 0xB80490, 0xB3E6CB, 0xB80050, 0xB80080);
    private const string RetireStandEventSignature =
        "40 53 55 56 48 83 EC 20 8B DA 41 0F B6 E8 48 8B F1 83 FA 78 73 12 48 8D 43 02";
    private readonly nint image;
    private int? standEventRetirement;
    private readonly MapEntries entries;
    private readonly int textRva, textSize;

    private HyNativeEntries(nint image, int textRva, int textSize, MapEntries entries)
    {
        this.image = image;
        this.textRva = textRva;
        this.textSize = textSize;
        this.entries = entries;
    }

    internal static bool VerifyImage(Stream stream)
    {
        if (!stream.CanSeek || !stream.CanRead) return false;
        stream.Position = 0;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64)
            return false;
        foreach (var section in pe.PEHeaders.SectionHeaders)
            if (section.Name == ".text" && (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0)
            {
                var code = pe.GetSectionData(section.VirtualAddress).GetContent().AsSpan();
                return ResolveEntries(code, section.VirtualAddress) is { } entries &&
                    VerifyContentCode(code, section.VirtualAddress, entries);
            }
        return false;
    }

    internal static HyNativeEntries? TryOpen(ISigScanner scanner)
    {
        long textOffset = scanner.TextSectionOffset;
        int size = scanner.TextSectionSize;
        var module = scanner.Module;
        if (scanner.TextSectionBase == 0 || size <= 0 || textOffset < 0 ||
            textOffset > module.ModuleMemorySize - (long)size) return null;
        int firstRva = (int)textOffset;

        var text = new ReadOnlySpan<byte>((void*)scanner.TextSectionBase, size);
        if (ResolveEntries(text, firstRva) is not { } entries) return null;
        var result = new HyNativeEntries(module.BaseAddress, firstRva, size, entries);
        return result.LiveEntriesMatch() ? result : null;
    }

    private static MapEntries? ResolveEntries(ReadOnlySpan<byte> text, int firstRva) =>
        VerifyMapCode(text, firstRva, Entries758) ? Entries758 :
        VerifyMapCode(text, firstRva, Entries759) ? Entries759 : FindMapEntries(text, firstRva);

    private static MapEntries? FindMapEntries(ReadOnlySpan<byte> text, int firstRva)
    {
        int load = FindUnique(text, "40 55 56 41 54 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24");
        int territory = FindUnique(text, "48 89 5C 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 48 8B D9 48 89 6C 24");
        int contentCall = FindUnique(text, "E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? E8 ?? ?? ?? ?? 8B 54 24 70 48 8B C8 E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? E8 ?? ?? ?? ?? 0F B6 54 24");
        int finish = FindUnique(text, "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 70 48 8D B1");
        if (load < 0 || territory < 0) return null;

        int content = contentCall >= 0
            ? contentCall + 5 + BinaryPrimitives.ReadInt32LittleEndian(text.Slice(contentCall + 1, 4))
            : -1;
        var entries = new MapEntries(firstRva + load, firstRva + territory,
            contentCall < 0 ? -1 : firstRva + contentCall, (uint)content >= (uint)text.Length ? -1 : firstRva + content,
            finish < 0 ? -1 : firstRva + finish);
        return VerifyMapCode(text, firstRva, entries) ? entries : null;
    }

    private static int FindUnique(ReadOnlySpan<byte> text, string signature)
    {
        string[] tokens = signature.Split(' ');
        Span<int> pattern = stackalloc int[tokens.Length];
        for (int i = 0; i < tokens.Length; ++i)
            pattern[i] = tokens[i] == "??" ? -1 : Convert.ToByte(tokens[i], 16);

        int match = -1;
        for (int offset = 0; offset <= text.Length - pattern.Length; ++offset)
        {
            if (text[offset] != pattern[0]) continue;
            int i = 1;
            while (i < pattern.Length && (pattern[i] < 0 || text[offset + i] == pattern[i])) ++i;
            if (i != pattern.Length) continue;
            if (match >= 0) return -1;
            match = offset;
        }
        return match;
    }

    private static int ResolveStandEventRetirement(ReadOnlySpan<byte> text, int firstRva)
    {
        int offset = FindUnique(text, RetireStandEventSignature);
        if (offset < 0) return -1;
        int rva = firstRva + offset;
        return MatchStandEventRetirement(text, firstRva, rva) ? rva : -1;
    }

    private static bool MatchStandEventRetirement(ReadOnlySpan<byte> text, int firstRva, int rva) =>
        Match(text, firstRva, rva, [0x40, 0x53, 0x55, 0x56, 0x48, 0x83, 0xEC, 0x20, 0x8B, 0xDA,
            0x41, 0x0F, 0xB6, 0xE8, 0x48, 0x8B, 0xF1, 0x83, 0xFA, 0x78, 0x73, 0x12, 0x48, 0x8D, 0x43, 0x02]) &&
        Match(text, firstRva, rva + 0x9A, [0x48, 0x8B, 0xBC, 0xF9, 0xD8, 0x03, 0, 0]) &&
        Match(text, firstRva, rva + 0x15E, [0x8D, 0x43, 0x88, 0x4C, 0x89, 0xBC, 0xC6, 0x98, 0x07, 0, 0]);

    internal bool TryResolveStandEventRetirement(out nint address)
    {
        standEventRetirement ??= ResolveStandEventRetirement(LiveCode, textRva);
        int rva = standEventRetirement.Value;
        if (rva >= 0 && MatchStandEventRetirement(LiveCode, textRva, rva))
        {
            address = image + rva;
            return true;
        }
        address = 0;
        return false;
    }

    internal static bool VerifyStandEventRetirementImage(Stream stream)
    {
        stream.Position = 0;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var section = pe.PEHeaders.SectionHeaders.First(s => s.Name == ".text");
        return ResolveStandEventRetirement(pe.GetSectionData(section.VirtualAddress).GetContent().AsSpan(),
            section.VirtualAddress) >= 0;
    }

    internal bool IsGameFunction(nint address) => address >= image + textRva && address - (image + textRva) < textSize;

    internal static bool IsReadable(nint address, nuint size) =>
        QueryProtection(address, size) is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80;

    private ReadOnlySpan<byte> LiveCode => new((void*)(image + textRva), textSize);

    internal bool LiveEntriesMatch() => VerifyMapCode(LiveCode, textRva, entries);

    internal bool LiveContentEntriesMatch() =>
        ContentCallMatches(LiveCode, textRva, entries) &&
        LiveContentEntry(entries.Content,
            [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9, 0x48, 0x81, 0xC1, 0xC0, 0, 0, 0,
             0xE8, 0xCB, 0xE0, 0xFD, 0xFF, 0x48, 0x8B, 0xCB]) &&
        LiveContentEntry(entries.Finish,
            [0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24, 0x20, 0x57,
             0x48, 0x83, 0xEC, 0x70, 0x48, 0x8D, 0xB1, 0xC0, 0, 0, 0]);

    private bool LiveContentEntry(int rva, ReadOnlySpan<byte> expected)
    {
        var bytes = Slice(LiveCode, textRva, rva, expected.Length);
        if (bytes.SequenceEqual(expected)) return true;
        // Dalamud's existing Hyperborea hook uses an indirect x64 jump and two
        // padding bytes here. Use the verified game entry and preserve the hook chain.
        if (bytes.Length != expected.Length || !HasContentHookShape(bytes, expected)) return false;
        nint slot = BinaryPrimitives.ReadInt32LittleEndian(bytes[3..]);
        return QueryProtection(slot, (nuint)sizeof(nint)) is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80 &&
            QueryProtection(*(nint*)slot, 1) is 0x10 or 0x20 or 0x40 or 0x80;
    }

    internal static bool HasContentHookShape(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> expected) =>
        bytes.Length == expected.Length && bytes.Length > 9 &&
        bytes[0] == 0xFF && bytes[1] == 0x24 && bytes[2] == 0x25 &&
        bytes[7] == 0x90 && bytes[8] == 0x90 && bytes[9..].SequenceEqual(expected[9..]);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        internal nint Base, AllocationBase;
        internal uint AllocationProtect;
        internal nuint Size;
        internal uint State, Protect, Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemoryRegion region, nuint size);

    private static uint QueryProtection(nint address, nuint size) =>
        address > 0 && VirtualQuery(address, out var region, (nuint)sizeof(MemoryRegion)) != 0 &&
        region.State == 0x1000 && region.Size >= size && (nuint)(address - region.Base) <= region.Size - size
            ? region.Protect : 0;

    private static bool VerifyMapCode(ReadOnlySpan<byte> code, int firstRva, MapEntries entries) =>
        Match(code, firstRva, entries.Load, [0x40, 0x55, 0x56, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57, 0x48, 0x81, 0xEC, 0x90, 0, 0, 0]) &&
        Match(code, firstRva, entries.Territory, [0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x7C, 0x24, 0x20, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20]);

    private static bool ContentCallMatches(ReadOnlySpan<byte> code, int firstRva, MapEntries entries)
    {
        var call = Slice(code, firstRva, entries.ContentCall, 5);
        return call.Length == 5 && call[0] == 0xE8 &&
            entries.ContentCall + 5 + BinaryPrimitives.ReadInt32LittleEndian(call[1..]) == entries.Content;
    }

    private static bool VerifyContentCode(ReadOnlySpan<byte> code, int firstRva, MapEntries entries) =>
        ContentCallMatches(code, firstRva, entries) &&
        Match(code, firstRva, entries.Content, [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9, 0x48, 0x81, 0xC1, 0xC0, 0, 0, 0]) &&
        Match(code, firstRva, entries.Finish, [0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24, 0x20, 0x57]);

    private static bool Match(ReadOnlySpan<byte> code, int firstRva, int rva, ReadOnlySpan<byte> expected) =>
        Slice(code, firstRva, rva, expected.Length).SequenceEqual(expected);

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> code, int firstRva, int rva, int length)
    {
        int offset = rva - firstRva;
        return offset < 0 || offset > code.Length - length ? default : code.Slice(offset, length);
    }

    internal void Load(GameMain* game, EventFramework* events, ushort id, uint filter)
    {
        ((delegate* unmanaged<GameMain*, uint, uint, byte, byte, byte, nint>)(image + entries.Load))(game, id, filter, 0, 1, 1);
        ((delegate* unmanaged<EventFramework*, ushort, nint>)(image + entries.Territory))(events, id);
    }

    internal void OpenContent(EventFramework* events, uint id) =>
        ((delegate* unmanaged<EventFramework*, uint, uint, uint, nint>)(image + entries.Content))(events, 0x80030000 + id, id, 0);

    internal void CloseContent(EventFramework* events, uint id) =>
        ((delegate* unmanaged<EventFramework*, uint, byte>)(image + entries.Finish))(events, 0x80030000 + id);
}
