#nullable enable
using System;
using System.Diagnostics;

namespace Aaa.MapStageP1;

internal readonly unsafe record struct MapLayoutAbi(nint Image, int Tables, int Graphics, int Code)
{
    internal nint BgPart => Image + 0x2181C00 + Tables;
    internal nint Light => Image + 0x2182350 + Tables;
    internal nint Vfx => Image + 0x2182830 + Tables;
    internal nint SharedGroup => Image + 0x217FFA0 + Tables;
    internal nint CollisionBox => Image + 0x2183E60 + Tables;
    internal nint Decal => Image + 0x21825C0 + Tables;
    internal nint BgGraphics => Image + 0x216B798 + Graphics;
    internal nint VfxGraphics => Image + 0x216BC80 + Graphics;
    internal nint LightGraphics => Image + 0x216A0C0 + Graphics;
    internal nint DecalGraphics => Image + 0x216B608 + Graphics;
    internal nint Entry(int rva) => Image + rva + Code;

    internal static MapLayoutAbi? ResolveCurrent()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
        using var process = Process.GetCurrentProcess();
        var module = process.MainModule;
        if (module == null || !string.Equals(module.ModuleName, "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase) ||
            module.ModuleMemorySize < 0x2183E60 + 64 * sizeof(nint)) return null;

        // The two observed layouts relocate tables and code by different amounts.
        // Confirm per-kind vtable slots and their actual field access before using them.
        MapLayoutAbi first = new(module.BaseAddress, 0, 0, 0);
        if (first.Matches()) return first;
        MapLayoutAbi second = new(module.BaseAddress, -0x1438, -0x1020, -0xDB0);
        return second.Matches() ? second : null;
    }

    private bool Matches() =>
        ((nint*)BgPart)[36] == Entry(0x769FA0) &&
        ((nint*)CollisionBox)[36] == Entry(0x7437A0) &&
        ((nint*)Light)[45] == Entry(0x769760) &&
        ((nint*)SharedGroup)[46] == Entry(0x702A80) &&
        Match(Entry(0x769FA0), [0x48, 0x8B, 0x41, 0x38, 0x48, 0x85, 0xC0, 0x74]) &&
        Match(Entry(0x7437A0), [0x48, 0x8B, 0x41, 0x30, 0x48, 0x85, 0xC0, 0x74]) &&
        Match(Entry(0x769760), [0x0F, 0x10, 0x41, 0x3C, 0x48, 0x8B, 0xC2, 0x0F, 0x11, 0x02, 0xC3]);

    internal static bool Match(nint address, ReadOnlySpan<byte> bytes) =>
        new ReadOnlySpan<byte>((void*)address, bytes.Length).SequenceEqual(bytes);
}
