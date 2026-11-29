using System;
using Brio.Resources;
using Lumina.Excel.Sheets;

namespace Brio.Game.Types;

// Host adapter for Brio's original OneOf<Weather,None> selector contract.
// No MessagePack/OneOf package is needed by the AAA project file format.
public sealed class WeatherUnion
{
	public Weather? Weather { get; }
	private WeatherUnion(Weather? weather) => Weather = weather;
	public T Match<T>(Func<Weather, T> weather, Func<object?, T> none) => Weather is { } row ? weather(row) : none(null);
	public static implicit operator WeatherUnion(Weather weather) => new(weather);
	public static implicit operator WeatherUnion(WeatherId id) => id.Id != 0 && GameDataProvider.Instance.GetExcelSheet<Weather>().TryGetRow(id.Id, out var row) ? new(row) : new(null);
}

public readonly record struct WeatherId(byte Id)
{
	public static implicit operator WeatherId(WeatherUnion weather) => weather.Match(row => new WeatherId((byte)row.RowId), _ => new(0));
}
