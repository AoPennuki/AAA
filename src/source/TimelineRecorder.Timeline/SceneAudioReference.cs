#nullable enable
using System;
using System.IO;

namespace TimelineRecorder.Timeline;

public sealed record SceneAudioReference(string FilePath, float StartTime = 0f, float Volume = 1f)
{
    internal const float MaxStartTime = 24 * 60 * 60;
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".mp3";

    internal SceneAudioReference? Normalize() =>
        string.IsNullOrWhiteSpace(FilePath) || !Supports(FilePath) ? null :
        this with
        {
            StartTime = float.IsFinite(StartTime) ? Math.Clamp(StartTime, 0, MaxStartTime) : 0,
            Volume = float.IsFinite(Volume) ? Math.Clamp(Volume, 0, 1) : 1,
        };
}
