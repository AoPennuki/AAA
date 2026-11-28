#nullable enable
using System;
using System.Collections.Generic;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal enum BoneNameMode { Original, Chinese, English, Japanese }

internal static class BoneNames
{
    private static readonly Lazy<Dictionary<string, string?[]>> translations = new(Load);

    internal static string Get(string name, BoneNameMode mode)
    {
        if (mode == BoneNameMode.Original || !translations.Value.TryGetValue(name, out var row)) return name;
        int column = (int)mode - 1;
        return row is not null && (uint)column < (uint)row.Length ? row[column] ?? name : name;
    }

    internal static string Label(ActorBoneId bone, BoneNameMode mode) => $"{Get(bone.Name, mode)} [{bone.Partial}]";

    private static Dictionary<string, string?[]> Load() =>
        LocalReferenceData.Read<Dictionary<string, string?[]>>("BoneNames.json") ?? new();
}
