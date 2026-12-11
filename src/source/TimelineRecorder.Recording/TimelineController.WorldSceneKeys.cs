using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private sealed record SceneKeyHistory(string Id, SceneObjectFrame Initial, SceneObjectFrame[] Frames, SceneObjectCue[] Cues,
        Dictionary<string, List<SceneObjectFrame>>? PartTracks, long? SelectionVersion, string? SelectedFrame, string? SelectedCue);


    private sealed record RootKeyHistory(string? Role, HashSet<string> Ids, ActorRootKeyframe[] Keys, Vector3? PathOffset = null);

    private static bool IsRootTimingKey(string token)
    {
        int prefix = token.StartsWith("actor:", StringComparison.Ordinal) ? token.IndexOf(':', 6) + 1 : 0;
        return token.AsSpan(prefix).StartsWith("root:", StringComparison.Ordinal);
    }

    private RootKeyHistory ReadRootKeyHistory(string? role, HashSet<string> ids,
        IReadOnlyDictionary<string, TimelineActorEntity> actors, bool includePathOffset = false)
    {
        var timeline = RootEditTimeline(role, actors);
        var keys = ids.Count == 0 ? [] : timeline.Keyframes.Where(key => ids.Contains(key.Id)).Select(CloneActorFrame).ToArray();
        return new(role, ids, keys, includePathOffset ? timeline.AuthoredPositionOffset : null);
    }

    private bool TryPlanWorldRootHistory(RootKeyHistory[] saved, IReadOnlyDictionary<string, TimelineActorEntity> actors,
        out List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)> plans)
    {
        plans = [];
        foreach (var root in saved)
        {
            if (root.Role == null ? actors.Count != 0 : !actors.ContainsKey(root.Role)) return false;
            if (root.PathOffset is { } offset && !ActorRootKeyframe.IsFinitePosition(offset)) return false;
            if (root.Ids.Count == 0) continue;
            var timeline = RootEditTimeline(root.Role, actors);
            if (!TryPlanPoseRootKeys(timeline, root.Ids, root.Keys.Select(CloneActorFrame), out var keys) || keys == null) return false;
            plans.Add((root.Role, timeline, keys));
        }
        return true;
    }

    private void CommitWorldRootKeys(List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)> plans,
        RootKeyHistory[] history)
    {
        foreach (var (_, timeline, keys) in plans) timeline.Keyframes = keys;
        foreach (var root in history) SyncEditedRootKeys(root.Role, root.Ids);
    }

    private SceneKeyHistory CaptureSceneKeys(SceneObjectEntry entry)
    {
        bool selected = entry.Id == SelectedSceneObjectId;
        return new(entry.Id, entry.Initial.Clone(), entry.Keys.Select(frame => frame.Clone()).ToArray(), entry.Cues.Select(cue => cue.Clone()).ToArray(),
            entry.ClonePartTracks(), selected ? sceneSelectionVersion : null,
            selected ? selectedSceneTransformKeyId : null, selected ? SelectedSceneCueId : null);
    }

    private SceneObjectEntry[] RestoreSceneKeys(SceneKeyHistory[] saved)
    {
        var restored = new List<SceneObjectEntry>();
        foreach (var item in saved)
        {
            if (sceneObjects.Find(entry => entry.Id == item.Id) is not { } entry) continue;
            entry.Initial = item.Initial.Clone();
            entry.Keys = item.Frames.Select(frame => frame.Clone()).ToList();
            entry.Cues = item.Cues.Select(cue => cue.Clone()).ToList();
            entry.PartTracks = item.PartTracks?.ToDictionary(pair => pair.Key,
                pair => pair.Value.Select(frame => frame.Clone()).ToList(), StringComparer.Ordinal);
            if (entry.Id == SelectedSceneObjectId && item.SelectionVersion == sceneSelectionVersion)
            {
                selectedSceneTransformKeyId = item.SelectedFrame;
                SelectedSceneCueId = item.SelectedCue;
            }
            restored.Add(entry);
        }
        return restored.ToArray();
    }

    private static IEnumerable<string> SceneKeyTokens(SceneObjectEntry entry) => SceneObjectKeyTokens(entry);

    private static List<SceneObjectFrame> ClipboardSceneFrames(ClipboardKey item, SceneObjectEntry entry) =>
        item.ScenePartId is { } part ? GetOrCreatePartKeys(entry, part) : entry.Keys;

    private IEnumerable<string> WorldSceneKeyTokens(IEnumerable<SceneObjectEntry> scenes) =>
        WorldTimeline.Keyframes.Select(key => TimelineKeyId("world", key.Id)).Concat(scenes.SelectMany(SceneKeyTokens));

    private void BeginWorldSceneKeyEdit(HashSet<string> tokens, SceneObjectEntry[] scenes, bool includeWorld,
        CameraLaneHistory[]? cameras = null, RootKeyHistory[]? roots = null)
    {
        var groups = timelineKeyGroups.Where(group => group.Members.Any(tokens.Contains))
            .Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        PushEditorUndoSnapshot(CaptureWorldKeyHistory(groups, scenes: scenes, includeWorld: includeWorld, cameras: cameras, roots: roots), clearRedo: true);
    }

    private void DeleteWorldSceneKeys(HashSet<string> selected)
    {
        var scenes = selected.Any(IsSceneTimingKey)
            ? sceneObjects.Where(entry => SceneKeyTokens(entry).Any(selected.Contains)).ToArray() : [];
        var removed = WorldSceneKeyTokens(scenes).Where(selected.Contains).ToHashSet(StringComparer.Ordinal);
        var roots = new List<RootKeyHistory>();
        var rootPlans = new List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)>();
        if (selected.Any(IsRootTimingKey))
        {
            var actors = ActorWorkspaceEntries.ToDictionary(actor => actor.Id, StringComparer.Ordinal);
            IEnumerable<string?> roles = actors.Count == 0 ? [null] : actors.Keys;
            foreach (string? role in roles)
            {
                var tokens = role == null ? selected : TimelineKeyReference.ForActor(selected, role, role == SelectedActorWorkspaceEntry?.Id);
                var timeline = RootEditTimeline(role, actors);
                var found = timeline.Keyframes.Where(key => tokens.Contains(TimelineKeyId("root", key.Id))).ToArray();
                if (found.Length == 0) continue;
                if (found.Any(key => IsPlaybackHold(key.Id))) return;
                var ids = found.Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
                if (!TryPlanPoseRootKeys(timeline, ids, [], out var keys) || keys == null) return;
                roots.Add(ReadRootKeyHistory(role, ids, actors));
                rootPlans.Add((role, timeline, keys));
                removed.UnionWith(ids.Select(id => PoseKeyToken(role, "root", id)));
            }
        }
        if (removed.Count == 0) return;
        bool editsWorld = removed.Any(IsWorldTimingKey);
        var rootHistory = roots.ToArray();
        BeginWorldSceneKeyEdit(removed, scenes, editsWorld, roots: rootHistory);
        WorldTimeline.Keyframes.RemoveAll(key => removed.Contains(TimelineKeyId("world", key.Id)));
        foreach (var scene in scenes)
        {
            scene.Keys.RemoveAll(key => removed.Contains(SceneKeyToken(scene.Id, "scene-transform", key.Id)));
            scene.Cues.RemoveAll(cue => removed.Contains(SceneKeyToken(scene.Id, "scene-cue", cue.Id)));
            RemoveScenePartKeys(scene, removed);
        }
        PruneRemovedWorldSceneKeys(removed);
        CommitWorldRootKeys(rootPlans, rootHistory);
        RefreshWorldSceneKeys(scenes, editsWorld, roots: rootHistory);
    }

    private bool PasteWorldKeys(List<ClipboardKey> staged, List<CameraLaneEdit> cameraPlans,
        List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)> rootPlans,
        IReadOnlyDictionary<string, TimelineActorEntity> actors, bool overwrite)
    {
        var sceneIds = staged.Select(item => item.SceneObjectId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var scenes = sceneObjects.Where(entry => sceneIds.Contains(entry.Id)).ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var before = overwrite ? WorldSceneKeyTokens(scenes.Values).ToHashSet(StringComparer.Ordinal) : new(StringComparer.Ordinal);
        var cameraHistory = staged.Where(item => IsCameraKeyLane(item.Track)).GroupBy(item => item.Track)
            .Select(lane => ReadCameraKeyHistory(lane.Key, lane.Select(item => ((ITimedKeyframe)item.Data).Id)
                .ToHashSet(StringComparer.Ordinal))).ToArray();
        var rootHistory = staged.Where(item => item.Data is ActorRootKeyframe).GroupBy(item => item.ActorId)
            .Select(role => ReadRootKeyHistory(role.Key, role.Select(item => ((ActorRootKeyframe)item.Data).Id)
                .ToHashSet(StringComparer.Ordinal), actors)).ToArray();
        BeginWorldSceneKeyEdit(before, scenes.Values.ToArray(), includeWorld: true, cameras: cameraHistory, roots: rootHistory);
        if (overwrite)
            foreach (var item in staged.Where(item => item.Track != "root" && !IsCameraKeyLane(item.Track))) RemoveClipboardOverlap(item);
        foreach (var item in staged)
        {
            switch (item.Data)
            {
                case WorldKeyframe key: WorldTimeline.Keyframes.Add(key); break;
                case SceneObjectFrame key: ClipboardSceneFrames(item, scenes[item.SceneObjectId!]).Add(key); break;
                case SceneObjectCue key: scenes[item.SceneObjectId!].Cues.Add(key); break;
            }
        }
        if (overwrite)
        {
            before.ExceptWith(WorldSceneKeyTokens(scenes.Values));
            PruneRemovedWorldSceneKeys(before);
        }
        WorldTimeline.Keyframes.Sort((left, right) => left.Time.CompareTo(right.Time));
        foreach (var scene in scenes.Values) scene.Normalize();
        CommitCameraKeyEdits(cameraPlans);
        CommitWorldRootKeys(rootPlans, rootHistory);
        RefreshWorldSceneKeys(scenes.Values.ToArray(), editWorld: true, cameraPlans, rootHistory);
        TimelineKeyClipboardStatus = $"已粘贴 {staged.Count} 个关键帧。";
        return true;
    }

    private void PruneRemovedWorldSceneKeys(HashSet<string> removed)
    {
        if (removed.Count == 0) return;
        foreach (var group in timelineKeyGroups) group.Members.RemoveAll(removed.Contains);
        timelineKeyGroups.RemoveAll(group => group.Members.Count < 2);
        if (SelectedWorldKeyId is { } world && removed.Contains(TimelineKeyId("world", world))) SelectedWorldKeyId = null;
        if (SelectedSceneObjectId is not { } owner) return;
        if (selectedSceneTransformKeyId is { } frame && removed.Contains(SceneKeyToken(owner, "scene-transform", frame)))
            selectedSceneTransformKeyId = null;
        if (SelectedSceneCueId is { } cue && removed.Contains(SceneKeyToken(owner, "scene-cue", cue))) SelectedSceneCueId = null;
    }

    private void RefreshWorldSceneKeys(SceneObjectEntry[] scenes, bool editWorld,
        IEnumerable<CameraLaneEdit>? cameras = null, RootKeyHistory[]? roots = null)
    {
        if (editWorld) RefreshEditedWorldKeys();
        var cameraLanes = cameras?.Select(plan => plan.Lane) ?? [];
        if (roots is { Length: > 0 })
        {
            SyncActorStateDuration(clampCursor: false);
            SyncActorWorkspaceDuration(normalizeTracks: false, clampCursor: false);
            foreach (var root in roots) RefreshEditedRoot(root.Role, timelineWorldTime);
            PublishBonePreview();
            if (CameraTimeline.Keyframes.Any(frame => frame.FollowActorRoot)) cameraLanes = cameraLanes.Append("camera");
        }
        RefreshRetimedSceneObjects(scenes, timelineWorldTime);
        RefreshEditedCameraLanes(cameraLanes, timelineWorldTime);
    }
}
