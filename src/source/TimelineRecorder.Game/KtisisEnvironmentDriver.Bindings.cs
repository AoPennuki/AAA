using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TimelineRecorder.Game;

internal static class EnvironmentBindings
{
    // EnvModule's EnvStateCopy call. The destination is &EnvManager.EnvState (rbx+0x58).
    // This 737-byte leaf copies the fields of the 0x2F8 state and has no relocations.
    private static readonly byte[] StateCopyDigest =
        Convert.FromHexString("1743FC0260D4C569FF30B405F107F1AAAF0B763C2D82AB86E45A12890CC95889");

    internal static bool TryFindStateCopy(ReadOnlySpan<byte> text, out int target)
    {
        target = -1;
        ReadOnlySpan<byte> before = [0x48, 0x8D, 0x4B, 0x58, 0x48, 0x8B, 0xD6, 0xE8];
        ReadOnlySpan<byte> after = [0x49, 0x3B, 0xF5, 0x75, 0x0D, 0x80, 0x7B, 0x26, 0x00];
        int site = -1;
        int start = 0;
        while (start < text.Length)
        {
            int found = text[start..].IndexOf(before);
            if (found < 0) break;
            int next = start + found + before.Length;
            if (next <= text.Length - sizeof(int) - after.Length && text[(next + sizeof(int))..].StartsWith(after))
            {
                if (site >= 0) return false;
                site = next;
            }
            start += found + 1;
        }
        if (site < 0) return false;
        long offset = (long)site + sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(text[site..]);
        const int bodyLength = 737;
        if (offset < 0 || offset > text.Length - bodyLength) return false;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(text.Slice((int)offset, bodyLength), digest);
        if (!digest.SequenceEqual(StateCopyDigest)) return false;
        target = (int)offset;
        return true;
    }

    internal static bool HasWaterClocks(ReadOnlySpan<byte> text)
    {
        // Ktisis WaterRendererEx uses four private fields. The native update must
        // read the first two clocks and write all four at the expected offsets.
        ReadOnlySpan<byte> reads = [0xF3, 0x0F, 0x10, 0x81, 0x40, 0x01, 0x00, 0x00,
                                    0xF3, 0x0F, 0x10, 0xB1, 0x44, 0x01, 0x00, 0x00];
        int start = text.IndexOf(reads);
        if (start < 0 || start > text.Length - 0x29B || text[(start + 1)..].IndexOf(reads) >= 0) return false;
        var clocks = text[start..];
        return clocks[0x06F..].StartsWith((ReadOnlySpan<byte>)[0xF3, 0x44, 0x0F, 0x11, 0xA3, 0x40, 0x01, 0x00, 0x00])
            && clocks[0x0DA..].StartsWith((ReadOnlySpan<byte>)[0xF3, 0x0F, 0x11, 0x83, 0x44, 0x01, 0x00, 0x00])
            && clocks[0x266..].StartsWith((ReadOnlySpan<byte>)[0xF3, 0x44, 0x0F, 0x11, 0xA3, 0x48, 0x01, 0x00, 0x00])
            && clocks[0x292..].StartsWith((ReadOnlySpan<byte>)[0xF3, 0x44, 0x0F, 0x11, 0xA3, 0x4C, 0x01, 0x00, 0x00]);
    }
}
