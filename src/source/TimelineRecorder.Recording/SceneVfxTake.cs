#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

internal sealed class SceneVfxTake(float start, bool workspace)
{
    private readonly record struct Instance(bool Scheduled, ulong Id, uint Generation);
    private sealed record Clip(SceneObjectEntry Entry, AaaDutyVfx Last);
    private readonly Dictionary<Instance, Clip> active = [];
    private readonly HashSet<Instance> initialPlacements = [];
    private readonly HashSet<Instance> recordedScheduler = [];
    private readonly List<SceneObjectEntry> clips = [];
    private bool havePlacements;
    private bool haveScheduler;
    private NativeSceneModelFrame? modelBaseline;
    private NativeSceneModelFrame? lastModels;
    private readonly Dictionary<NativeSceneModelKey, (NativeSceneModel Last, SceneObjectEntry Entry)> modelClips = [];
    private const int MaxModelClips = 256;
    internal int ModelCount { get; private set; }
    internal bool ModelCapacityReached { get; private set; }

    internal Guid Id { get; } = Guid.NewGuid();
    internal float Time { get; set; } = start;
    internal bool Workspace { get; } = workspace;
    internal nint Layout { get; private set; }
    internal int Count => clips.Count;
    internal bool HasRead => havePlacements || haveScheduler || modelBaseline != null;

    internal void Observe(NativeSceneVfxFrame frame)
    {
        Layout = frame.Layout;
        if (frame.Models is { } models && !ReferenceEquals(lastModels, models)) ObserveModels(models);
        if (frame.Placed is { } placed)
        {
            if (!havePlacements)
            {
                // Existing map ambience already renders in the game. Track later activations.
                foreach (var item in placed) initialPlacements.Add(Key(false, item));
                havePlacements = true;
            }
            else ReadChannel(placed, scheduled: false, Time);
        }
        if (frame.Scheduled is not { } scheduled) return;
        bool continuous = haveScheduler;
        haveScheduler = true;
        ReadChannel(scheduled, scheduled: true, Time);
        if (continuous)
            foreach (var pulse in frame.Pulses.OrderBy(pulse => pulse.Effect.Generation))
            {
                if (pulse.Effect.AgeMs is not int age || Time - age / 1000f < start - .02f ||
                    !recordedScheduler.Add(Key(true, pulse.Effect))) continue;
                float began = Math.Max(start, Time - age / 1000f);
                var clip = Start(pulse.Effect, began);
                End(clip, began + pulse.DurationMs / 1000f);
            }
    }

    private void ReadChannel(AaaDutyVfx[] items, bool scheduled, float time)
    {
        var seen = new HashSet<Instance>();
        foreach (var sample in items)
        {
            var key = Key(scheduled, sample);
            if (!seen.Add(key) || initialPlacements.Contains(key)) continue;
            var pose = sample with { AgeMs = null };
            if (!active.TryGetValue(key, out var clip))
            {
                if (scheduled && !recordedScheduler.Add(key)) continue;
                float began = Math.Max(start, time - (sample.AgeMs ?? 0) / 1000f);
                active[key] = new(Start(pose, began), pose);
            }
            else if (pose != clip.Last)
            {
                var frame = NativeSceneVfxCapture.ToFrame(pose);
                frame.Time = time;
                frame.Interpolation = KeyframeInterpolationMode.Cut;
                clip.Entry.Keys.Add(frame);
                active[key] = clip with { Last = pose };
            }
        }
        if (!scheduled) initialPlacements.IntersectWith(seen);
        foreach (var key in active.Keys.Where(key => key.Scheduled == scheduled && !seen.Contains(key)).ToArray())
            if (active.Remove(key, out var clip)) End(clip.Entry, time);
    }

    private void ObserveModels(NativeSceneModelFrame models)
    {
        lastModels = models;
        if (modelBaseline == null)
        {
            modelBaseline = models;
            return;
        }
        foreach (var (key, model) in models.Models)
        {
            if (key.Part != 0 && models.IncompleteGroups.Contains((key.Layer, key.Instance))) continue;
            if (modelClips.TryGetValue(key, out var clip))
            {
                if (clip.Last == model) continue;
                if (clip.Last.Path == model.Path)
                {
                    clip.Entry.Keys.Add(model.Frame(Time));
                    modelClips[key] = (model, clip.Entry);
                    continue;
                }
                End(clip.Entry, Time);
                modelClips.Remove(key);
            }
            else if (modelBaseline.Models.TryGetValue(key, out var original) && original == model)
                continue;
            else if (!modelBaseline.Models.ContainsKey(key) && modelBaseline.MayContain(key))
                continue;

            if (ModelCount >= MaxModelClips) { ModelCapacityReached = true; continue; }
            var entry = new SceneObjectEntry
            {
                Kind = SceneObjectKind.Model,
                Path = model.Path,
                Name = $"{Path.GetFileNameWithoutExtension(model.Path)} [{key.Layer:X4}/{key.Instance:X8}/{key.Part:X8}]",
                Initial = model.Frame(Time),
                Cues = [new() { Time = Time }],
            };
            clips.Add(entry);
            ++ModelCount;
            modelClips.Add(key, (model, entry));
        }
        foreach (var (key, clip) in modelClips.ToArray())
        {
            if (models.MayContain(key)) continue;
            End(clip.Entry, Time);
            modelClips.Remove(key);
        }
    }

    internal SceneObjectEntry[] Finish()
    {
        foreach (var clip in active.Values) End(clip.Entry, Time);
        active.Clear();
        foreach (var clip in modelClips.Values) End(clip.Entry, Time);
        modelClips.Clear();
        return clips.ToArray();
    }

    private static Instance Key(bool scheduled, AaaDutyVfx sample) =>
        new(scheduled, sample.Instance, sample.Generation);

    private SceneObjectEntry Start(AaaDutyVfx sample, float time)
    {
        var frame = NativeSceneVfxCapture.ToFrame(sample);
        frame.Time = time;
        var entry = new SceneObjectEntry
        {
            Kind = SceneObjectKind.StaticVfx, Path = sample.Asset, Initial = frame,
            Name = Path.GetFileNameWithoutExtension(sample.Asset),
            Cues = [new() { Time = time }]
        };
        clips.Add(entry);
        return entry;
    }

    private static void End(SceneObjectEntry entry, float time) =>
        entry.Cues.Add(new() { Start = false, Time = Math.Max(time, entry.Cues[0].Time + .017f) });
}
