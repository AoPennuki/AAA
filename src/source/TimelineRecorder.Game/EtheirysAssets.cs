#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using Lumina.Data.Files;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal static class EtheirysAssets
{
    internal const string Model = "bgcommon/nature/earth/bgparts/earth01.mdl";
    internal const string Material = "bgcommon/nature/earth/material/earth01a.mtrl";
    internal const string Group = "bgcommon/nature/earth/shared/for_bg/earth01.sgb";
    internal const string StaticModel = "bgcommon/nature/earth/bgparts/aaaet01.mdl";
    internal const string PausedModel = "bgcommon/nature/earth/bgparts/aaep001.mdl";
    internal const string PausedMaterial = "bgcommon/nature/earth/material/aaep001a.mtrl";
    internal const string PausedGroup = "bgcommon/nature/earth/shared/for_bg/aaep001.sgb";

    internal static string SourceModelPath(string path) =>
        path.Equals(StaticModel, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(PausedModel, StringComparison.OrdinalIgnoreCase) ? Model : path;

    internal static bool CanPause(SceneObjectEntry entry) => entry.Kind switch
    {
        SceneObjectKind.Model => !entry.IsAssembly && Model.Equals(entry.Path, StringComparison.OrdinalIgnoreCase),
        SceneObjectKind.Furniture => Group.Equals(entry.Path, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    internal static byte[] ModelVariant(MdlFile model)
    {
        if (!model.ModelHeader.BgUvScrollEnabled || model.MaterialNameOffsets.Length != 1 ||
            !ZeroTerminatedEquals(model.Strings, checked((int)model.MaterialNameOffsets[0]), Material))
            throw new InvalidDataException("亚伊太利斯模型的材质引用已变化。");
        return ReplaceReference(model.Data, Material, PausedMaterial);
    }

    internal static byte[] MaterialVariant(MtrlFile material)
    {
        // bguvscroll multiplies this float4 by time for the surface and cloud UVs.
        const uint uvVelocity = 0x9A696A17;
        var entries = material.Constants.Where(c => c.ConstantId == uvVelocity).ToArray();
        if (!ZeroTerminatedEquals(material.Strings, material.FileHeader.ShaderPackageNameOffset, "bguvscroll.shpk") ||
            entries.Length != 1 || entries[0].ValueSize != 16 || (entries[0].ValueOffset & 3) != 0 ||
            entries[0].ValueOffset + 16 > material.MaterialHeader.ShaderValueListSize ||
            material.FileHeader.FileSize != material.Data.Length)
            throw new InvalidDataException("亚伊太利斯材质的 UV 参数格式已变化。");

        var data = (byte[])material.Data.Clone();
        int offset = checked(data.Length - material.MaterialHeader.ShaderValueListSize + entries[0].ValueOffset);
        for (int i = 0; i < 4; ++i)
        {
            var stored = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset + i * 4));
            if (!float.IsFinite(stored) || stored != material.ShaderValues[entries[0].ValueOffset / 4 + i])
                throw new InvalidDataException("无法读取亚伊太利斯材质的 UV 速度。");
        }
        data.AsSpan(offset, 16).Clear();
        return data;
    }

    internal static byte[] GroupVariant(byte[] group) => ReplaceReference(group, Model, PausedModel);

    private static bool ZeroTerminatedEquals(byte[] strings, int offset, string name)
    {
        var expected = Encoding.UTF8.GetBytes(name + '\0');
        return offset >= 0 && offset <= strings.Length - expected.Length &&
            strings.AsSpan(offset, expected.Length).SequenceEqual(expected);
    }

    private static byte[] ReplaceReference(byte[] source, string from, string to)
    {
        // Keep the original relative offsets, geometry, VFX and timeline records.
        var previous = Encoding.UTF8.GetBytes(from + '\0');
        var next = Encoding.UTF8.GetBytes(to + '\0');
        int offset = source.AsSpan().IndexOf(previous);
        if (previous.Length != next.Length || offset < 0 || source.AsSpan(offset + 1).IndexOf(previous) >= 0)
            throw new InvalidDataException("无法唯一识别亚伊太利斯的资源引用。");
        var data = (byte[])source.Clone();
        next.CopyTo(data, offset);
        return data;
    }
}
