#nullable enable
using System;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private long roomWorldTimeEdit, roomWorldWeatherEdit, roomWorldDirectorEdit;
    private float roomWorldDirectorDuration;

    internal long ReadRoomWorldEdit(bool time) => time ? roomWorldTimeEdit : roomWorldWeatherEdit;

    internal bool ReadsWorldFromRoomDirector(bool time) => roomDirectorOwnsPlayback &&
        timelineWorldFrame is { } timeline &&
        (time ? timeline.ApplyTime && directWorldFrame?.ApplyTime != true
            : timeline.ApplyWeather && (directWorldFrame?.ApplyWeather != true || !PreviewWeatherInCurrentSky));

    internal RoomWorldPlaybackSource? ReadRoomWorldPlayback(bool time)
    {
        if (time && IsDirectTimePlaying && directWorldFrame is { ApplyTime: true } direct)
            return new(RoomWorldPlaybackOrigin.DirectTime, roomWorldTimeEdit, direct.TimeSpeed, 0, false);
        if (!time && IsDirectWeatherPlaying && directWeatherSequence is { Length: > 0 } sequence)
            return new(RoomWorldPlaybackOrigin.WeatherSequence, roomWorldWeatherEdit, WorldTimeline.WeatherPlaybackSpeed,
                sequence[^1].End, LoopDirectWeather);
        if (!IsDirectorPlaying || roomDirectorOwnsPlayback || roomWorldDirectorDuration <= 0 ||
            (time ? directWorldFrame?.ApplyTime == true : directWorldFrame?.ApplyWeather == true && PreviewWeatherInCurrentSky) ||
            !WorldTimeline.Keyframes.Exists(key => time ? key.ApplyTime : key.ApplyWeather)) return null;
        return new(RoomWorldPlaybackOrigin.Director, roomWorldDirectorEdit, 1, roomWorldDirectorDuration, LoopDirectorPlayback);
    }

    internal RoomWorldPlayback CaptureRoomWorldPlayback(RoomWorldPlaybackSource source, long relayNow, bool time)
    {
        switch (source.Origin)
        {
            case RoomWorldPlaybackOrigin.DirectTime:
                return new(relayNow, 0, 1, 0, false,
                    [new(0, directMinute * 60, directWorldFrame!.DayOfMonth, source.Speed)]);
            case RoomWorldPlaybackOrigin.WeatherSequence:
                var sequence = directWeatherSequence!;
                var keys = new RoomWorldPlaybackKey[Math.Min(sequence.Length, RoomWorldPlayback.KeyLimit + 1)];
                for (int i = 0; i < keys.Length; i++)
                    keys[i] = new(i == 0 ? 0 : sequence[i - 1].End, sequence[i].WeatherId, 0, 0);
                return new(relayNow, directWeatherSeconds, source.Speed, source.Duration, source.Loop, keys);
            default:
                var track = WorldTimeline.Keyframes.Where(key => (time ? key.ApplyTime : key.ApplyWeather) && key.Time <= source.Duration)
                    .Take(RoomWorldPlayback.KeyLimit + 1)
                    .Select(key => new RoomWorldPlaybackKey(key.Time, time ? key.SecondOfDay : key.WeatherId,
                        time ? key.DayOfMonth : 0, time && key.PlayTime ? key.TimeSpeed : 0)).ToArray();
                return new(relayNow, directorPlaybackTime, source.Speed, source.Duration, source.Loop, track);
        }
    }
}
