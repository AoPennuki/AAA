#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal static bool IsCameraKeyLane(string lane) => lane is "camera" or "lens" or "fov" or "distance" or "dof";

    private IReadOnlyList<ITimedKeyframe> CameraKeyLane(string lane) => lane switch
    {
        "camera" => CameraTimeline.Keyframes,
        "lens" => CameraTimeline.LensKeyframes,
        "fov" => CameraTimeline.FovKeyframes,
        "distance" => CameraTimeline.DistanceKeyframes,
        "dof" => CameraTimeline.DofKeyframes,
        _ => throw new ArgumentOutOfRangeException(nameof(lane)),
    };

    private sealed record CameraLaneEdit(string Lane, List<ITimedKeyframe> Keys);
    private sealed record CameraLaneHistory(string Lane, HashSet<string> Ids, ITimedKeyframe[] Keys);

    private bool PlanCameraKeyPaste(List<ClipboardKey> staged, bool exactMarker, string? markerLane, float directorTime,
        bool overwrite, List<CameraLaneEdit> plans)
    {
        foreach (var batch in staged.Where(item => IsCameraKeyLane(item.Track)).GroupBy(item => item.Track))
        {
            float? companion = exactMarker && batch.Key != markerLane ? directorTime : null;
            if (!MatchPastedTimedKeys(batch, CameraKeyLane(batch.Key), CameraPlaybackScale, exactMarker, companion,
                    overwrite, out var keys) || keys == null) return false;
            plans.Add(new(batch.Key, keys));
        }
        return true;
    }

    private CameraLaneHistory ReadCameraKeyHistory(string lane, HashSet<string> ids) => new(lane, ids,
        CameraKeyLane(lane).Where(key => ids.Contains(key.Id)).Select(key => CloneCameraClipboardKey(lane, key)).ToArray());

    private static ITimedKeyframe CloneCameraClipboardKey(string lane, ITimedKeyframe key) =>
        (ITimedKeyframe)CloneClipboardFrame(lane, key, key.Time, false);

    private bool TryPlanCameraGroupTimes(HashSet<string> tokens, Func<float, float, float> mapTime,
        HashSet<string> found, List<CameraLaneEdit> edits, List<CameraLaneHistory>? history, out bool changed)
    {
        changed = false;
        var global = tokens.Where(token => !token.StartsWith("actor:", StringComparison.Ordinal));
        foreach (var batch in global.GroupBy(token => token[..token.IndexOf(':')]).Where(batch => IsCameraKeyLane(batch.Key)))
        {
            string lane = batch.Key;
            var ids = batch.Select(token => token[(lane.Length + 1)..]).ToHashSet(StringComparer.Ordinal);
            var current = CameraKeyLane(lane);
            var replacement = new List<ITimedKeyframe>();
            foreach (var key in current.Where(key => ids.Contains(key.Id)))
            {
                if (IsPlaybackHold(key.Id) || !found.Add(TimelineKeyId(lane, key.Id))) return false;
                float next = mapTime(key.Time, CameraPlaybackScale);
                changed |= next != key.Time;
                replacement.Add((ITimedKeyframe)CloneClipboardFrame(lane, key, next, false));
            }
            if (!TryPlanTimedKeys(current, ids, replacement, out var keys) || keys == null) return false;
            edits.Add(new(lane, keys));
            history?.Add(ReadCameraKeyHistory(lane, ids));
        }
        return true;
    }

    private bool TryPlanCameraKeyHistory(IEnumerable<CameraLaneHistory> history, out List<CameraLaneEdit> plans)
    {
        plans = [];
        foreach (var camera in history)
        {
            var replacement = camera.Keys.Select(key => CloneCameraClipboardKey(camera.Lane, key));
            if (!TryPlanTimedKeys(CameraKeyLane(camera.Lane), camera.Ids, replacement, out var keys) || keys == null) return false;
            plans.Add(new(camera.Lane, keys));
        }
        return true;
    }

    private void CommitCameraKeyEdits(List<CameraLaneEdit> plans)
    {
        foreach (var (lane, keys) in plans)
        {
            switch (lane)
            {
                case "camera": CameraTimeline.Keyframes = keys.Cast<CameraKeyframe>().ToList(); break;
                case "lens": CameraTimeline.LensKeyframes = keys.Cast<CameraLensKeyframe>().ToList(); break;
                case "fov": CameraTimeline.FovKeyframes = keys.Cast<CameraLensKeyframe>().ToList(); break;
                case "distance": CameraTimeline.DistanceKeyframes = keys.Cast<CameraLensKeyframe>().ToList(); break;
                case "dof": CameraTimeline.DofKeyframes = keys.Cast<CameraDofKeyframe>().ToList(); break;
            }
        }
    }

    private void RefreshEditedCameraKeys(List<CameraLaneEdit> edits) =>
        RefreshEditedCameraLanes(edits.Select(edit => edit.Lane));

    private void RefreshEditedCameraLanes(IEnumerable<string> editedLanes, float? evaluatedDirectorTime = null)
    {
        var lanes = editedLanes.ToArray();
        if (lanes.Length == 0) return;
        SyncCameraStateDuration();
        if (IsCameraRecording || cameraDriver.IsFreeCameraEnabled) return;
        // Use the clock that owns the view. A pinned actor may be editing a different instant.
        bool cameraTransport = IsCameraPlaying || pausedPlayback?.Camera == true;
        bool depthOnly = lanes.All(lane => lane == "dof");
        var playback = CurrentCameraTransportPosition(depthOnly);
        float time = playback?.Time ?? (evaluatedDirectorTime is { } at ? CameraTimelineTimeFromDirector(at) : CameraState.CurrentTime);
        float? rootTime = playback != null ? playback.Value.RootTime :
            evaluatedDirectorTime is { } sceneTime ? ActorRootTimelineTimeFromDirector(sceneTime) : null;
        if ((cameraTransport || IsUsingExperimentalCameraBackend) && !depthOnly)
            ApplyCameraAtTime(time, rootTime);
        else if (lanes.Contains("dof"))
            ApplyCameraDofAtTime(time);
    }
}
