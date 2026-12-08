#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private (string ActorId, string? KeyId, float Time)? viewportRootKeyPreview;

    private bool IsViewingRootFrame(TimelineActorEntity actor) =>
        scrubbingBoneTracks && CanEditViewportRoot && viewportRootKeyPreview is { } preview &&
        preview.ActorId == actor.Id && preview.ActorId == SelectedActorWorkspaceEntry?.Id &&
        preview.KeyId == ActorState.SelectedKeyframeId && preview.Time == ActorWorkspaceState.CurrentTime;

    internal bool TryReadViewportRoot(out ActorRootKeyframe frame)
    {
        if (SelectedActorWorkspaceEntry is { } previewActor && IsViewingRootFrame(previewActor))
        {
            frame = CloneActorFrame(manualActorFrame);
            return true;
        }
        frame = new ActorRootKeyframe();
        return SelectedActorWorkspaceEntry is { } actor &&
            actorDriver.CurrentBinding is { } binding &&
            SameActorBinding(binding, actor.Binding) && actorDriver.TryRead(out frame);
    }

    internal bool TryReadViewportSceneObject(out SceneObjectFrame frame)
    {
        frame = new SceneObjectFrame();
        if (SelectedSceneObject is { IsAssembly: true } parent)
        {
            frame = SceneObjectEditorFrame(parent).Clone();
            return true;
        }
        return SelectedSceneObject is { Kind: not SceneObjectKind.ActorVfx } entry &&
            sceneObjectDriver?.TryRead(entry.Id, out frame) == true;
    }

    internal float ViewportRootTime => SelectedActorWorkspaceEntry is { } actor
        && !IsViewingRootFrame(actor) ? ActorRootTime(actor, ActorWorkspaceState.CurrentTime) : ActorWorkspaceState.CurrentTime;

    internal bool CanEditViewportRoot => SelectedActorWorkspaceEntry is { } actor &&
        !IsMirrorActorPinned(actor) && IsActorTrackEnabled(actor.Id, "root") && !RecordsActorRoot(actor) &&
        !IsActorPlaying && !IsActorWorkspacePlaying && !IsDirectorPlaying;

    internal bool CanSelectViewportRootKey(TimelineActorEntity actor) =>
        !IsActorRecording && !IsActorWorkspaceRecording && !actor.DisabledTracks.Contains("root");

    internal bool StepViewportRootFrame(int fps, int direction)
    {
        if (!CanEditViewportRoot || fps is not (30 or 60) || direction is not (-1 or 1)) return false;
        var keys = ActorTimeline.Keyframes;
        int last = keys.FindLastIndex(key => !IsPlaybackHold(key.Id));
        if (last < 0) return false;
        float current = ActorWorkspaceState.CurrentTime;
        float lastDisplay = ToDirectorActorRootTime(keys[last].Time);
        float nextDisplay = Math.Min(lastDisplay, StepTrajectoryDisplayTime(ToDirectorActorRootTime(current), fps, direction));
        float next = ActorRootTimelineTimeFromDirector(nextDisplay);
        var key = nextDisplay == lastDisplay ? keys[last] : FindExistingTrajectoryStepKey(keys, next, current, direction);
        if (key != null)
        {
            next = key.Time;
            nextDisplay = ToDirectorActorRootTime(next);
        }
        if (next == current) return false;
        SetPlaybackCursor(nextDisplay, evaluate: true, actorPanel: true, exactRootTime: next,
            viewportRootKey: key, sampleViewportRoot: key == null);
        return true;
    }

    internal bool TryEditViewportRoot(float time, string? keyId, Vector3 position, Quaternion rotation,
        bool beginEdit, out string? editedId)
    {
        editedId = keyId;
        if (!CanEditViewportRoot || SelectedActorWorkspaceEntry is not { } actor ||
            !float.IsFinite(time) || time < 0 || !ActorRootKeyframe.IsFinitePosition(position) ||
            !ActorRootKeyframe.IsValidRotation(rotation)) return false;
        var localPosition = position - ActorTimeline.AuthoredPositionOffset;
        if (!ActorRootKeyframe.IsFinitePosition(localPosition)) return false;
        var keys = ActorTimeline.Keyframes;
        bool exactFrame = IsViewingRootFrame(actor) && time == ActorWorkspaceState.CurrentTime;
        int index = keyId == null
            ? keys.FindIndex(k => exactFrame ? k.Time == time : Math.Abs(k.Time - time) < 0.00001f)
            : keys.FindIndex(k => k.Id == keyId);
        if (keyId != null && index < 0 || index >= 0 && IsPlaybackHold(keys[index].Id)) return false;
        var frame = index >= 0 ? CloneActorFrame(keys[index]) : TimelineMath.Sample(ActorTimeline, time);
        rotation = Quaternion.Normalize(rotation);
        int insert = -1;
        List<(int Index, ActorRootKeyframe Key)>? retained = null;
        if (index < 0)
        {
            var sampledRotation = frame.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame.Rotation);
            var sameHemisphere = Quaternion.Dot(sampledRotation, rotation) >= 0 ? rotation : Quaternion.Negate(rotation);
            if (frame.Position == position && Quaternion.Subtract(sampledRotation, sameHemisphere).LengthSquared() <= 1e-12f)
                return false;
            frame.Id = NewKeyframeId();
            frame.Time = time;
            frame.IncomingBend = Vector2.Zero;
            frame.IncomingTangents = null;
            insert = keys.FindIndex(key => key.Time > time);
            if (insert < 0) insert = keys.Count;
            retained = PrepareViewportRootInsertion(keys, insert, frame);
        }
        frame.Position = position;
        frame.ModelRotation = rotation;
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, rotation);
        frame.Rotation = MathF.Atan2(forward.X, forward.Z);
        if (!actorDriver.TryApply(actor.Binding, CloneActorFrame(frame))) return false;

        if (beginEdit)
        {
            HashSet<string> touched = [frame.Id];
            if (retained != null)
                foreach (var (_, key) in retained) touched.Add(key.Id);
            BeginViewportRootEdit(actor, touched);
        }
        manualActorFrame = CloneActorFrame(frame);
        ManualActorKeyTime = frame.Time;
        frame.Position = localPosition;
        if (retained != null)
        {
            foreach (var (retainedIndex, key) in retained) keys[retainedIndex] = key;
            keys.Insert(insert, frame);
            SyncActorStateDuration();
            CaptureCurrentRootToSelectedWorkspaceEntry(normalizeTracks: false);
        }
        else
        {
            keys[index] = frame;
            SyncViewportRootTransforms(actor, [index]);
        }
        ActorState.SelectedKeyframeId = frame.Id;
        if (viewportRootKeyPreview is { } preview && preview.ActorId == actor.Id && preview.Time == frame.Time)
            viewportRootKeyPreview = (actor.Id, frame.Id, frame.Time);
        RefreshViewportRootFollowCamera(actor);
        editedId = frame.Id;
        return true;
    }

    private static List<(int Index, ActorRootKeyframe Key)> PrepareViewportRootInsertion(
        List<ActorRootKeyframe> keys, int insert, ActorRootKeyframe frame)
    {
        var retained = new List<(int Index, ActorRootKeyframe Key)>(3);
        RetainNeighbor(insert - 1);
        RetainNeighbor(insert + 1);
        if (insert > 0 && insert < keys.Count)
        {
            var end = keys[insert];
            frame.Interpolation = end.Interpolation;
            if (TimelineMath.SplitRootIncomingTangents(keys, insert, frame.Time) is { } split)
            {
                frame.Interpolation = KeyframeInterpolationMode.Curve;
                frame.IncomingTangents = split.Left;
                var right = CloneActorFrame(end);
                right.Interpolation = KeyframeInterpolationMode.Curve;
                right.IncomingBend = Vector2.Zero;
                right.IncomingTangents = split.Right;
                retained.Add((insert, right));
            }
        }
        return retained;

        void RetainNeighbor(int index)
        {
            if (TimelineMath.FreezeRootIncomingTangents(keys, index) is not { } tangents ||
                keys[index].IncomingTangents == tangents) return;
            var key = CloneActorFrame(keys[index]);
            key.IncomingTangents = tangents;
            retained.Add((index, key));
        }
    }

    private void BeginViewportRootEdit(TimelineActorEntity actor, HashSet<string> ids, bool includePathOffset = false)
    {
        var actors = ActorWorkspaceEntries.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var history = ReadRootKeyHistory(actor.Id, ids, actors, includePathOffset);
        PushEditorUndoSnapshot(CaptureWorldKeyHistory([], includeWorld: false, roots: [history]), clearRedo: true);
    }

    private void ApplyViewportRootOffset(TimelineActorEntity actor, Vector3 offset)
    {
        if (SelectedActorWorkspaceEntry?.Id == actor.Id)
        {
            var position = manualActorFrame.Position + (offset - ActorTimeline.AuthoredPositionOffset);
            if (ActorRootKeyframe.IsFinitePosition(position)) manualActorFrame.Position = position;
            ActorTimeline.AuthoredPositionOffset = offset;
        }
        actor.RootTimeline.AuthoredPositionOffset = offset;
    }

    private void SyncViewportRootTransforms(TimelineActorEntity actor, IReadOnlyList<int> indices)
    {
        var editor = ActorTimeline;
        var workspace = actor.RootTimeline;
        var source = editor.Keyframes;
        var target = workspace.Keyframes;
        // These edits preserve ID and time. Replace only their payloads in the aligned workspace copy.
        if (IsActorWorkspaceRecording || source.Count != target.Count ||
            editor.AuthoredPositionOffset != workspace.AuthoredPositionOffset ||
            indices.Any(i => source[i].Id != target[i].Id || source[i].Time != target[i].Time))
        {
            CaptureCurrentRootToSelectedWorkspaceEntry(normalizeTracks: false);
            return;
        }
        if (ReferenceEquals(source, target)) return;
        foreach (int index in indices)
            target[index] = CloneActorFrame(source[index]);
    }

    internal void SetViewportRootColor(Vector3? color)
    {
        if (SelectedActorWorkspaceEntry is not { } actor) return;
        actor.RootTimeline.TrajectoryColor = ActorTimeline.TrajectoryColor = TimelineIo.NormalizeTrajectoryColor(color);
    }

    internal bool SelectViewportRootKey(string actorId, string keyId)
    {
        if (SelectedActorWorkspaceEntry?.Id == actorId) return SelectViewportRootKey(keyId);
        var actor = ActorWorkspaceEntries.FirstOrDefault(entry => entry.Id == actorId);
        if (actor == null || !CanSelectViewportRootKey(actor) || IsPlaybackHold(keyId) ||
            !actor.RootTimeline.Keyframes.Exists(key => key.Id == keyId)) return false;
        SelectActorWorkspaceEntry(actorId);
        return SelectedActorWorkspaceEntry?.Id == actorId && SelectViewportRootKey(keyId);
    }

    internal bool SelectViewportSceneKey(string objectId, string keyId)
    {
        if (IsDirectorPlaying || string.IsNullOrEmpty(objectId)) return false;
        var entry = sceneObjects.Find(item => item.Id == objectId);
        if (entry == null || entry.Kind == SceneObjectKind.ActorVfx || entry.DisabledTracks.Contains("scene-transform")) return false;
        var key = entry.Keys.Find(item => item.Id == keyId);
        if (key == null) return false;
        SelectSceneObject(objectId);
        SetDirectorCurrentTime(key.Time, evaluate: true);
        SelectSceneObjectKey(objectId, keyId, cue: false);
        return SelectedSceneObjectId == objectId && SelectedSceneTransformKeyId == keyId;
    }

    internal bool SelectViewportRootKey(string id)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || !CanSelectViewportRootKey(actor) || IsPlaybackHold(id)) return false;
        int index = ActorTimeline.Keyframes.FindIndex(key => key.Id == id);
        if (index < 0) return false;
        var key = ActorTimeline.Keyframes[index];
        SyncActorWorkspaceDuration(normalizeTracks: false);
        SetPlaybackCursor(ToDirectorActorRootTime(key.Time), evaluate: true, actorPanel: true, viewportRootKey: key);
        return true;
    }

    private void RefreshViewportRootFollowCamera(TimelineActorEntity actor)
    {
        if (!IsViewingRootFrame(actor) || IsCameraPlaying || cameraDriver.IsFreeCameraEnabled ||
            !(SyncCameraWithActorPlayback || pausedPlayback?.Director == true) ||
            !manualCameraFrame.FollowActorRoot || manualCameraFrame.FollowActorBinding is not { } target ||
            !SameActorBinding(target, actor.Binding)) return;
        ApplyCameraAtTime(CameraTimelineTimeFromDirector(DirectorCurrentTime), ActorWorkspaceState.CurrentTime);
    }

    private void PreviewEditedRootPath(TimelineActorEntity actor)
    {
        float time = ActorWorkspaceState.CurrentTime;
        if (!IsViewingRootFrame(actor))
        {
            SetActorWorkspaceCurrentTime(time, evaluate: true);
            return;
        }
        var key = ActorTimeline.Keyframes.Find(frame => frame.Id == ActorState.SelectedKeyframeId);
        SetPlaybackCursor(ToDirectorActorRootTime(time), evaluate: true, actorPanel: true, exactRootTime: time,
            viewportRootKey: key, sampleViewportRoot: key == null);
    }

    internal bool TryEditViewportSceneObject(string id, Vector3 position, Quaternion rotation, bool beginEdit)
    {
        if (SelectedSceneObject is not { } entry || !CanEditViewportSceneObject(id)) return false;

        var original = SceneObjectEditorFrame(entry);
        var frame = VisibleSceneFrame(entry, original);
        var value = frame.Value;
        value.Position = position;
        value.Rotation = rotation;
        frame.Value = value;
        if (!ReadAssemblyLocal(entry, frame)) return false;
        frame.Visible = original.Visible;
        if (!frame.Normalize() ||
            (!entry.IsAssembly && sceneObjectDriver?.TryApply(id, VisibleSceneFrame(entry, frame)) != true)) return false;

        if (beginEdit) BeginSceneFrameEdit(entry, draftOnly: false);
        if (SceneKeyAtPlayhead(entry) == null && !EditingSceneInitial(entry))
        {
            var existing = entry.Keys.Find(key => AtScenePlayhead(key.Time));
            frame.Time = existing?.Time ?? DirectorCurrentTime;
            frame.Id = existing?.Id ?? NewKeyframeId();
            if (existing != null) entry.Keys.Remove(existing);
            entry.Keys.Add(frame);
            entry.Normalize();
            ResetSceneFrameEditor();
            selectedSceneTransformKeyId = frame.Id;
        }
        else UpdateSceneObjectFrame(entry, frame, beginEdit: false, applyPreview: false);
        if (entry.IsAssembly) ApplySceneEditorPreview(entry, frame);
        return true;
    }

    internal bool CanEditViewportSceneObject(string id) =>
        SelectedSceneObject is { Kind: not SceneObjectKind.ActorVfx } entry &&
        entry.Id == id && !IsDirectorPlaying && CanApplySceneEditorFrame(entry) &&
        (entry.IsAssembly || sceneObjectDriver?.Contains(id) == true);

    // Explicit repair for old root punch-in keys that were unconditionally
    // written with Cut. Keep authored positions and all other key data intact.
    internal bool ConnectRootCutKey(string keyId)
    {
        if (!CanEditViewportRoot || SelectedActorWorkspaceEntry is not { } actor) return false;
        int index = ActorTimeline.Keyframes.FindIndex(key => key.Id == keyId);
        if (index <= 0 || ActorTimeline.Keyframes[index].Interpolation != KeyframeInterpolationMode.Cut ||
            IsPlaybackHold(keyId)) return false;
        BeginViewportRootEdit(actor, [keyId]);
        var key = CloneActorFrame(ActorTimeline.Keyframes[index]);
        key.Interpolation = KeyframeInterpolationMode.Smooth;
        key.IncomingTangents = null;
        ActorTimeline.Keyframes[index] = key;
        SyncViewportRootTransforms(actor, [index]);
        PreviewEditedRootPath(actor);
        return true;
    }

    internal bool SetRootPathShape(Vector3 offset, string? keyId = null, Vector2 bend = default, bool beginEdit = true)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || IsActorRecording || IsActorWorkspaceRecording ||
            IsActorPlaying || IsActorWorkspacePlaying || IsDirectorPlaying ||
            !ActorRootKeyframe.IsFinitePosition(offset) || !float.IsFinite(bend.X) || !float.IsFinite(bend.Y)) return false;

        int index = keyId == null ? -1 : ActorTimeline.Keyframes.FindIndex(key => key.Id == keyId);
        if (keyId != null && (index <= 0 || ActorTimeline.Keyframes[index].Interpolation == KeyframeInterpolationMode.Cut ||
            IsPlaybackHold(keyId))) return false;
        if (keyId == null ? offset == ActorTimeline.AuthoredPositionOffset : bend == ActorTimeline.Keyframes[index].IncomingBend) return false;

        if (keyId == null)
        {
            if (beginEdit) BeginViewportRootEdit(actor, [], includePathOffset: true);
            ApplyViewportRootOffset(actor, offset);
        }
        else
        {
            if (beginEdit) BeginViewportRootEdit(actor, [keyId]);
            ActorTimeline.Keyframes[index].IncomingBend = bend;
            ActorTimeline.Keyframes[index].IncomingTangents = null;
            SyncViewportRootTransforms(actor, [index]);
        }
        PreviewEditedRootPath(actor);
        return true;
    }
}
