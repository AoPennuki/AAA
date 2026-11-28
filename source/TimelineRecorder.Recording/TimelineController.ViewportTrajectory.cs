#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal static float TrajectoryDragWeight(float time, float start, float pivot, float end)
    {
        if (time <= start || time >= end) return 0;
        if (time == pivot) return 1;
        float length = time < pivot ? pivot - start : end - pivot;
        float t = length > 0 ? Math.Clamp(MathF.Abs(time - pivot) / length, 0, 1) : 1;
        return 1 - t * t * (3 - 2 * t);
    }

    internal static bool CanJoinCameraTrajectoryKeys(CameraKeyframe start, CameraKeyframe end) =>
        !IsPlaybackHold(start.Id) && !IsPlaybackHold(end.Id) &&
        end.Kind != CameraKeyframeKind.Cut && end.Interpolation != KeyframeInterpolationMode.Cut &&
        TimelineMath.SameCameraFollowSpace(start, end);

    internal static bool CanJoinRootTrajectoryKeys(ActorRootKeyframe start, ActorRootKeyframe end) =>
        !IsPlaybackHold(start.Id) && !IsPlaybackHold(end.Id) && end.Interpolation != KeyframeInterpolationMode.Cut;

    internal bool SetViewportCameraCurve(IReadOnlySet<string> ids, bool enable)
    {
        if (!CanEditViewportCameraKey) return false;
        var keys = CameraTimeline.Keyframes;
        var mode = enable ? KeyframeInterpolationMode.Curve : KeyframeInterpolationMode.Smooth;
        var indices = Enumerable.Range(1, Math.Max(0, keys.Count - 1)).Where(i =>
            ids.Contains(keys[i].Id) && (ids.Count == 1 || ids.Contains(keys[i - 1].Id)) &&
            CanJoinCameraTrajectoryKeys(keys[i - 1], keys[i]) && TimelineMath.IsCameraCurveEligible(keys[i])).ToHashSet();
        if (!indices.Any(i => keys[i].Interpolation != mode || keys[i].IncomingTangents != null)) return false;
        var neighbors = NeighboringTrajectoryIntervals(indices, keys.Count)
            .Select(i => (Index: i, Tangents: TimelineMath.FreezeCameraIncomingTangents(keys, i)))
            .Where(item => item.Tangents != keys[item.Index].IncomingTangents).ToArray();
        BeginViewportCameraKeysEdit(indices.Concat(neighbors.Select(item => item.Index)).Select(i => keys[i].Id));
        foreach (int i in indices)
        {
            var key = CloneCameraFrame(keys[i]);
            key.Interpolation = mode;
            key.IncomingTangents = null;
            keys[i] = key;
        }
        foreach (var (index, tangents) in neighbors)
        {
            var key = CloneCameraFrame(keys[index]);
            key.IncomingTangents = tangents;
            keys[index] = key;
        }
        UpdateViewportCameraEditor();
        return true;
    }

    internal bool SetViewportRootCurve(IReadOnlySet<string> ids, bool enable)
    {
        if (!CanEditViewportRoot || SelectedActorWorkspaceEntry is not { } actor) return false;
        var keys = ActorTimeline.Keyframes;
        var mode = enable ? KeyframeInterpolationMode.Curve : KeyframeInterpolationMode.Smooth;
        var indices = Enumerable.Range(1, Math.Max(0, keys.Count - 1)).Where(i =>
            ids.Contains(keys[i].Id) && (ids.Count == 1 || ids.Contains(keys[i - 1].Id)) &&
            CanJoinRootTrajectoryKeys(keys[i - 1], keys[i]) && keys[i].IncomingBend == Vector2.Zero).ToHashSet();
        if (!indices.Any(i => keys[i].Interpolation != mode || keys[i].IncomingTangents != null)) return false;
        var neighbors = NeighboringTrajectoryIntervals(indices, keys.Count)
            .Select(i => (Index: i, Tangents: TimelineMath.FreezeRootIncomingTangents(keys, i)))
            .Where(item => item.Tangents != keys[item.Index].IncomingTangents).ToArray();
        var touched = indices.Concat(neighbors.Select(item => item.Index)).ToArray();
        BeginViewportRootEdit(actor, touched.Select(i => keys[i].Id).ToHashSet(StringComparer.Ordinal));
        foreach (int i in indices)
        {
            var key = CloneActorFrame(keys[i]);
            key.Interpolation = mode;
            key.IncomingTangents = null;
            keys[i] = key;
        }
        foreach (var (index, tangents) in neighbors)
        {
            var key = CloneActorFrame(keys[index]);
            key.IncomingTangents = tangents;
            keys[index] = key;
        }
        SyncViewportRootTransforms(actor, touched);
        return true;
    }

    internal bool TryShapeViewportCamera(IReadOnlyList<CameraKeyframe> original, CameraKeyframe pivot,
        Vector3 delta, bool beginEdit, CameraKeyframe? following)
    {
        if (!CanEditViewportCameraKey || !ActorRootKeyframe.IsFinitePosition(delta)) return false;
        var keys = CameraTimeline.Keyframes;
        int start = LocateTrajectoryShape(keys, original, pivot.Id, CanJoinCameraTrajectoryKeys, out int pivotIndex);
        if (start < 0) return false;
        int afterIndex = start + original.Count;
        if (!MatchesFollowing(keys, afterIndex, following)) return false;
        bool shaping = delta != Vector3.Zero;
        var edits = new CameraKeyframe[original.Count];
        bool changed = false;
        for (int i = 0; i < original.Count; i++)
        {
            var key = CloneCameraFrame(original[i]);
            Vector3 offset = delta * TrajectoryDragWeight(key.Time, original[0].Time, original[pivotIndex].Time, original[^1].Time);
            key.Position += offset;
            key.LookAt += offset;
            if (key.TrimmedIncomingCurve is { } trim)
                key.TrimmedIncomingCurve = trim with { Position = trim.Position + offset, LookAt = trim.LookAt + offset };
            if (shaping && i == 0)
                key.IncomingTangents = TimelineMath.FreezeCameraIncomingTangents(keys, start);
            if (shaping && i > 0 && TimelineMath.IsCameraCurveEligible(key))
            {
                key.IncomingTangents = null;
                key.Interpolation = KeyframeInterpolationMode.Curve;
            }
            if (!ActorRootKeyframe.IsFinitePosition(key.Position) || !ActorRootKeyframe.IsFinitePosition(key.LookAt) ||
                key.TrimmedIncomingCurve is { } endpoint &&
                (!ActorRootKeyframe.IsFinitePosition(endpoint.Position) || !ActorRootKeyframe.IsFinitePosition(endpoint.LookAt))) return false;
            edits[i] = key;
            var current = keys[start + i];
            changed |= current.Position != key.Position || current.Interpolation != key.Interpolation ||
                current.TrimmedIncomingCurve != key.TrimmedIncomingCurve ||
                current.IncomingTangents != key.IncomingTangents;
        }
        var after = following == null ? null : CloneCameraFrame(keys[afterIndex]);
        if (after != null)
        {
            after.IncomingTangents = shaping ? TimelineMath.FreezeCameraIncomingTangents(keys, afterIndex) : following!.IncomingTangents;
            if (keys[afterIndex].IncomingTangents == after.IncomingTangents) after = null;
        }
        if (!changed && after == null) return false;
        if (beginEdit)
        {
            var touched = original.Select(key => key.Id);
            BeginViewportCameraKeysEdit(after == null ? touched : touched.Append(after.Id));
        }
        for (int i = 0; i < edits.Length; i++) keys[start + i] = edits[i];
        if (after != null) keys[afterIndex] = after;
        UpdateViewportCameraEditor();
        return true;
    }

    internal bool TryShapeViewportRoot(IReadOnlyList<ActorRootKeyframe> original, string pivotId,
        Vector3 delta, bool beginEdit, ActorRootKeyframe? following)
    {
        if (!CanEditViewportRoot || SelectedActorWorkspaceEntry is not { } actor ||
            !ActorRootKeyframe.IsFinitePosition(delta)) return false;
        var keys = ActorTimeline.Keyframes;
        int start = LocateTrajectoryShape(keys, original, pivotId, CanJoinRootTrajectoryKeys, out int pivotIndex);
        if (start < 0) return false;
        int afterIndex = start + original.Count;
        if (!MatchesFollowing(keys, afterIndex, following)) return false;
        bool shaping = delta != Vector3.Zero;
        var edits = new ActorRootKeyframe[original.Count];
        bool changed = false;
        for (int i = 0; i < original.Count; i++)
        {
            var key = CloneActorFrame(original[i]);
            key.Position += delta * TrajectoryDragWeight(key.Time, original[0].Time, original[pivotIndex].Time, original[^1].Time);
            if (shaping && i == 0)
                key.IncomingTangents = TimelineMath.FreezeRootIncomingTangents(keys, start);
            if (shaping && i > 0 && key.IncomingBend == Vector2.Zero)
            {
                key.IncomingTangents = null;
                key.Interpolation = KeyframeInterpolationMode.Curve;
            }
            if (!ActorRootKeyframe.IsFinitePosition(key.Position)) return false;
            edits[i] = key;
            var current = keys[start + i];
            changed |= current.Position != key.Position || current.Interpolation != key.Interpolation ||
                current.IncomingTangents != key.IncomingTangents;
        }
        var after = following == null ? null : CloneActorFrame(keys[afterIndex]);
        if (after != null)
        {
            after.IncomingTangents = shaping ? TimelineMath.FreezeRootIncomingTangents(keys, afterIndex) : following!.IncomingTangents;
            if (keys[afterIndex].IncomingTangents == after.IncomingTangents) after = null;
        }
        if (!changed && after == null) return false;
        var preview = CloneActorFrame(edits[pivotIndex]);
        preview.Position += ActorTimeline.AuthoredPositionOffset;
        if (!ActorRootKeyframe.IsFinitePosition(preview.Position) || !actorDriver.TryApply(actor.Binding, preview)) return false;
        if (beginEdit)
        {
            var touched = original.Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
            if (after != null) touched.Add(after.Id);
            BeginViewportRootEdit(actor, touched);
        }
        for (int i = 0; i < edits.Length; i++) keys[start + i] = edits[i];
        if (after != null) keys[afterIndex] = after;
        manualActorFrame = preview;
        ManualActorKeyTime = preview.Time;
        SyncViewportRootTransforms(actor, Enumerable.Range(start, edits.Length + (after == null ? 0 : 1)).ToArray());
        RefreshViewportRootFollowCamera(actor);
        return true;
    }

    private static bool MatchesFollowing<T>(List<T> keys, int index, T? following) where T : class, ITimedKeyframe =>
        following == null ? index == keys.Count : index < keys.Count &&
            keys[index].Id == following.Id && keys[index].Time == following.Time;

    private static int LocateTrajectoryShape<T>(List<T> keys, IReadOnlyList<T> original, string pivot,
        Func<T, T, bool> canJoin, out int pivotIndex) where T : ITimedKeyframe
    {
        pivotIndex = -1;
        if (original.Count < 3) return -1;
        int start = keys.FindIndex(key => key.Id == original[0].Id);
        if (start < 0 || keys.Count - start < original.Count) return -1;
        for (int i = 0; i < original.Count; i++)
        {
            var current = keys[start + i];
            if (current.Id != original[i].Id || current.Time != original[i].Time ||
                i > 0 && (!canJoin(keys[start + i - 1], current) || keys[start + i - 1].Time >= current.Time))
                return -1;
            if (current.Id == pivot) pivotIndex = i;
        }
        return pivotIndex > 0 && pivotIndex < original.Count - 1 ? start : -1;
    }

    private void BeginViewportCameraKeysEdit(IEnumerable<string> ids, HashSet<string>? groupIds = null) =>
        PushEditorUndoSnapshot(CaptureWorldKeyHistory(groupIds ?? new(StringComparer.Ordinal), includeWorld: false,
            cameras: [ReadCameraKeyHistory("camera", new(ids, StringComparer.Ordinal))]), clearRedo: true);

    private void UpdateViewportCameraEditor()
    {
        var key = CameraTimeline.Keyframes.Find(candidate => candidate.Id == CameraState.SelectedKeyframeId);
        if (key != null) manualCameraFrame = CloneCameraFrame(key);
    }
}
