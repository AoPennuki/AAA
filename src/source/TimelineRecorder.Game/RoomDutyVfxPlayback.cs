#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed class RoomDutyVfxPlayback(ISceneObjectDriver scene, bool scheduler = false)
{
    private sealed class Effect(AaaDutyVfx sample, long now, int? durationMs = null)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly long Deadline = now + (durationMs.HasValue ? 750 : 3000);
        internal readonly int? DurationMs = durationMs;
        internal long RetryAt;
        internal long? StopAt;
        internal AaaDutyVfx Sample = sample;
        internal bool Started;
        internal bool Finished;
    }

    private readonly Dictionary<ulong, Effect> owned = [];
    private readonly Dictionary<ulong, Effect> pulses = [];
    private readonly Dictionary<ulong, long> seenSourceEffects = [];
    private readonly Dictionary<ulong, long> matchedLocalPulses = [];
    private (nint Address, string Layout, Guid Visit, uint? Layer)? scope;
    private AaaDutyVfx[]? lastRemote;
    private AaaDutyVfx[]? lastNative;
    private long? lastSourceTime;
    private long sourceBaseline;

    internal void Update(nint address, AaaHostDutyEffects? source, AaaDutyVfx[]? native, long now,
        AaaDutyVfxPulse[]? localPulses = null)
    {
        var remote = scheduler ? source?.Effects.SchedulerVfx : source?.Effects.WorldVfx;
        if (address == 0 || source == null || remote == null || native == null)
        {
            Clear();
            return;
        }
        var current = (address, source.Layout, source.Effects.Visit, scheduler ? null : source.Effects.LayerSelection?.Key);
        if (scope != current)
        {
            Clear();
            scope = current;
        }
        if (scheduler) ReadPulses(source, remote, native, localPulses ?? [], now);
        if (!ReferenceEquals(lastRemote, remote) || !ReferenceEquals(lastNative, native))
        {
            Reconcile(remote, native, now);
            lastRemote = remote;
            lastNative = native;
        }
        int starts = 0;
        foreach (var effect in pulses.Values.Concat(owned.Values))
        {
            if (starts == 4) break;
            if (effect.Finished || effect.Started) continue;
            if (now >= effect.Deadline) { effect.Finished = true; continue; }
            if (now < effect.RetryAt) continue;
            effect.RetryAt = now + 250;
            var sample = effect.Sample;
            if (scene.IsMirrorVfxAssetAvailable(sample.Asset) is not { } available) continue;
            if (!available) { effect.Finished = true; continue; }
            var frame = NativeSceneVfxCapture.ToFrame(sample);
            var entry = new SceneObjectEntry
            {
                Id = effect.Id, Kind = SceneObjectKind.StaticVfx, Path = sample.Asset, Initial = frame
            };
            var result = scene.CreateRoomDutyVfx(entry);
            starts++;
            effect.Started = result == SceneObjectCreateResult.Started;
            effect.Finished = result == SceneObjectCreateResult.Rejected;
        }
        ExpirePulses(now);
    }

    private void ReadPulses(AaaHostDutyEffects source, AaaDutyVfx[] remote, AaaDutyVfx[] local,
        AaaDutyVfxPulse[] localPulses, long now)
    {
        if (source.SampleAt is not { } sampleAt || lastSourceTime == sampleAt) return;
        long? previous = lastSourceTime;
        lastSourceTime = sampleAt;
        bool continuous = previous is { } from && sampleAt >= from && sampleAt - from <= AaaDutyVfxPulse.RetainMs;
        if (!continuous)
        {
            sourceBaseline = sampleAt;
            seenSourceEffects.Clear();
            matchedLocalPulses.Clear();
        }
        foreach (var key in seenSourceEffects.Keys.Where(key => seenSourceEffects[key] <= now).ToArray())
            seenSourceEffects.Remove(key);
        foreach (var key in matchedLocalPulses.Keys.Where(key => matchedLocalPulses[key] <= now).ToArray())
            matchedLocalPulses.Remove(key);
        foreach (var active in remote) seenSourceEffects[active.Instance] = now + 2000;
        if (!continuous || source.Effects.SchedulerPulses is not { Length: > 0 } recent) return;
        foreach (var pulse in recent)
        {
            var sample = pulse.Effect;
            int age = sample.AgeMs!.Value;
            if (sampleAt - age <= sourceBaseline || age - pulse.DurationMs > 180 ||
                !seenSourceEffects.TryAdd(sample.Instance, now + 2000)) continue;
            var native = local.Concat(localPulses.Select(p => p.Effect))
                .Where(item => !matchedLocalPulses.ContainsKey(item.Instance) && item.AgeMs is int seenAt &&
                    Math.Abs(seenAt - age) <= 175 && SameTransform(item, sample))
                .MinBy(item => Math.Abs(item.AgeMs!.Value - age));
            if (native != null) { matchedLocalPulses[native.Instance] = now + 2000; continue; }
            if (pulses.Count < AaaDutyVfxPulse.Capacity)
                pulses.TryAdd(sample.Instance, new(sample, now, pulse.DurationMs));
        }
    }

    private void ExpirePulses(long now)
    {
        foreach (var (key, pulse) in pulses.ToArray())
        {
            var state = pulse.Started ? scene.ReadVfxState(pulse.Id) : null;
            if (state?.Stage == SceneVfxStage.Running && pulse.StopAt == null)
                pulse.StopAt = now + pulse.DurationMs!.Value;
            if (pulse.Finished || state?.Stage is SceneVfxStage.Ended or SceneVfxStage.Lost or SceneVfxStage.NoPlayback ||
                (pulse.StopAt ?? pulse.Deadline) <= now)
            {
                scene.Remove(pulse.Id);
                pulses.Remove(key);
            }
        }
    }

    private void Reconcile(AaaDutyVfx[] remote, AaaDutyVfx[] native, long now)
    {
        var wanted = new HashSet<ulong>();
        var matchedNative = new HashSet<ulong>();
        foreach (var sample in remote)
        {
            if (scheduler)
            {
                var match = native.Where(local => !matchedNative.Contains(local.Instance) &&
                        local.AgeMs is < AaaDutyVfx.MaxAgeMs && sample.AgeMs is < AaaDutyVfx.MaxAgeMs &&
                        Math.Abs(local.AgeMs!.Value - sample.AgeMs!.Value) <= 175 &&
                        SameTransform(local, sample))
                    .MinBy(local => Math.Abs(local.AgeMs!.Value - sample.AgeMs!.Value));
                if (match != null)
                {
                    matchedNative.Add(match.Instance);
                    continue;
                }
            }
            else if (native.Any(local => local.Instance == sample.Instance && SameTransform(local, sample))) continue;
            wanted.Add(sample.Instance);
            if (owned.TryGetValue(sample.Instance, out var prior))
            {
                if (prior.Sample.Generation == sample.Generation && prior.Sample.Asset == sample.Asset)
                {
                    if (prior.Started && (sample with { AgeMs = null }) != (prior.Sample with { AgeMs = null }))
                        scene.TryApply(prior.Id, NativeSceneVfxCapture.ToFrame(sample));
                    prior.Sample = sample;
                    continue;
                }
                scene.Remove(prior.Id);
            }
            owned[sample.Instance] = new(sample, now);
        }
        foreach (ulong key in owned.Keys.Where(key => !wanted.Contains(key)).ToArray())
        {
            scene.Remove(owned[key].Id);
            owned.Remove(key);
        }
    }

    internal void Clear()
    {
        foreach (var effect in owned.Values) scene.Remove(effect.Id);
        foreach (var effect in pulses.Values) scene.Remove(effect.Id);
        owned.Clear();
        pulses.Clear();
        seenSourceEffects.Clear();
        matchedLocalPulses.Clear();
        scope = null;
        lastRemote = null;
        lastNative = null;
        lastSourceTime = null;
    }

    private static bool SameTransform(AaaDutyVfx local, AaaDutyVfx remote) =>
        local.Asset == remote.Asset &&
        Vector3.DistanceSquared(local.Position, remote.Position) <= .0025f &&
        Vector3.DistanceSquared(local.Scale, remote.Scale) <= .0001f &&
        Math.Abs(Quaternion.Dot(local.Rotation, remote.Rotation)) >= .999f;

}
