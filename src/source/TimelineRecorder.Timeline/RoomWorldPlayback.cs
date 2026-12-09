#nullable enable
using System;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

internal readonly record struct RoomWorldPlaybackKey(double At, double Value, int Day, double TimeRate);

internal sealed record RoomWorldPlayback(long RelayStart, double Cursor, double Speed, double Duration, bool Loop,
    RoomWorldPlaybackKey[] Keys)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesUtcClock { get; init; }

    internal const int KeyLimit = 384;

    internal bool IsValid(bool time)
    {
        if (RelayStart <= 0 || UsesUtcClock && RelayStart > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ||
            !double.IsFinite(Cursor) || Cursor < 0 ||
            Speed is not (>= .01 and <= 10) || !double.IsFinite(Duration) || Duration < 0 ||
            Loop && Duration <= 0 || Keys is not { Length: > 0 and <= KeyLimit })
            return false;
        double previous = 0;
        foreach (var key in Keys)
        {
            if (!double.IsFinite(key.At) || key.At < previous ||
                Duration > 0 && key.At > Duration ||
                (time ? key.Value is not (>= 0 and < 86400) || key.Day is < 1 or > 32 ||
                    key.TimeRate is not (0 or >= .01 and <= 1440)
                    : key.Value is not (>= 0 and <= 255) || key.Value != Math.Truncate(key.Value) ||
                        key.Day != 0 || key.TimeRate != 0))
                return false;
            previous = key.At;
        }
        return true;
    }

    internal (int Value, int Day)? Sample(double relayNow, bool time)
    {
        double cursor = Cursor + Math.Max(0, relayNow - RelayStart) * Speed / 1000;
        if (Duration > 0) cursor = Loop ? cursor % Duration : Math.Min(cursor, Duration);
        int low = 0, high = Keys.Length;
        while (low < high)
        {
            int index = low + (high - low) / 2;
            if (Keys[index].At <= cursor) low = index + 1;
            else high = index;
        }
        if (low == 0) return null;
        var key = Keys[low - 1];
        double value = time && key.TimeRate > 0
            ? Anamnesis.TimePlayback.Advance(key.Value / 60d, cursor - key.At, key.TimeRate) * 60d
            : key.Value;
        int rounded = (int)(value + .0000001);
        return (time ? Math.Min(86399, rounded) : rounded, key.Day);
    }
}

internal enum RoomWorldPlaybackOrigin { DirectTime, WeatherSequence, Director }

internal readonly record struct RoomWorldPlaybackSource(RoomWorldPlaybackOrigin Origin, long Revision, double Speed,
    double Duration, bool Loop);
