using System;
using System.Collections.Generic;
using TimelineRecorder.Entities;

namespace TimelineRecorder.Ui;

// Reuse the merged summary until its source keys, times or actors change.
internal sealed class DirectorTrackKeys<T> where T : class
{
	internal readonly record struct Row(TimelineActorEntity Entry, T Key, int Index, float Time, string DisplayName, int SourceIndex);
	private readonly List<Row> source = new();
	private readonly List<Row> ordered = new();
	public void Clear() { source.Clear(); ordered.Clear(); source.TrimExcess(); ordered.TrimExcess(); }

	public IReadOnlyList<Row> Refresh(IReadOnlyList<TimelineActorEntity> actors, Func<TimelineActorEntity, List<T>> keysFor, Func<T, float> timeFor)
		=> RefreshFiltered(actors, keysFor, timeFor, null);
	public IReadOnlyList<Row> RefreshFiltered(IReadOnlyList<TimelineActorEntity> actors, Func<TimelineActorEntity, List<T>> keysFor, Func<T, float> timeFor, Func<T, bool>? include)
	{
		bool dirty = false;
		int count = 0;
		foreach (var actor in actors)
		{
			var keys = keysFor(actor);
			for (int index = 0; index < keys.Count; index++)
			{
				if (include != null && !include(keys[index])) continue;
				var row = new Row(actor, keys[index], index, timeFor(keys[index]), actor.DisplayName, count);
				if (count >= source.Count) { source.Add(row); dirty = true; }
				else if (source[count] != row) { source[count] = row; dirty = true; }
				count++;
			}
		}
		if (source.Count > count) { source.RemoveRange(count, source.Count - count); dirty = true; }
		if (dirty)
		{
			ordered.Clear();
			ordered.AddRange(source);
			ordered.Sort(static (a, b) =>
			{
				int comparison = a.Time.CompareTo(b.Time);
				if (comparison == 0) comparison = StringComparer.Ordinal.Compare(a.DisplayName, b.DisplayName);
				return comparison != 0 ? comparison : a.SourceIndex.CompareTo(b.SourceIndex);
			});
			if (source.Count < source.Capacity / 4) source.TrimExcess();
			if (ordered.Count < ordered.Capacity / 4) ordered.TrimExcess();
		}
		return ordered;
	}
}
