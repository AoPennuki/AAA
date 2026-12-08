#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game;

internal sealed class HyDutyAtmosphere
{
    internal readonly record struct Weather(byte Id, float Transition);
    private (Weather Original, byte Applied)? weather;
    private (ushort Original, ushort Applied)? music;

    internal static AaaDutyPhase? Resolve(IEnumerable<AaaDutyPhase> catalog, AaaDutyPhase observed,
        ReadOnlySpan<AaaDutyFestival> localFestivals)
    {
        if (!observed.Festivals.AsSpan().SequenceEqual(localFestivals)) return null;
        var matching = catalog.Where(phase => phase.Weather == observed.Weather &&
            phase.Festivals.AsSpan().SequenceEqual(observed.Festivals)).ToArray();
        if (matching.Length == 0) return null;
        return observed.TerritoryBgm.HasValue && matching.Any(phase => phase.TerritoryBgm == observed.TerritoryBgm)
            ? observed : observed with { TerritoryBgm = null };
    }

    internal void Update(AaaDutyPhase? desired, Weather currentWeather, ushort? currentMusic, bool allowWeather,
        Action<Weather> writeWeather, Action<ushort> writeMusic)
    {
        if (allowWeather)
        {
            if (desired == null)
            {
                if (weather is { } prior && prior.Applied == currentWeather.Id) writeWeather(prior.Original);
                weather = null;
            }
            else if (desired.Weather != currentWeather.Id)
            {
                var original = weather is { } prior && prior.Applied == currentWeather.Id ? prior.Original : currentWeather;
                writeWeather(new(desired.Weather, .5f));
                weather = (original, desired.Weather);
            }
        }

        if (desired?.TerritoryBgm is not ushort requested)
        {
            if (music is { } prior && prior.Applied == currentMusic) writeMusic(prior.Original);
            music = null;
        }
        else if (currentMusic is ushort current && current != requested)
        {
            var original = music is { } prior && prior.Applied == current ? prior.Original : current;
            writeMusic(requested);
            music = (original, requested);
        }
    }
}
