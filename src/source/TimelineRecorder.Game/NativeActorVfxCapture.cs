#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace TimelineRecorder.Game;

// Transfers ownership-free notifications from the native VFX thread to the framework thread.
internal sealed class NativeActorVfxCapture(Action<int>? onOverflow = null)
{
    internal readonly record struct Change(string Instance, nint Target, string Path, bool Started, long Timestamp,
        bool NativeSelfAttachment);
    private readonly Dictionary<nint, List<Watch>> actors = new();
    private readonly object gate = new();
    private readonly Action<int>? reportOverflow = onOverflow;
    private long nextInstance;
    private long nextOverflowLog;
    private int missedStarts;

    internal Watch Observe(nint actor)
    {
        lock (gate)
        {
            if (!actors.TryGetValue(actor, out var watches)) actors.Add(actor, watches = []);
            var watch = new Watch(this, actor);
            watches.Add(watch);
            return watch;
        }
    }

    internal bool Observes(nint actor) { lock (gate) return actors.ContainsKey(actor); }

    internal bool HasParticipant(nint caster, nint target)
    {
        lock (gate) return actors.ContainsKey(caster) || actors.ContainsKey(target);
    }

    internal void Created(nint handle, nint caster, nint target, string path)
    {
        if (handle == 0) return;
        long timestamp = Stopwatch.GetTimestamp();
        lock (gate)
        {
            // Keep the caster/target pair when the caster is shared. An impact
            // can also belong to a watched recipient with no shared caster.
            bool casterObserved = actors.TryGetValue(caster, out var watches);
            if (!casterObserved && !actors.TryGetValue(target, out watches)) return;
            var change = new Change("native-" + (++nextInstance).ToString("X"),
                !casterObserved || target == caster ? 0 : target, path, true, timestamp,
                casterObserved && (target == 0 || target == caster));
            foreach (var watch in watches) watch.Add(handle, change);
        }
    }

    internal void Destroyed(nint handle)
    {
        long timestamp = Stopwatch.GetTimestamp();
        lock (gate)
            foreach (var watches in actors.Values)
                foreach (var watch in watches) watch.Remove(handle, timestamp);
    }

    internal sealed class Watch(NativeActorVfxCapture capture, nint actor) : IDisposable
    {
        private const int Capacity = 256;
        private readonly Dictionary<nint, Change> active = new();
        private readonly Queue<Change> pending = new();

        internal void Add(nint handle, Change change)
        {
            if (active.ContainsKey(handle)) return;
            if (active.Count >= Capacity || pending.Count >= Capacity * 2)
            {
                capture.missedStarts++;
                return;
            }
            active.Add(handle, change);
            pending.Enqueue(change);
        }

        internal void Remove(nint handle, long timestamp)
        {
            if (active.Remove(handle, out var change))
                pending.Enqueue(change with { Started = false, Timestamp = timestamp });
        }

        internal Change[] Drain()
        {
            lock (capture.gate)
            {
                long now = Environment.TickCount64;
                if (capture.missedStarts != 0 && now >= capture.nextOverflowLog)
                {
                    capture.reportOverflow?.Invoke(capture.missedStarts);
                    capture.missedStarts = 0;
                    capture.nextOverflowLog = now + 5000;
                }
                if (pending.Count == 0) return [];
                var changes = pending.ToArray();
                pending.Clear();
                return changes;
            }
        }

        public void Dispose()
        {
            lock (capture.gate)
            {
                if (capture.actors.TryGetValue(actor, out var watches) && watches.Remove(this) && watches.Count == 0)
                    capture.actors.Remove(actor);
                active.Clear();
                pending.Clear();
            }
        }
    }
}
