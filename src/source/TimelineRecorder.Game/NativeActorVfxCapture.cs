#nullable enable
using System;
using System.Collections.Generic;

namespace TimelineRecorder.Game;

// Transfers ownership-free notifications from the native VFX thread to the framework thread.
internal sealed class NativeActorVfxCapture
{
    internal readonly record struct Change(string Instance, nint Target, string Path, bool Started);
    private readonly Dictionary<nint, List<Watch>> actors = new();
    private readonly object gate = new();
    private long nextInstance;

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

    internal void Created(nint handle, nint caster, nint target, string path)
    {
        if (handle == 0 || caster == 0) return;
        lock (gate)
        {
            if (!actors.TryGetValue(caster, out var watches)) return;
            var change = new Change("native-" + (++nextInstance).ToString("X"), target == caster ? 0 : target, path, true);
            foreach (var watch in watches) watch.Add(handle, change);
        }
    }

    internal void Destroyed(nint handle)
    {
        lock (gate)
            foreach (var watches in actors.Values)
                foreach (var watch in watches) watch.Remove(handle);
    }

    internal sealed class Watch(NativeActorVfxCapture capture, nint actor) : IDisposable
    {
        private const int Capacity = 64;
        private readonly Dictionary<nint, Change> active = new();
        private readonly Queue<Change> pending = new();

        internal void Add(nint handle, Change change)
        {
            if (active.Count >= Capacity || pending.Count > Capacity * 2 || active.ContainsKey(handle)) return;
            active.Add(handle, change);
            pending.Enqueue(change);
        }

        internal void Remove(nint handle)
        {
            if (active.Remove(handle, out var change)) pending.Enqueue(change with { Started = false });
        }

        internal Change[] Drain()
        {
            lock (capture.gate)
            {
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
