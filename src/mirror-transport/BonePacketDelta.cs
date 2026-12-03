using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class BonePacketFormat
{
    internal const int MaxBones = 512;
    internal const byte Position = 1;
    internal const byte Rotation = 2;
    internal const byte Scale = 4;
    internal const int HeaderSize = sizeof(ushort) + sizeof(byte);
    internal const int MaxRecordSize = HeaderSize + 10 * sizeof(float);

    internal static int? ReadProfileCount(JsonElement profile) =>
        profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("bones", out var bones) &&
        bones.ValueKind == JsonValueKind.Array && bones.GetArrayLength() <= MaxBones
            ? bones.GetArrayLength() : null;

    internal static bool ValidRotation(Quaternion rotation) => rotation.LengthSquared() is >= .9f and <= 1.1f;

    internal static int RecordSize(byte mask) => HeaderSize +
        ((mask & Position) != 0 ? 3 * sizeof(float) : 0) +
        ((mask & Rotation) != 0 ? 4 * sizeof(float) : 0) +
        ((mask & Scale) != 0 ? 3 * sizeof(float) : 0);
}

// The records have the same layout as a full pose. Within a delta, a zero
// mask deletes that index. A replacement mask also clears any absent channel.
internal static class BonePacketDelta
{
    private readonly record struct Record(int Offset, int Length)
    {
        internal ReadOnlySpan<byte> Bytes(ReadOnlySpan<byte> source) => source.Slice(Offset, Length);
    }

    internal static byte[]? Create(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> current)
    {
        Span<Record> before = stackalloc Record[BonePacketFormat.MaxBones];
        Span<Record> after = stackalloc Record[BonePacketFormat.MaxBones];
        if (!TryIndex(baseline, before) || !TryIndex(current, after)) return null;

        var output = new ArrayBufferWriter<byte>();
        for (int index = 0; index < after.Length; index++)
        {
            var old = before[index].Bytes(baseline);
            var next = after[index].Bytes(current);
            if (old.SequenceEqual(next)) continue;
            if (next.IsEmpty)
            {
                var header = output.GetSpan(BonePacketFormat.HeaderSize);
                BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)index);
                header[2] = 0;
                output.Advance(BonePacketFormat.HeaderSize);
            }
            else output.Write(next);
            if (output.WrittenCount >= current.Length) return null;
        }
        return output.WrittenCount != 0 ? output.WrittenSpan.ToArray() : null;
    }

    internal static byte[]? Apply(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> delta, int count)
    {
        if (count is < 1 or > BonePacketFormat.MaxBones) return null;
        Span<Record> before = stackalloc Record[count];
        Span<Record> edits = stackalloc Record[count];
        if (!TryIndex(baseline, before) || !TryIndex(delta, edits, editsOnly: true)) return null;

        var output = new ArrayBufferWriter<byte>(baseline.Length);
        for (int index = 0; index < before.Length; index++)
        {
            if (edits[index].Length == 0)
            {
                output.Write(before[index].Bytes(baseline));
                continue;
            }

            var edit = edits[index].Bytes(delta);
            if (edit[2] != 0) output.Write(edit);
            else if (before[index].Length == 0) return null;
        }
        return output.WrittenCount != 0 ? output.WrittenSpan.ToArray() : null;
    }

    private static bool TryIndex(ReadOnlySpan<byte> packet, Span<Record> records, bool editsOnly = false)
    {
        if (packet.IsEmpty || packet.Length > records.Length * BonePacketFormat.MaxRecordSize) return false;
        records.Clear();
        int previous = -1;
        int offset = 0;
        while (offset < packet.Length)
        {
            var remaining = packet[offset..];
            if (remaining.Length < BonePacketFormat.HeaderSize) return false;
            int index = BinaryPrimitives.ReadUInt16LittleEndian(remaining);
            byte mask = remaining[2];
            int bytes = BonePacketFormat.RecordSize(mask);
            if (index >= records.Length || index <= previous || mask > 7 || (!editsOnly && mask == 0) ||
                remaining.Length < bytes || (editsOnly && !ValidEdit(mask, remaining[BonePacketFormat.HeaderSize..bytes])))
                return false;
            records[index] = new(offset, bytes);
            previous = index;
            offset += bytes;
        }
        return true;
    }

    private static bool ValidEdit(byte mask, ReadOnlySpan<byte> values)
    {
        if ((mask & BonePacketFormat.Position) != 0)
        {
            if (!ValidVector(values, 10_000)) return false;
            values = values[12..];
        }
        if ((mask & BonePacketFormat.Rotation) != 0)
        {
            if (!BonePacketFormat.ValidRotation(new(ReadFloat(values), ReadFloat(values[4..]),
                ReadFloat(values[8..]), ReadFloat(values[12..])))) return false;
            values = values[16..];
        }
        return (mask & BonePacketFormat.Scale) == 0 || ValidVector(values, 100);
    }

    private static bool ValidVector(ReadOnlySpan<byte> value, float bound) =>
        MathF.Abs(ReadFloat(value)) <= bound && MathF.Abs(ReadFloat(value[4..])) <= bound &&
        MathF.Abs(ReadFloat(value[8..])) <= bound;

    private static float ReadFloat(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadSingleLittleEndian(bytes);
}
