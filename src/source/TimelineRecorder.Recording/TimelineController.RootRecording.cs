#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private enum RootKeyframeDecision
    {
        Initial,
        TooSoon,
        Unchanged,
        Changed,
        MaximumInterval,
        Boundary,
    }

    private sealed class RootRecordingState(ActorBinding binding, bool diagnostics)
    {
        internal ActorBinding Binding { get; } = CloneBinding(binding);
        internal bool DiagnosticsEnabled { get; } = diagnostics;
        internal ActorRootReadSource Source { get; set; }
        internal ActorRootRecordingReference? NativeReference { get; set; }
        internal Vector3 SourcePositionOffset { get; set; }
        internal Quaternion SourceRotationOffset { get; set; } = Quaternion.Identity;
        internal ActorRootKeyframe? LastSample { get; set; }
        internal ActorRootKeyframe? PreviousSample { get; set; }
        internal bool LastReadHadModelRotation { get; set; }
        internal bool ReadInterrupted { get; set; }
        internal bool GapBeforeSample { get; set; }
        internal RootKeyframeDecision LastDecision { get; set; }
        internal int BoundaryKeys { get; set; }
        internal float LastSampleTime { get; set; } = float.NaN;
        internal float MaximumTrackGap { get; set; }
        internal long LastSuccessfulReadTicks { get; set; }
        internal long MaximumReadGapTicks { get; set; }
        internal int Attempts { get; set; }
        internal int SuccessfulSamples { get; set; }
        internal int ReadFailures { get; set; }
        internal int BindingChanges { get; set; }
        internal int SourceChanges { get; set; }
        internal int InitialKeys { get; set; }
        internal int ChangedKeys { get; set; }
        internal int ForcedKeys { get; set; }
        internal int UnchangedSamples { get; set; }
        internal int MinimumIntervalSamples { get; set; }
        internal int TimedSamples { get; set; }
        internal long TotalSampleTicks { get; set; }
        internal long MaximumSampleTicks { get; set; }
        internal long TotalSampleAllocatedBytes { get; set; }
        internal long MaximumSampleAllocatedBytes { get; set; }
        internal bool ContinuityWarning { get; set; }
        internal bool Ended { get; set; }
    }

    private readonly record struct RootSampleMeasure(long StartTicks, long StartAllocatedBytes);

    private sealed class RootRecordingUpdateDiagnostics
    {
        private const int FrameWindowSize = 512;
        private readonly long[] frameUpdateTicks = new long[FrameWindowSize];
        private int frameUpdateIndex;
        private int frameUpdateCount;
        private long frameUpdateTotalCount;

        internal long UpdateCount { get; private set; }
        internal long TotalTicks { get; private set; }
        internal long MaximumTicks { get; private set; }
        internal long TotalAllocatedBytes { get; private set; }
        internal long MaximumAllocatedBytes { get; private set; }
        internal long FrameUpdateTotalAllocatedBytes { get; private set; }
        internal long FrameUpdateMaximumAllocatedBytes { get; private set; }

        internal void Record(long elapsedTicks, long allocatedBytes)
        {
            UpdateCount++;
            TotalTicks += elapsedTicks;
            MaximumTicks = Math.Max(MaximumTicks, elapsedTicks);
            TotalAllocatedBytes += allocatedBytes;
            MaximumAllocatedBytes = Math.Max(MaximumAllocatedBytes, allocatedBytes);
        }

        internal void RecordFrameUpdate(long elapsedTicks, long allocatedBytes)
        {
            frameUpdateTicks[frameUpdateIndex] = elapsedTicks;
            frameUpdateIndex = (frameUpdateIndex + 1) % FrameWindowSize;
            frameUpdateCount = Math.Min(frameUpdateCount + 1, FrameWindowSize);
            frameUpdateTotalCount++;
            FrameUpdateTotalAllocatedBytes += allocatedBytes;
            FrameUpdateMaximumAllocatedBytes = Math.Max(FrameUpdateMaximumAllocatedBytes, allocatedBytes);
        }

        internal string Summary()
        {
            double averageMilliseconds = UpdateCount == 0 ? 0 : TotalTicks * 1000d / Stopwatch.Frequency / UpdateCount;
            double maximumMilliseconds = MaximumTicks * 1000d / Stopwatch.Frequency;
            long averageAllocated = UpdateCount == 0 ? 0 : TotalAllocatedBytes / UpdateCount;
            double frameAverageAllocated = frameUpdateTotalCount == 0 ? 0 : FrameUpdateTotalAllocatedBytes / (double)frameUpdateTotalCount;
            string frameSummary = frameUpdateCount == 0
                ? "插件 Update p95/p99 n/a。"
                : $"插件 Update 最近 {frameUpdateCount} 帧 p95/p99 {FramePercentileMilliseconds(95):0.00}/{FramePercentileMilliseconds(99):0.00}ms，平均/最大分配 {frameAverageAllocated:0}/{FrameUpdateMaximumAllocatedBytes}B。";
            return $"根位移录制更新 {UpdateCount} 帧，根录制路径平均/最大耗时 {averageMilliseconds:0.00}/{maximumMilliseconds:0.00}ms，平均/最大分配 {averageAllocated}/{MaximumAllocatedBytes}B。{frameSummary}";
        }

        private double FramePercentileMilliseconds(int percentile)
        {
            var sorted = (long[])frameUpdateTicks.Clone();
            Array.Sort(sorted, 0, frameUpdateCount);
            int index = Math.Clamp((int)Math.Ceiling(frameUpdateCount * percentile / 100d) - 1, 0, frameUpdateCount - 1);
            return sorted[index] * 1000d / Stopwatch.Frequency;
        }
    }

    private readonly record struct RootRecordingUpdateMeasure(
        RootRecordingUpdateDiagnostics? Diagnostics, long StartTicks, long StartAllocatedBytes);
    private readonly record struct RootRecordingFrameMeasure(
        RootRecordingUpdateDiagnostics? Diagnostics, long StartTicks, long StartAllocatedBytes);

    private RootRecordingState? actorRootRecordingState;
    private readonly Dictionary<string, RootRecordingState> workspaceRootRecordingStates = new(StringComparer.Ordinal);
    private RootRecordingUpdateDiagnostics? rootRecordingUpdateDiagnostics;
    internal bool RootRecordingDiagnosticsEnabled { get; set; }

    private RootRecordingState CreateRootRecordingState(ActorBinding binding) =>
        new(binding, RootRecordingDiagnosticsEnabled);

    private void RecordRootReadAttempt(RootRecordingState state)
    {
        if (state.DiagnosticsEnabled) state.Attempts++;
    }

    private void RecordRootReadFailure(RootRecordingState state)
    {
        state.ContinuityWarning = true;
        state.ReadInterrupted = true;
        if (state.DiagnosticsEnabled) state.ReadFailures++;
    }

    private RootSampleMeasure BeginRootSampleMeasure(RootRecordingState state) => state.DiagnosticsEnabled
        ? new(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread())
        : default;

    private RootRecordingUpdateMeasure BeginRootRecordingUpdateMeasure()
    {
        var diagnostics = rootRecordingUpdateDiagnostics;
        return diagnostics == null
            ? default
            : new(diagnostics, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
    }

    private RootRecordingFrameMeasure BeginRootRecordingFrameMeasure()
    {
        var diagnostics = rootRecordingUpdateDiagnostics;
        return diagnostics == null
            ? default
            : new(diagnostics, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
    }

    private void EndRootRecordingFrameMeasure(RootRecordingFrameMeasure measure)
    {
        if (measure.Diagnostics == null) return;
        long elapsed = Stopwatch.GetTimestamp() - measure.StartTicks;
        long allocated = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - measure.StartAllocatedBytes);
        measure.Diagnostics.RecordFrameUpdate(elapsed, allocated);
    }

    private void EndRootRecordingUpdateMeasure(RootRecordingUpdateMeasure measure)
    {
        if (measure.Diagnostics == null) return;
        long elapsed = Stopwatch.GetTimestamp() - measure.StartTicks;
        long allocated = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - measure.StartAllocatedBytes);
        measure.Diagnostics.Record(elapsed, allocated);
    }

    private void EndRootSampleMeasure(RootRecordingState state, RootSampleMeasure measure)
    {
        if (!state.DiagnosticsEnabled) return;
        long elapsed = Stopwatch.GetTimestamp() - measure.StartTicks;
        long allocated = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - measure.StartAllocatedBytes);
        state.TimedSamples++;
        state.TotalSampleTicks += elapsed;
        state.MaximumSampleTicks = Math.Max(state.MaximumSampleTicks, elapsed);
        state.TotalSampleAllocatedBytes += allocated;
        state.MaximumSampleAllocatedBytes = Math.Max(state.MaximumSampleAllocatedBytes, allocated);
    }

    private bool TryReadRootRecordingSample(RootRecordingState state, ActorBinding expectedBinding,
        float time, bool bindActor, out ActorRootKeyframe frame)
    {
        frame = new ActorRootKeyframe();
        var measure = BeginRootSampleMeasure(state);
        try
        {
            RecordRootReadAttempt(state);
            if ((bindActor && !actorDriver.TryBindActor(expectedBinding)) ||
                !actorDriver.TryReadForRecording(out frame, out var reference))
            {
                RecordRootReadFailure(state);
                return false;
            }
            if (AcceptRootRecordingSample(state, time, frame, reference, measure.StartTicks)) return true;
            RecordRootReadFailure(state);
            return false;
        }
        finally { EndRootSampleMeasure(state, measure); }
    }

    private bool AcceptRootRecordingSample(RootRecordingState state, float time, ActorRootKeyframe frame,
        ActorRootRecordingReference? nativeReference, long readTicks)
    {
        if (actorDriver.CurrentBinding is { } current && !SameRootRecordingBinding(state.Binding, current))
        {
            if (state.DiagnosticsEnabled) state.BindingChanges++;
            state.ContinuityWarning = true;
            return false;
        }

        bool hasFullRotation = frame.ModelRotation.HasValue;
        if (!float.IsFinite(time) || !ActorRootKeyframe.IsFinitePosition(frame.Position) || !float.IsFinite(frame.Rotation) ||
            (frame.ModelRotation is { } full && !ActorRootKeyframe.IsValidRotation(full))) return false;

        var source = actorDriver.CurrentReadSource;
        var previous = state.LastSample;
        bool sourceChanged = previous != null && state.Source != source;
        var positionOffset = state.SourcePositionOffset;
        var rotationOffset = state.SourceRotationOffset;
        var rawRotation = RootModelRotation(frame);
        if (previous != null && (sourceChanged || hasFullRotation != state.LastReadHadModelRotation))
        {
            var matchedPosition = previous.Position;
            var matchedRotation = RootModelRotation(previous);
            // Both native sources refer to the same game object. Carry its
            // real motion across the source change, including the switch back.
            if (sourceChanged && IsNativeRootSource(source) && IsNativeRootSource(state.Source) &&
                nativeReference is { } observed && state.NativeReference is { } prior)
            {
                matchedPosition += observed.Position - prior.Position;
                matchedRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, observed.Yaw - prior.Yaw) * matchedRotation;
            }
            if (sourceChanged) positionOffset = matchedPosition - frame.Position;
            var inverse = Quaternion.Conjugate(rawRotation);
            // A yaw-only source turns around world up. Carry the model's tilt in its local frame.
            rotationOffset = Quaternion.Normalize(hasFullRotation ? matchedRotation * inverse : inverse * matchedRotation);
        }
        var position = frame.Position + positionOffset;
        var rotation = Quaternion.Normalize(hasFullRotation ? rotationOffset * rawRotation : rawRotation * rotationOffset);
        if (!ActorRootKeyframe.IsFinitePosition(position) || !ActorRootKeyframe.IsValidRotation(rotation)) return false;

        if (sourceChanged)
        {
            if (state.DiagnosticsEnabled) state.SourceChanges++;
            state.ContinuityWarning = true;
        }
        state.Source = source;
        state.NativeReference = nativeReference;
        state.SourcePositionOffset = positionOffset;
        state.SourceRotationOffset = rotationOffset;
        state.LastReadHadModelRotation = hasFullRotation;
        frame.Position = position;
        frame.Rotation = YawFromQuaternion(rotation);
        frame.ModelRotation = hasFullRotation || previous?.ModelRotation != null ? rotation : null;
        frame.Mount = actorSpawnDriver?.ReadMountFrame(state.Binding);

        if (float.IsFinite(state.LastSampleTime))
            state.MaximumTrackGap = Math.Max(state.MaximumTrackGap, time - state.LastSampleTime);
        state.LastSampleTime = time;
        frame.Time = time;
        state.PreviousSample = previous;
        state.LastSample = frame;
        state.GapBeforeSample = state.ReadInterrupted ||
            (previous != null && time - previous.Time > .1f * ActorRootPlaybackScale);
        state.ReadInterrupted = false;
        if (state.DiagnosticsEnabled)
        {
            if (state.SuccessfulSamples > 0)
                state.MaximumReadGapTicks = Math.Max(state.MaximumReadGapTicks, readTicks - state.LastSuccessfulReadTicks);
            state.LastSuccessfulReadTicks = readTicks;
            state.SuccessfulSamples++;
        }
        return true;
    }

    private void RecordRootKeyframeDecision(RootRecordingState? state, RootKeyframeDecision decision)
    {
        if (state is not { DiagnosticsEnabled: true }) return;
        state.LastDecision = decision;
        switch (decision)
        {
            case RootKeyframeDecision.Initial: state.InitialKeys++; break;
            case RootKeyframeDecision.Boundary: state.BoundaryKeys++; break;
            case RootKeyframeDecision.Changed: state.ChangedKeys++; break;
            case RootKeyframeDecision.MaximumInterval: state.ForcedKeys++; break;
            case RootKeyframeDecision.Unchanged: state.UnchangedSamples++; break;
            case RootKeyframeDecision.TooSoon: state.MinimumIntervalSamples++; break;
        }
    }

    private static void PromoteRootBoundary(RootRecordingState state)
    {
        if (!state.DiagnosticsEnabled) return;
        if (state.LastDecision == RootKeyframeDecision.Unchanged) state.UnchangedSamples--;
        else if (state.LastDecision == RootKeyframeDecision.TooSoon) state.MinimumIntervalSamples--;
        else return;
        state.LastDecision = RootKeyframeDecision.Boundary;
        state.BoundaryKeys++;
    }

    private static void ReplaceWorkspaceRootSuffix(ActorTimeline timeline, ActorRootKeyframe first)
    {
        var keys = timeline.Keyframes;
        // A new take is joined to the last earlier authored root key.
        // The former implementation inserted an almost-identical-time key
        // and unconditionally changed first.Interpolation to Cut, creating
        // a visible teleport at every punch-in even when Smooth was requested.
        // Keep user-authored interpolation and let the timeline sampler
        // interpolate from the retained preceding key to the new first key.
        // Explicit Cut keys remain Cut; a normal new recording is Smooth.
        keys.RemoveAll(key => key.Time >= first.Time);
    }

    private ActorRootKeyframe? AppendRootMotionSamples(RootRecordingState state, ActorTimeline track,
        ActorRootKeyframe? lastKey, ActorRootKeyframe frame, ActorTimeline? mirror = null)
    {
        var decision = DecideActorKeyframe(lastKey, frame);
        ActorRootKeyframe? appended = null;
        if (lastKey != null && state.PreviousSample is { } previous &&
            previous.Time > lastKey.Time && previous.Time < frame.Time &&
            (state.GapBeforeSample || IsRootMotionBoundary(lastKey, previous, frame)))
        {
            Append(previous);
            PromoteRootBoundary(state);
        }
        if (decision is RootKeyframeDecision.Unchanged or RootKeyframeDecision.TooSoon)
        {
            if (state.GapBeforeSample) decision = RootKeyframeDecision.Boundary;
        }
        if (decision is not (RootKeyframeDecision.Unchanged or RootKeyframeDecision.TooSoon))
            Append(frame);
        RecordRootKeyframeDecision(state, decision);
        return appended;

        void Append(ActorRootKeyframe key)
        {
            key.Id = NewKeyframeId();
            if (lastKey != null) key.Interpolation = KeyframeInterpolationMode.Smooth;
            // The live native read is a WORLD pose, whereas persisted root
            // keyframes are stored without AuthoredPositionOffset. Keep the
            // live key unchanged for subsequent recording decisions.
            var stored = CloneActorFrame(key);
            stored.Position -= track.AuthoredPositionOffset;
            track.Keyframes.Add(stored);
            track.Duration = Math.Max(track.Duration, key.Time);
            if (mirror != null && !ReferenceEquals(track, mirror))
            {
                var mirrored = CloneActorFrame(key);
                mirrored.Position -= mirror.AuthoredPositionOffset;
                mirror.Keyframes.Add(mirrored);
                mirror.Duration = Math.Max(mirror.Duration, key.Time);
            }
            appended = key;
        }
    }

    // Check the last actual sample against the segment that would replace it. A stationary position can
    // coincide with a turn in place, so rotation and translation have independent hold boundaries.
    private bool IsRootMotionBoundary(ActorRootKeyframe key, ActorRootKeyframe previous, ActorRootKeyframe current)
    {
        bool positionWasStill = Vector3.DistanceSquared(key.Position, previous.Position) <= 1e-12f;
        bool positionIsStill = Vector3.DistanceSquared(previous.Position, current.Position) <= 1e-12f;
        if (positionWasStill != positionIsStill) return true;
        var startRotation = RootModelRotation(key);
        var previousRotation = RootModelRotation(previous);
        var endRotation = RootModelRotation(current);
        bool rotationWasStill = RotationChordSquared(startRotation, previousRotation) <= 1e-12f;
        bool rotationIsStill = RotationChordSquared(previousRotation, endRotation) <= 1e-12f;
        if (rotationWasStill != rotationIsStill) return true;

        float fraction = (previous.Time - key.Time) / (current.Time - key.Time);
        float positionTolerance = SmartSettings.PositionThreshold;
        var interpolated = Vector3.Lerp(key.Position, current.Position, fraction);
        if (Vector3.DistanceSquared(previous.Position, interpolated) > positionTolerance * positionTolerance) return true;
        float chord = 2 * MathF.Sin(Math.Clamp(SmartSettings.RotationThresholdRadians, 0, MathF.PI) / 4);
        return RotationChordSquared(previousRotation, Quaternion.Slerp(startRotation, endRotation, fraction)) > chord * chord;
    }

    private static float RotationChordSquared(Quaternion a, Quaternion b) =>
        (Quaternion.Dot(a, b) < 0 ? a + b : a - b).LengthSquared();

    private RootKeyframeDecision DecideActorKeyframe(ActorRootKeyframe? previous, ActorRootKeyframe frame)
    {
        if (previous == null) return RootKeyframeDecision.Initial;
        if (frame.Mount.HasValue && previous.Mount != frame.Mount) return RootKeyframeDecision.Changed;
        float interval = frame.Time - previous.Time;
        if (interval < SmartSettings.MinTimeBetweenKeyframes) return RootKeyframeDecision.TooSoon;
        if (interval >= SmartSettings.MaxTimeBetweenKeyframes) return RootKeyframeDecision.MaximumInterval;
        return TimelineMath.ActorChanged(previous, frame, SmartSettings)
            ? RootKeyframeDecision.Changed
            : RootKeyframeDecision.Unchanged;
    }

    private string RootRecordingDiagnosticSummary(IEnumerable<RootRecordingState> states)
    {
        var selected = states.Where(state => state.DiagnosticsEnabled || state.ContinuityWarning).ToArray();
        var summaries = selected.Select(state =>
        {
            if (!state.DiagnosticsEnabled)
                return $"{state.Binding.Name}: 根位移采样有读取失败或来源变化。";
            double averageMilliseconds = state.TimedSamples == 0 ? 0 : state.TotalSampleTicks * 1000d / Stopwatch.Frequency / state.TimedSamples;
            double maximumMilliseconds = state.MaximumSampleTicks * 1000d / Stopwatch.Frequency;
            long averageAllocated = state.TimedSamples == 0 ? 0 : state.TotalSampleAllocatedBytes / state.TimedSamples;
            string summary = $"{state.Binding.Name} 根位移采样 {state.SuccessfulSamples}/{state.Attempts}，失败 {state.ReadFailures}，最大采样间隔 {state.MaximumReadGapTicks / (double)Stopwatch.Frequency:0.000}s，根轨最大间隔 {state.MaximumTrackGap:0.000}s，平均/最大采样耗时 {averageMilliseconds:0.00}/{maximumMilliseconds:0.00}ms，平均/最大分配 {averageAllocated}/{state.MaximumSampleAllocatedBytes}B，保留 {state.InitialKeys + state.ChangedKeys + state.ForcedKeys + state.BoundaryKeys} 键（变化 {state.ChangedKeys}、最大间隔 {state.ForcedKeys}、边界 {state.BoundaryKeys}），筛除 {state.UnchangedSamples} 个未变化、{state.MinimumIntervalSamples} 个最小间隔样本；来源 {state.Source}。";
            if (state.BindingChanges > 0 || state.SourceChanges > 0)
                summary += $"绑定变化 {state.BindingChanges}，来源变化 {state.SourceChanges}，来源切换已对齐前后坐标。";
            return summary;
        }).ToList();
        if (rootRecordingUpdateDiagnostics is { UpdateCount: > 0 } updateDiagnostics)
            summaries.Add(updateDiagnostics.Summary());
        return string.Join(" ", summaries);
    }

    private static bool SameRootRecordingBinding(ActorBinding expected, ActorBinding current)
    {
        if (expected.ObjectIndex != current.ObjectIndex) return false;
        if (expected.GameObjectId != 0 && current.GameObjectId != 0)
            return expected.GameObjectId == current.GameObjectId;
        if (expected.EntityId != 0 && current.EntityId != 0)
            return expected.EntityId == current.EntityId;
        return expected.Source == current.Source && string.Equals(expected.Name, current.Name, StringComparison.Ordinal);
    }

    private static bool IsNativeRootSource(ActorRootReadSource source) =>
        source is ActorRootReadSource.NativeDrawObject or ActorRootReadSource.NativeGameObject;

    private static Quaternion RootModelRotation(ActorRootKeyframe frame)
    {
        Quaternion rotation = frame.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame.Rotation);
        return rotation.LengthSquared() > 0.000001f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
    }

    private static float YawFromQuaternion(Quaternion rotation) =>
        MathF.Atan2(2f * (rotation.W * rotation.Y + rotation.X * rotation.Z),
            1f - 2f * (rotation.Y * rotation.Y + rotation.X * rotation.X));
}
