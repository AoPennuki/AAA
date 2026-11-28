#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    // Limit synchronous edits of unusually long selections so the viewport can remain responsive.
    private const int MaximumTrajectorySamples = 36_000;

    internal IReadOnlyList<CameraKeyframe> ResampleViewportCamera(IReadOnlySet<string> ids, int framesPerSecond)
    {
        if (!CanEditViewportCameraKey) return [];
        var keys = CameraTimeline.Keyframes;
        var additions = PlanTrajectorySamples(keys, ids, framesPerSecond, CameraPlaybackScale,
            CanJoinCameraTrajectoryKeys);
        if (additions.Count == 0) return [];

        // Read all samples from the original trajectory before replacing any incoming intervals.
        var inserted = new List<CameraKeyframe>(additions.Count);
        foreach (var (time, _) in additions)
        {
            var sample = TimelineMath.SampleCameraMotion(CameraTimeline, time);
            if (!ActorRootKeyframe.IsFinitePosition(sample.Position) || !ActorRootKeyframe.IsFinitePosition(sample.LookAt))
                return [];
            sample.Id = NewKeyframeId();
            sample.Time = time;
            MakeSampledCameraKey(sample);
            inserted.Add(sample);
        }
        var sampled = additions.Select(item => item.EndIndex).ToHashSet();
        var changed = sampled.Select(index =>
        {
            var key = CloneCameraFrame(keys[index]);
            MakeSampledCameraKey(key);
            return key;
        }).ToList();
        foreach (int index in NeighboringTrajectoryIntervals(sampled, keys.Count))
        {
            var retained = TimelineMath.FreezeCameraIncomingTangents(keys, index);
            if (retained == keys[index].IncomingTangents) continue;
            var key = CloneCameraFrame(keys[index]);
            key.IncomingTangents = retained;
            changed.Add(key);
        }
        var touched = changed.Concat(inserted).Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
        if (!TryPlanTimedKeys(keys, touched, changed.Concat(inserted), out var planned) || planned == null) return [];
        var groups = PlanTrajectoryGroupMembers(keys, additions, inserted, null, "camera");
        BeginViewportCameraKeysEdit(touched, groups.Keys.Select(group => group.Id).ToHashSet(StringComparer.Ordinal));
        CameraTimeline.Keyframes = planned;
        foreach (var (group, members) in groups) group.Members.AddRange(members);
        UpdateViewportCameraEditor();
        return inserted;
    }

    internal IReadOnlyList<ActorRootKeyframe> ResampleViewportRoot(IReadOnlySet<string> ids, int framesPerSecond)
    {
        if (!CanEditViewportRoot || IsActorWorkspaceRecording || SelectedActorWorkspaceEntry is not { } actor) return [];
        var keys = ActorTimeline.Keyframes;
        var additions = PlanTrajectorySamples(keys, ids, framesPerSecond, ActorRootPlaybackScale,
            CanJoinRootTrajectoryKeys);
        if (additions.Count == 0) return [];

        var inserted = new List<ActorRootKeyframe>(additions.Count);
        foreach (var (time, _) in additions)
        {
            var sample = TimelineMath.SampleRoot(ActorTimeline, time);
            if (!ActorRootKeyframe.IsFinitePosition(sample.Position) || !float.IsFinite(sample.Rotation) ||
                sample.ModelRotation is { } rotation && !ActorRootKeyframe.IsValidRotation(rotation)) return [];
            sample.Id = NewKeyframeId();
            sample.Time = time;
            sample.Interpolation = KeyframeInterpolationMode.Smooth;
            inserted.Add(sample);
        }
        var sampled = additions.Select(item => item.EndIndex).ToHashSet();
        var changed = sampled.Select(index =>
        {
            var key = CloneActorFrame(keys[index]);
            key.Interpolation = KeyframeInterpolationMode.Smooth;
            key.IncomingBend = Vector2.Zero;
            key.IncomingTangents = null;
            return key;
        }).ToList();
        foreach (int index in NeighboringTrajectoryIntervals(sampled, keys.Count))
        {
            var retained = TimelineMath.FreezeRootIncomingTangents(keys, index);
            if (retained == keys[index].IncomingTangents) continue;
            var key = CloneActorFrame(keys[index]);
            key.IncomingTangents = retained;
            changed.Add(key);
        }
        var touched = changed.Concat(inserted).Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
        if (!TryPlanTimedKeys(keys, touched, changed.Concat(inserted), out var planned) || planned == null) return [];
        var actors = ActorWorkspaceEntries.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var groups = PlanTrajectoryGroupMembers(keys, additions, inserted, actor.Id, "root");
        PushEditorUndoSnapshot(CaptureWorldKeyHistory(groups.Keys.Select(group => group.Id).ToHashSet(StringComparer.Ordinal), includeWorld: false,
            roots: [ReadRootKeyHistory(actor.Id, touched, actors)]), clearRedo: true);
        ActorTimeline.Keyframes = planned;
        foreach (var (group, members) in groups) group.Members.AddRange(members);
        CaptureCurrentRootToSelectedWorkspaceEntry(normalizeTracks: false);
        return inserted;
    }

    private static IEnumerable<int> NeighboringTrajectoryIntervals(HashSet<int> changed, int count) =>
        changed.SelectMany(index => new[] { index - 1, index + 1 })
            .Where(index => index > 0 && index < count && !changed.Contains(index)).Distinct();

    private Dictionary<TimelineKeyGroup, List<string>> PlanTrajectoryGroupMembers<T>(IReadOnlyList<T> original,
        IReadOnlyList<(float Time, int EndIndex)> additions, IReadOnlyList<T> inserted, string? role, string lane)
        where T : ITimedKeyframe
    {
        var result = new Dictionary<TimelineKeyGroup, List<string>>();
        if (timelineKeyGroups.Count == 0) return result;
        var membersByToken = new Dictionary<string, TimelineKeyGroup>(StringComparer.Ordinal);
        foreach (var group in timelineKeyGroups)
            foreach (var member in group.Members)
                membersByToken.TryAdd(member, group);
        for (int i = 0; i < additions.Count; i++)
        {
            int end = additions[i].EndIndex;
            var group = membersByToken.GetValueOrDefault(PoseKeyToken(role, lane, original[end - 1].Id));
            if (group == null || group != membersByToken.GetValueOrDefault(PoseKeyToken(role, lane, original[end].Id))) continue;
            if (!result.TryGetValue(group, out var members)) result.Add(group, members = []);
            members.Add(PoseKeyToken(role, lane, inserted[i].Id));
        }
        return result;
    }

    private static void MakeSampledCameraKey(CameraKeyframe key)
    {
        key.Kind = CameraKeyframeKind.Smooth;
        key.Interpolation = KeyframeInterpolationMode.Smooth;
        key.ArcOffsetHorizontal = key.ArcOffsetVertical = 0;
        key.TrimmedIncomingCurve = null;
        key.IncomingTangents = null;
        key.IncomingOrbit = null;
    }

    private static List<(float Time, int EndIndex)> PlanTrajectorySamples<T>(IReadOnlyList<T> keys,
        IReadOnlySet<string> ids, int framesPerSecond, float rate, Func<T, T, bool> canSample)
        where T : ITimedKeyframe
    {
        if (ids.Count < 2 || framesPerSecond is not (30 or 60) || !float.IsFinite(rate) || rate <= 0) return [];
        var samples = new List<(float Time, int EndIndex)>();
        double secondsPerFrame = rate / (double)framesPerSecond;
        (float Time, int EndIndex)? midpoint = null;
        for (int endIndex = 1; endIndex < keys.Count; endIndex++)
        {
            var start = keys[endIndex - 1];
            var end = keys[endIndex];
            if (!ids.Contains(start.Id) || !ids.Contains(end.Id) || !canSample(start, end) || !float.IsFinite(start.Time) || !float.IsFinite(end.Time) || end.Time <= start.Time)
                continue;
            // Keep an authored key as the representative of its nearest frame.
            // A new key a few microseconds away would create a false drag boundary.
            double first = Math.Ceiling(start.Time / secondsPerFrame + .5);
            double last = Math.Floor(end.Time / secondsPerFrame - .5);
            if (last >= long.MaxValue || last - first + 1 > MaximumTrajectorySamples - samples.Count) return [];
            float previous = start.Time;
            for (long frame = (long)first; frame <= last; frame++)
            {
                float time = (float)(frame * secondsPerFrame);
                if (time <= previous || time >= end.Time) continue;
                samples.Add((time, endIndex));
                previous = time;
            }
            float center = (float)(((double)start.Time + end.Time) * .5);
            if (ids.Count == 2 && center > start.Time && center < end.Time) midpoint = (center, endIndex);
        }
        if (samples.Count == 0 && midpoint.HasValue) samples.Add(midpoint.Value);
        return samples;
    }
}
