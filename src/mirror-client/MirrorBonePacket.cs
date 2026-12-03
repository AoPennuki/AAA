using System.Numerics;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal static class MirrorBonePacket
{
    private const byte LocalPosition = BonePacketFormat.Position;
    private const byte LocalRotation = BonePacketFormat.Rotation;
    private const byte LocalScale = BonePacketFormat.Scale;

    internal static byte[] Encode(IReadOnlyList<MirrorBoneSample> bones, int count)
    {
        if (bones is null || bones.Count > count) throw Invalid();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteSorted(bones, count, writer);
        return stream.ToArray();
    }

    private static void WriteSorted(IReadOnlyList<MirrorBoneSample> bones, int count, BinaryWriter writer)
    {
        int previous = -1;
        foreach (var item in bones)
        {
            if (item is null) throw Invalid();
            byte mask = Mask(item);
            Validate(item, count, previous, mask);
            writer.Write(item.BoneIndex);
            writer.Write(mask);
            if (item.Position is { } position) WriteVector(writer, position);
            if (item.Rotation is { } rotation)
            {
                writer.Write(rotation.X);
                writer.Write(rotation.Y);
                writer.Write(rotation.Z);
                writer.Write(rotation.W);
            }
            if (item.Scale is { } scale) WriteVector(writer, scale);
            previous = item.BoneIndex;
        }
    }

    internal static IReadOnlyList<MirrorBoneSample> Decode(byte[] bytes, int count)
    {
        if (bytes.Length > count * BonePacketFormat.MaxRecordSize) throw Invalid();
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(stream);
        var bones = new List<MirrorBoneSample>();
        int previous = -1;
        try
        {
            while (stream.Position < stream.Length)
            {
                ushort index = reader.ReadUInt16();
                byte mask = reader.ReadByte();
                if (mask is 0 or > 7) throw Invalid();
                var item = new MirrorBoneSample(index,
                    (mask & LocalPosition) != 0 ? ReadVector(reader) : null,
                    (mask & LocalRotation) != 0
                        ? new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()) : null,
                    (mask & LocalScale) != 0 ? ReadVector(reader) : null);
                Validate(item, count, previous, mask);
                bones.Add(item);
                previous = index;
            }
        }
        catch (EndOfStreamException) { throw Invalid(); }
        return bones.AsReadOnly();
    }

    private static void Validate(MirrorBoneSample item, int count, int previous, byte mask)
    {
        if (item.BoneIndex >= count || item.BoneIndex <= previous || mask == 0 ||
            (item.Position is { } position && !MirrorActorPackets.Finite(position, 10_000)) ||
            (item.Rotation is { } rotation && !MirrorActorPackets.ValidRotation(rotation)) ||
            (item.Scale is { } scale && !MirrorActorPackets.Finite(scale, 100)))
            throw Invalid();
    }

    private static byte Mask(MirrorBoneSample item) => (byte)((item.Position.HasValue ? LocalPosition : 0) |
        (item.Rotation.HasValue ? LocalRotation : 0) | (item.Scale.HasValue ? LocalScale : 0));

    private static void WriteVector(BinaryWriter writer, Vector3 vector)
    {
        writer.Write(vector.X);
        writer.Write(vector.Y);
        writer.Write(vector.Z);
    }

    private static Vector3 ReadVector(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static JsonException Invalid() => new("Invalid bone data or out-of-order bone indices.");
}
