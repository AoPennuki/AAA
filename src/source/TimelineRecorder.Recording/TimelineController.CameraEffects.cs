#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private const int MaximumRootBakeBoundaries = 50_000;
    private sealed record CameraBakeRoot(ActorBinding Binding, ActorTimeline Track, float Period);

    internal bool RenderRootMotionCamera() => RenderRootMotionCamera(out _, out _);

    internal bool RenderRootMotionCamera(out bool tooDense, out string? missingFollowActor)
    {
        tooDense = false;
        missingFollowActor = null;
        if (!CanEditViewportCameraKey) return false;
        var source = AuthoredCameraClone(CameraTimeline);
        if (source.Keyframes.Count < 2) return false;
        TimelineIo.NormalizeCamera(source);
        float start = source.Keyframes[0].Time;
        float end = source.Keyframes[^1].Time;
        if (!float.IsFinite(start) || !float.IsFinite(end) || start < 0 || end <= start + .0005f) return false;

        var roots = new List<CameraBakeRoot>();
        var following = source.Keyframes.Where(frame => frame.FollowActorRoot).ToArray();
        foreach (var key in following)
        {
            var binding = key.FollowActorBinding;
            if (binding != null && FindRoot(binding) != null) continue;
            var target = binding == null ? null : ReadCameraBakeRoot(binding);
            if (target == null)
            {
                missingFollowActor = binding?.Name ?? string.Empty;
                return false;
            }
            roots.Add(target);
        }
        CameraBakeRoot? selectedRoot = null;
        if (following.Length == 0)
        {
            var binding = GetCameraPresetFollowBinding();
            selectedRoot = binding == null ? null : ReadCameraBakeRoot(binding);
            if (selectedRoot == null || selectedRoot.Track.Keyframes.Count < 2 ||
                selectedRoot.Track.Keyframes[^1].Time <= selectedRoot.Track.Keyframes[0].Time)
                return false;
            roots.Add(selectedRoot);
        }

        var times = new HashSet<float>();
        var cuts = new HashSet<float>();
        foreach (var root in roots)
        {
            if (!TryPlanRootBakeBoundaries(root.Track, start, end, root.Period, out var boundaries, out var rootCuts))
            {
                tooDense = true;
                return false;
            }
            times.UnionWith(boundaries);
            cuts.UnionWith(rootCuts);
        }

        // Authored keys keep their follow binding at the key itself. The open
        // interval between keys of different bindings is world-space.
        if (selectedRoot == null)
            for (int i = 1; i < source.Keyframes.Count; i++)
            {
                var from = source.Keyframes[i - 1];
                var to = source.Keyframes[i];
                if (IsCut(to) || to.Time <= from.Time || TimelineMath.SameCameraFollowSpace(from, to)) continue;
                cuts.Add(to.Time);
                float departure = MathF.BitIncrement(from.Time);
                if (departure < to.Time) cuts.Add(departure);
            }

        Vector3 origin = selectedRoot == null ? Vector3.Zero : RootAt(selectedRoot, start);
        cuts.RemoveWhere(time => time <= start || time > end ||
            Vector3.DistanceSquared(OffsetAt(time), OffsetAt(MathF.BitDecrement(time))) < 1e-10f);
        times.UnionWith(cuts);
        if (times.Count > MaximumRootBakeBoundaries)
        {
            tooDense = true;
            return false;
        }
        foreach (var key in source.Keyframes)
        {
            times.Add(key.Time);
            if (key.Time > start && IsCut(key)) cuts.Add(key.Time);
        }
        // Store the true left limit at the preceding representable time.
        // A wider hold would replace real camera motion before the cut.
        foreach (float cut in cuts)
        {
            float approach = MathF.BitDecrement(cut);
            if (approach > start) times.Add(approach);
        }

        var frames = SampleCameraEffect(source, start, end, .05f * CameraPlaybackScale, (frame, cut) =>
        {
            Vector3 offset = BakeOffset(frame, frame.Time);
            frame.Position += offset;
            frame.LookAt += offset;
            frame.FollowActorRoot = false;
            frame.FollowActorBinding = null;
            frame.FollowRootPosition = default;
            SetSampledCameraMotion(frame, cut || cuts.Contains(frame.Time));
        }, times);

        if (!source.Keyframes.Any(frame => frame.FollowActorRoot) && !frames.Any(frame =>
            Vector3.DistanceSquared(frame.Position, TimelineMath.SampleCameraMotion(source, frame.Time).Position) > 1e-8f))
            return false;
        CommitCameraEffect(frames);
        return true;

        static bool IsCut(CameraKeyframe key) =>
            key.Kind == CameraKeyframeKind.Cut || key.Interpolation == KeyframeInterpolationMode.Cut;

        CameraBakeRoot? FindRoot(ActorBinding binding) =>
            roots.Find(root => SameActorBinding(root.Binding, binding));

        Vector3 RootAt(CameraBakeRoot root, float cameraTime) =>
            TimelineMath.Sample(root.Track, WrapActorRootTime(ActorRootTimeForCameraTimelineTime(cameraTime), root.Period)).Position;

        Vector3 OffsetAt(float time) => BakeOffset(TimelineMath.SampleCameraMotion(source, time), time);

        Vector3 BakeOffset(CameraKeyframe frame, float time)
        {
            if (selectedRoot != null) return RootAt(selectedRoot, time) - origin;
            if (frame.FollowActorRoot && frame.FollowActorBinding is { } binding && FindRoot(binding) is { } root)
                return RootAt(root, time) - frame.FollowRootPosition;
            return Vector3.Zero;
        }
    }

    private CameraBakeRoot? ReadCameraBakeRoot(ActorBinding binding)
    {
        if (!HasActorBindingIdentity(binding) || binding.ObjectIndex == ushort.MaxValue) return null;
        var actor = ActorWorkspaceEntries.FirstOrDefault(entry => SameActorBinding(entry.Binding, binding));
        if (actor != null && (actor.DisabledTracks.Contains("root") || RecordsActorRoot(actor) ||
            actor.TryGetCapability<PlaybackCapability>(out var playback) && (!playback.IncludeRootTimeline || !playback.IsEnabled)))
            return null;
        var track = actor != null ? GroupActorTimelines(actor).Root :
            SameActorBinding(ActorTimeline.Binding, binding) ? ActorTimeline : null;
        if (track == null) return null;
        var root = AuthoredRootClone(track);
        return root.Keyframes.Count > 0 ? new(binding, root, actor == null ? 0 : ActorLoopPeriod(actor)) : null;
    }

    private bool TryPlanRootBakeBoundaries(ActorTimeline root, float start, float end, float period,
        out HashSet<float> times, out HashSet<float> cuts)
    {
        times = new();
        cuts = new();
        float RootClock(float time) => ActorRootTimeForCameraTimelineTime(time);
        float DirectorClock(float time) => ToDirectorActorRootTime(RootClock(time));
        bool looping = period > .0005f;
        double firstCycle = looping ? Math.Floor((double)DirectorClock(start) / period) : 0;
        double lastCycle = looping ? Math.Floor((double)DirectorClock(end) / period) : 0;
        float rootStart = RootClock(start), rootEnd = RootClock(end);
        var keys = root.Keyframes.Skip(1)
            .Where(key => looping ? ToDirectorActorRootTime(key.Time) < period : key.Time > rootStart && key.Time <= rootEnd)
            .ToArray();
        if (!double.IsFinite(lastCycle) || lastCycle >= 9_007_199_254_740_992d ||
            (lastCycle - firstCycle + 1d) * (keys.Length + 1d) > MaximumRootBakeBoundaries)
            return false;

        float? FirstCameraTime(Func<float, bool> reached)
        {
            if (reached(start) || !reached(end)) return null;
            // The camera and root use different float clocks. Find the first
            // representable camera time whose live evaluation reaches the cut.
            int low = BitConverter.SingleToInt32Bits(start == 0 ? 0 : start);
            int high = BitConverter.SingleToInt32Bits(end);
            while (high - low > 1)
            {
                int middle = low + (high - low) / 2;
                if (reached(BitConverter.Int32BitsToSingle(middle))) high = middle;
                else low = middle;
            }
            return BitConverter.Int32BitsToSingle(high);
        }

        var sampleTimes = times;
        var cutTimes = cuts;
        void AddBoundary(Func<float, bool> reached, bool cut)
        {
            if (FirstCameraTime(reached) is not { } time) return;
            sampleTimes.Add(time);
            if (cut) cutTimes.Add(time);
        }

        for (double cycle = firstCycle; cycle <= lastCycle; cycle++)
        {
            double cycleStart = cycle * period;
            double cycleEnd = (cycle + 1) * period;
            if (looping && cycle > firstCycle) AddBoundary(time => DirectorClock(time) >= cycleStart, cut: true);
            foreach (var key in keys)
            {
                bool ReachedKey(float time)
                {
                    if (!looping) return RootClock(time) >= key.Time;
                    float clock = DirectorClock(time);
                    return clock >= cycleEnd || (clock >= cycleStart && WrapActorRootTime(RootClock(time), period) >= key.Time);
                }
                AddBoundary(ReachedKey, key.Interpolation == KeyframeInterpolationMode.Cut);
            }
        }
        return true;
    }

    internal bool GenerateBreathingCamera()
    {
        var source = AuthoredCameraClone(CameraTimeline);
        if (source.Keyframes.Count < 2) return false;
        TimelineIo.NormalizeCamera(source);
        float start = source.Keyframes[0].Time;
        float end = source.Keyframes[^1].Time;
        float length = end - start;
        if (length <= .0005f) return false;

        CommitCameraEffect(BuildBreathingFrames(source, start, end));
        return true;
    }

    // Preset generation already records its own undo snapshot.
    private void ApplyPresetBreathing(float start, float end)
    {
        if (end <= start + .0005f) return;
        var source = AuthoredCameraClone(CameraTimeline);
        TimelineIo.NormalizeCamera(source);
        var frames = BuildBreathingFrames(source, start, end);
        CameraTimeline.Keyframes.RemoveAll(key => key.Time >= start && key.Time <= end);
        CameraTimeline.Keyframes.AddRange(frames);
    }

    private List<CameraKeyframe> BuildBreathingFrames(CameraTimeline source, float start, float end)
    {
        float speed = Math.Clamp(CameraBreathingSpeed, .1f, 4f);
        float amplitude = .025f * Math.Clamp(CameraBreathingStrength, .05f, 3f);
        float fade = Math.Min(.25f * CameraPlaybackScale, (end - start) * .25f);
        float spacing = .05f * CameraPlaybackScale / Math.Max(1, speed);
        return SampleCameraEffect(source, start, end, spacing, (frame, cut) =>
        {
            float elapsed = frame.Time - start;
            float weight = Math.Clamp(Math.Min(elapsed, end - frame.Time) / fade, 0, 1);
            ApplyCameraSway(frame, elapsed / CameraPlaybackScale * speed, amplitude * weight);
            SetSampledCameraMotion(frame, cut);
        });
    }

    private List<CameraKeyframe> SampleCameraEffect(CameraTimeline source, float start, float end, float spacing,
        Action<CameraKeyframe, bool> apply, IEnumerable<float>? additionalTimes = null)
    {
        var keys = source.Keyframes;
        var authored = keys.Where(key => key.Time >= start && key.Time <= end)
            .GroupBy(key => key.Time).ToDictionary(group => group.Key, group => group.Last());
        var times = new SortedSet<float>(authored.Keys) { start, end };
        spacing = Math.Max(spacing, (end - start) / 1200);
        foreach (float time in additionalTimes ?? Enumerable.Empty<float>())
            if (time > start && time < end) times.Add(time);
        var boundaries = times.ToArray();
        for (int i = 1; i < boundaries.Length; i++)
        {
            float left = boundaries[i - 1], right = boundaries[i];
            int steps = (int)Math.Ceiling((right - left) / spacing);
            for (int step = 1; step < steps; step++)
            {
                float time = left + (right - left) * step / steps;
                if (time > left + .0005f && time < right - .0005f) times.Add(time);
            }
        }

        var frames = new List<CameraKeyframe>(times.Count);
        foreach (float time in times)
        {
            bool exact = authored.TryGetValue(time, out var key);
            var frame = exact ? CloneCameraFrame(key!) : TimelineMath.SampleCameraMotion(source, time);
            if (!exact) frame.Id = NewKeyframeId();
            frame.Time = time;
            bool cut = exact && (frame.Kind == CameraKeyframeKind.Cut || frame.Interpolation == KeyframeInterpolationMode.Cut);
            apply(frame, cut);
            frames.Add(frame);
        }
        return frames;
    }

    private static void SetSampledCameraMotion(CameraKeyframe frame, bool cut)
    {
        frame.ArcOffsetHorizontal = frame.ArcOffsetVertical = 0;
        frame.TrimmedIncomingCurve = null;
        frame.IncomingTangents = null;
        frame.IncomingOrbit = null;
        frame.Kind = cut ? CameraKeyframeKind.Cut : CameraKeyframeKind.Smooth;
        frame.Interpolation = cut ? KeyframeInterpolationMode.Cut : KeyframeInterpolationMode.Smooth;
        UpdateCameraAnglesFromLookAt(frame);
    }

    private void CommitCameraEffect(List<CameraKeyframe> frames)
    {
        string? selected = CameraState.SelectedKeyframeId;
        PushTimelineUndoSnapshot();
        CameraTimeline.Keyframes = frames;
        SortCameraTimeline();
        if (selected != null) SelectCameraKeyframeById(selected, preview: false);
    }

    private static void ApplyCameraSway(CameraKeyframe frame, float phase, float amount)
    {
        Vector3 aim = frame.LookAt - frame.Position;
        Vector3 forward = aim.LengthSquared() > 1e-8f ? Vector3.Normalize(aim) : -Vector3.UnitZ;
        Vector3 right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() > 1e-6f ? Vector3.Normalize(right) : Vector3.UnitX;
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));

        float sway = MathF.Sin(phase * 4.5867f) + .35f * MathF.Sin(phase * 12.0009f + .8f);
        float rise = .72f * MathF.Sin(phase * 3.1416f + .35f) + .28f * MathF.Sin(phase * 9.2363f);
        float drift = .45f * MathF.Sin(phase * 2.0735f + 1.1f);
        frame.Position += amount * (right * sway + up * rise + forward * drift);
        frame.LookAt += amount * .65f *
            (right * MathF.Sin(phase * 3.7071f + .6f) + up * MathF.Sin(phase * 2.7018f + 1.4f));
    }
}
