#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace TimelineRecorder.Game;

// Matches a native visual created inside this mirror's animation call to one
// recorded effect. A match never owns, pauses or destroys the engine's effect.
internal sealed class NativeMirrorAnimationVfx(TimeProvider? clock = null)
{
    internal const int SourceToleranceMs = 40;
    private const int MaximumObservations = 128;
    private static readonly TimeSpan ObservationLifetime = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ResourceGrace = TimeSpan.FromMilliseconds(100);

    internal enum Match { NoMatch, AwaitingNativeResource, ReuseNative }

    internal readonly record struct Owner(nint Address, long Generation, long RendererRevision);
    private readonly record struct Observation(Owner Owner, string Asset, long SourceTimeMs, long SeenAt);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<nint, Observation> candidates = [];
    private readonly object gate = new();
    [ThreadStatic] private static Capture? current;

    private sealed class Capture(NativeMirrorAnimationVfx sink, Owner owner, long sourceTimeMs, Capture? previous) : IDisposable
    {
        internal NativeMirrorAnimationVfx Sink { get; } = sink;
        internal Owner Owner { get; } = owner;
        internal long SourceTimeMs { get; } = sourceTimeMs;
        public void Dispose()
        {
            if (ReferenceEquals(current, this)) current = previous;
        }
    }

    internal IDisposable? Observe(Owner owner, long sourceTimeMs)
    {
        if (owner.Address == 0 || owner.Generation <= 0 || owner.RendererRevision <= 0 || sourceTimeMs < 0)
            return null;
        return current = new(this, owner, sourceTimeMs, current);
    }

    internal bool Observes(nint caster, nint target) => TryCurrent(caster, target) != null;

    private Capture? TryCurrent(nint caster, nint target) =>
        current is { } selected && ReferenceEquals(selected.Sink, this) &&
        selected.Owner.Address == caster && (target == 0 || caster == target) ? selected : null;

    internal void Created(nint handle, nint caster, nint target, string asset)
    {
        if (handle == 0 || TryCurrent(caster, target) is not { } selected) return;
        lock (gate)
        {
            long now = time.GetTimestamp();
            Trim(now);
            if (candidates.Count >= MaximumObservations && !candidates.ContainsKey(handle)) return;
            candidates[handle] = new(selected.Owner, asset, selected.SourceTimeMs, now);
        }
    }

    internal void Removed(nint handle)
    {
        lock (gate) candidates.Remove(handle);
    }

    internal void Forget(Owner owner)
    {
        lock (gate)
            foreach (var handle in candidates.Where(item => item.Value.Owner.Address == owner.Address &&
                item.Value.Owner.Generation == owner.Generation).Select(item => item.Key).ToArray())
                candidates.Remove(handle);
    }

    internal Match MatchEffect(Owner owner, string asset, long sourceTimeMs, Func<nint, bool>? isActive = null)
    {
        lock (gate)
        {
            long now = time.GetTimestamp();
            Trim(now);
            nint match = 0;
            long seenAt = 0;
            foreach (var (handle, effect) in candidates)
            {
                if (owner != effect.Owner || !StringComparer.Ordinal.Equals(effect.Asset, asset) ||
                    Math.Abs(effect.SourceTimeMs - sourceTimeMs) > SourceToleranceMs) continue;
                if (match != 0) return Match.NoMatch;
                match = handle;
                seenAt = effect.SeenAt;
            }
            // The destructor removes the candidate under this same lock before
            // releasing the native allocation. Never query an untracked handle.
            if (match == 0) return Match.NoMatch;
            if (isActive?.Invoke(match) == false)
            {
                if (time.GetElapsedTime(seenAt, now) < ResourceGrace) return Match.AwaitingNativeResource;
                candidates.Remove(match);
                return Match.NoMatch;
            }
            return candidates.Remove(match) ? Match.ReuseNative : Match.NoMatch;
        }
    }

    private void Trim(long now)
    {
        foreach (var (handle, effect) in candidates)
            if (time.GetElapsedTime(effect.SeenAt, now) >= ObservationLifetime)
                candidates.Remove(handle);
    }
}
