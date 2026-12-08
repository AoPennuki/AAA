#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal bool CanEditViewportCameraKey => IsCameraTrackEnabled("camera") &&
        !IsCameraRecording && !IsDirectorPlaying && !IsCameraPlaying &&
        !IsActorPlaying && !IsActorWorkspacePlaying;

    internal static float StepTrajectoryDisplayTime(float displayTime, int fps, int direction)
    {
        double frame = (double)displayTime * fps;
        double next = direction > 0 ? Math.Floor(frame + .0001) + 1 : Math.Ceiling(frame - .0001) - 1;
        return (float)(Math.Max(0, next) / fps);
    }

    private static T? FindExistingTrajectoryStepKey<T>(List<T> keys, float gridTime, float currentTime, int direction)
        where T : class, ITimedKeyframe
    {
        // The director grid and authored track can round to adjacent float times after scaling.
        float lower = MathF.BitDecrement(gridTime);
        float upper = MathF.BitIncrement(gridTime);
        T? match = null;
        foreach (var key in keys)
        {
            float time = key.Time;
            if (time < lower) continue;
            if (time > upper) break;
            if (IsPlaybackHold(key.Id) || (direction > 0 ? time <= currentTime : time >= currentTime)) continue;
            if (time == gridTime) return key;
            if (match == null || MathF.Abs(time - gridTime) < MathF.Abs(match.Time - gridTime))
                match = key;
        }
        return match;
    }

    internal bool StepViewportCameraFrame(int fps, int direction)
    {
        if (!CanEditViewportCameraKey || fps is not (30 or 60) || direction is not (-1 or 1) ||
            CameraTimeline.Keyframes.Count == 0) return false;
        var keys = CameraTimeline.Keyframes;
        int last = keys.FindLastIndex(key => !IsPlaybackHold(key.Id));
        if (last < 0) return false;
        float current = CameraState.CurrentTime;
        float lastDisplay = ToDirectorCameraTime(keys[last].Time);
        float nextDisplay = Math.Min(lastDisplay, StepTrajectoryDisplayTime(ToDirectorCameraTime(current), fps, direction));
        float next = CameraTimelineTimeFromDirector(nextDisplay);
        var key = nextDisplay == lastDisplay ? keys[last] : FindExistingTrajectoryStepKey(keys, next, current, direction);
        if (key != null)
        {
            next = key.Time;
            nextDisplay = ToDirectorCameraTime(next);
        }
        if (next == current) return false;
        // Move the editing cursor while retaining the camera used to inspect the path.
        CameraState.SelectedKeyframeId = key?.Id;
        SetPlaybackCursor(nextDisplay, evaluate: false, actorPanel: false, exactCameraTime: next);
        UpdateViewportCameraEditor();
        return true;
    }

    internal CameraKeyframe? ReadViewportCameraKey(out bool authored)
    {
        authored = false;
        if (!CanEditViewportCameraKey) return null;
        var keys = CameraTimeline.Keyframes;
        if (CameraState.SelectedKeyframeId is { } selectedId &&
            keys.Find(key => key.Id == selectedId && !IsPlaybackHold(key.Id)) is { } selected)
        {
            authored = true;
            return selected;
        }
        float time = CameraState.CurrentTime;
        int end = keys.FindIndex(key => key.Time >= time);
        if (end < 0 || IsPlaybackHold(keys[end].Id)) return null;
        var next = keys[end];
        if (next.Time == time)
        {
            authored = true;
            return next;
        }
        if (end == 0) return null;

        var sample = TimelineMath.SampleCameraMotion(CameraTimeline, time);
        sample.Id = NewKeyframeId();
        sample.Time = time;
        MakeSampledCameraKey(sample);
        if (next.Kind == CameraKeyframeKind.Cut || next.Interpolation == KeyframeInterpolationMode.Cut)
            sample.Interpolation = KeyframeInterpolationMode.Cut;
        else if (next.Interpolation == KeyframeInterpolationMode.Curve)
            sample.Interpolation = KeyframeInterpolationMode.Curve;
        return sample;
    }

    internal bool TryEditViewportCameraKey(CameraKeyframe initial, Vector3 translation, Quaternion rotation,
        bool beginEdit, bool insertAtCursor = false)
    {
        if (!CanEditViewportCameraKey || IsPlaybackHold(initial.Id) ||
            !ActorRootKeyframe.IsFinitePosition(translation) || !ActorRootKeyframe.IsValidRotation(rotation))
            return false;

        var keys = CameraTimeline.Keyframes;
        int index = keys.FindIndex(key => key.Id == initial.Id && key.Time == initial.Time);
        bool insert = index < 0;
        if (insert)
        {
            if (!insertAtCursor || !beginEdit || CameraState.CurrentTime != initial.Time ||
                keys.Exists(key => key.Id == initial.Id)) return false;
            index = keys.FindIndex(key => key.Time >= initial.Time);
            if (index <= 0 || keys[index].Time - initial.Time <= .00001f ||
                initial.Time - keys[index - 1].Time <= .00001f || IsPlaybackHold(keys[index].Id)) return false;
        }
        rotation = Quaternion.Normalize(rotation);
        if (insert && translation == Vector3.Zero &&
            (rotation == Quaternion.Identity || rotation == Quaternion.Negate(Quaternion.Identity))) return false;
        var current = insert ? initial : keys[index];
        var initialDirection = initial.LookAt - initial.Position;
        var turnedDirection = Vector3.Transform(initialDirection, rotation);
        // The drag keeps its initial pose, but the inserted key owns the split tangents.
        var updated = CloneCameraFrame(insertAtCursor ? current : initial);
        updated.Position = initial.Position + translation;
        updated.LookAt = updated.Position + turnedDirection;
        if (initial.TrimmedIncomingCurve is { } trim)
        {
            Vector3 endpoint = updated.Position + Vector3.Transform(trim.Position - initial.Position, rotation);
            Vector3 lookAt = endpoint + Vector3.Transform(trim.LookAt - trim.Position, rotation);
            if (!ActorRootKeyframe.IsFinitePosition(endpoint) || !ActorRootKeyframe.IsFinitePosition(lookAt)) return false;
            var sourceEnd = trim.SampleEndpoint(initial);
            var angles = CloneCameraFrame(sourceEnd);
            angles.Position = endpoint;
            angles.LookAt = lookAt;
            UpdateCameraAnglesFromLookAt(angles);
            SetEditedRoll(sourceEnd, angles, rotation);
            updated.TrimmedIncomingCurve = trim with
            {
                Position = endpoint,
                LookAt = lookAt,
                HorizontalRotation = angles.HorizontalRotation,
                VerticalRotation = angles.VerticalRotation,
                Roll = angles.Roll,
            };
        }

        if (!ActorRootKeyframe.IsFinitePosition(updated.Position) || !ActorRootKeyframe.IsFinitePosition(updated.LookAt)) return false;
        UpdateCameraAnglesFromLookAt(updated);
        SetEditedRoll(initial, updated, rotation);
        if (current.Position == updated.Position && current.LookAt == updated.LookAt &&
            MathF.Abs(MathF.IEEERemainder(current.Roll - updated.Roll, 2 * MathF.PI)) <= 1e-6f) return false;

        var retained = insert ? PrepareViewportCameraInsertion(keys, index, updated) : null;
        if (beginEdit)
            BeginViewportCameraKeysEdit(retained == null ? [initial.Id] : retained.Select(item => item.Key.Id).Prepend(initial.Id));

        if (retained != null)
        {
            foreach (var (retainedIndex, key) in retained) keys[retainedIndex] = key;
            keys.Insert(index, updated);
        }
        else keys[index] = updated;
        CameraState.SelectedKeyframeId = updated.Id;
        manualCameraFrame = CloneCameraFrame(updated);
        return true;
    }

    private static void SetEditedRoll(CameraKeyframe source, CameraKeyframe target, Quaternion rotation)
    {
        target.Roll = source.Roll;
        if (rotation != Quaternion.Identity && rotation != Quaternion.Negate(Quaternion.Identity) &&
            CameraReadMath.TryReadCameraAxes(source, out var right, out _, out _))
            CameraReadMath.UpdateRollFromRight(target, Vector3.Transform(right, rotation));
    }

    private static List<(int Index, CameraKeyframe Key)> PrepareViewportCameraInsertion(
        List<CameraKeyframe> keys, int insert, CameraKeyframe frame)
    {
        var retained = new List<(int Index, CameraKeyframe Key)>(3);
        RetainNeighbor(insert - 1);
        RetainNeighbor(insert + 1);
        var end = keys[insert];
        if (end.Kind == CameraKeyframeKind.Cut || end.Interpolation == KeyframeInterpolationMode.Cut) return retained;
        if ((end.TrimmedIncomingCurve?.Kind ?? end.Kind) == CameraKeyframeKind.Recorded)
            frame.Kind = CameraKeyframeKind.Recorded;
        if (TimelineMath.SplitCameraOrbit(keys[insert - 1], end, frame.Time) is { } orbit)
        {
            var right = CloneCameraFrame(end);
            SetOrbit(frame, orbit.Left);
            SetOrbit(right, orbit.Right);
            retained.Add((insert, right));
        }
        else if (TimelineMath.SplitCameraIncomingTangents(keys, insert, frame.Time) is { } split)
        {
            var right = CloneCameraFrame(end);
            right.Kind = frame.Kind;
            SetSplitCurve(keys[insert - 1], frame, split.Left);
            SetSplitCurve(frame, right, split.Right);
            retained.Add((insert, right));
        }
        else if (TimelineMath.IsCameraCurveEligible(end) && !TimelineMath.SameCameraFollowSpace(keys[insert - 1], end))
        {
            frame.Interpolation = KeyframeInterpolationMode.Smooth;
            if (end.Interpolation == KeyframeInterpolationMode.Curve)
            {
                var right = CloneCameraFrame(end);
                right.Interpolation = KeyframeInterpolationMode.Smooth;
                right.IncomingTangents = null;
                retained.Add((insert, right));
            }
        }
        return retained;

        static void SetOrbit(CameraKeyframe key, CameraOrbitSlice orbit)
        {
            MakeSampledCameraKey(key);
            key.IncomingOrbit = orbit;
        }

        static void SetSplitCurve(CameraKeyframe start, CameraKeyframe key, CameraCurveTangents tangents)
        {
            key.Interpolation = KeyframeInterpolationMode.Curve;
            key.ArcOffsetHorizontal = key.ArcOffsetVertical = 0;
            key.TrimmedIncomingCurve = null;
            key.IncomingTangents = tangents with { PreserveAcrossFollowBoundary = !TimelineMath.SameCameraFollowSpace(start, key) };
        }

        void RetainNeighbor(int index)
        {
            if (TimelineMath.FreezeCameraIncomingTangents(keys, index) is not { } tangents ||
                keys[index].IncomingTangents == tangents) return;
            var key = CloneCameraFrame(keys[index]);
            key.IncomingTangents = tangents;
            retained.Add((index, key));
        }
    }
}

