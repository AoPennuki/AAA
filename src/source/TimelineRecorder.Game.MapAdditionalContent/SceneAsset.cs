#nullable enable
using System.Buffers.Binary;
using System.Text;
using System.Numerics;
using System;
using System.IO;
using System.Linq;

namespace Aaa.MapAdditionalContent;

internal sealed class SceneAsset(byte[] data, bool readRenderPlacements = false)
{
    internal sealed record Filter(uint Key, ushort Territory, ushort Content);
    internal readonly record struct Placement(Vector3 Position, Vector3 Rotation, Vector3 Scale);
    internal sealed record Instance(int Type, uint Key, string? Prefab, Placement Transform, string? RenderPath = null, bool HasModelCollision = false, bool AuthoredModelVisible = false);
    internal sealed record Layer(uint Group, ushort Key, uint FileId, string Name, ushort Festival, ushort Phase, byte Rule,
        uint[] FilterKeys, bool Ordinary, Instance[] Instances)
    {
        internal bool Includes(uint key) => Ordinary && (Rule switch
        {
            0 => true,
            1 => FilterKeys.Contains(key),
            2 => !FilterKeys.Contains(key),
            _ => false
        });
    }

    internal string[] GroupPaths()
    {
        var scene = Section("LVB1", "SCN1");
        int table = Relative(scene, 20);
        int count = Count(scene + 24, 128);
        return Enumerable.Range(0, count).Select(i => Str(Relative(table, i * 4))).ToArray();
    }

    internal Filter[] Filters()
    {
        var scene = Section("LVB1", "SCN1");
        int list = Relative(scene, 12);
        int table = Relative(list, 0);
        int count = Count(list + 4, 1024);
        return Enumerable.Range(0, count).Select(i => table + i * 28)
            .Select(offset => new Filter(U32(offset + 4), U16(offset + 16), U16(offset + 18))).ToArray();
    }

    internal Layer[] GroupLayers() => Layers(Section("LGB1", "LGP1"));

    internal Layer[] PrefabLayers()
    {
        int scene = Section("SGB1", "SCN1");
        int table = Relative(scene, 0);
        return Enumerable.Range(0, Count(scene + 4, 32)).SelectMany(i => Layers(table + i * 16)).ToArray();
    }

    private Layer[] Layers(int group)
    {
        uint id = U32(group);
        int table = Relative(group, 8);
        int count = Count(group + 12, 8192);
        return Enumerable.Range(0, count).Select(i => ReadLayer(id, Relative(table, i * 4))).ToArray();
    }

    private Layer ReadLayer(uint group, int layer)
    {
        int filter = Relative(layer, 20);
        uint rule = U32(filter);
        // The client resolves this list from the filter record, not the layer header.
        int list = Relative(filter, 4);
        int instanceTable = Relative(layer, 8);
        var filterKeys = Enumerable.Range(0, Count(filter + 8, 4096)).Select(i => U32(list + i * 4)).ToArray();
        int n = Count(layer + 12, 250_000);
        var instances = new Instance[n];
        for (int i = 0; i < n; i++)
        {
            int instance = Relative(instanceTable, i * 4);
            int type = I32(instance);
            bool hasRenderPath = readRenderPlacements && (type is 1 or 4);
            var transform = type == 6 || hasRenderPath
                ? new Placement(ReadVector(instance + 12), ReadVector(instance + 24), ReadVector(instance + 36))
                : default;
            string? renderPath = hasRenderPath && I32(instance + 48) != 0
                ? Str(Relative(instance, 48)) : null;
            instances[i] = new(type, U32(instance + 4), type == 6 ? Str(Relative(instance, 48)) : null,
                transform, renderPath, hasRenderPath && type == 1 &&
                (I32(instance + 56) != 0 || (I32(instance + 52) != 0 && Str(Relative(instance, 52)).Length != 0)),
                hasRenderPath && type == 1 && data[instance + 72] != 0);
        }

        ushort festival = U16(layer + 24);
        bool ordinary = festival == 0 && data[layer + 28] == 0 && data[layer + 32] == 0;
        return new(group, U16(layer), U32(layer), Str(Relative(layer, 4)), festival, U16(layer + 26),
            rule <= 2 ? (byte)rule : (byte)255, filterKeys, ordinary, instances);
    }

    private int Section(string fileMagic, string expectedSection)
    {
        if (data.Length < 20 || !data.AsSpan(0, 4).SequenceEqual(Encoding.ASCII.GetBytes(fileMagic)) ||
            U32(4) != data.Length || U32(8) == 0 ||
            !data.AsSpan(12, 4).SequenceEqual(Encoding.ASCII.GetBytes(expectedSection)))
            throw new InvalidDataException($"Unexpected {fileMagic}/{expectedSection} asset header.");
        return 20;
    }

    private int Relative(int address, int field) => checked(address + I32(address + field));

    private int Count(int offset, int maximum)
    {
        int count = I32(offset);
        return count >= 0 && count <= maximum ? count : throw new InvalidDataException("Asset table count is invalid.");
    }

    private string Str(int offset)
    {
        var tail = data.AsSpan(offset);
        int end = tail[..Math.Min(tail.Length, 2048)].IndexOf((byte)0);
        if (end < 0) throw new InvalidDataException("Asset string is not terminated.");
        return Encoding.UTF8.GetString(tail[..end]);
    }

    private Vector3 ReadVector(int start) => new(ReadFloat(start), ReadFloat(start + 4), ReadFloat(start + 8));

    private float ReadFloat(int offset)
    {
        float value = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset, 4));
        if (!float.IsFinite(value)) throw new InvalidDataException("SharedGroup transform is not finite.");
        return value;
    }

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
}
