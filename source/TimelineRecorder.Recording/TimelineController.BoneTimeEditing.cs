#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal static bool IsPoseKeySelection(IEnumerable<string> keys) => IsPoseKeySelection(keys, out _);

    internal static bool IsPoseKeySelection(IEnumerable<string> keys, out bool hasRoots)
    {
        hasRoots = false;
        bool hasBones = false;
        foreach (string token in keys)
        {
            int prefix = token.StartsWith("actor:", StringComparison.Ordinal) ? token.IndexOf(':', 6) + 1 : 0;
            var local = token.AsSpan(prefix);
            if (local.StartsWith("bones:", StringComparison.Ordinal)) hasBones = true;
            else if (local.StartsWith("root:", StringComparison.Ordinal)) hasRoots = true;
            else return false;
        }
        return hasBones;
    }

    private IEnumerable<(string? Role, ActorAnimationTimeline Timeline, HashSet<string> Tokens)> SelectedBoneTimelines(
        HashSet<string> tokens, IReadOnlyDictionary<string, TimelineActorEntity> actors)
    {
        if (actors.Count == 0)
        {
            yield return (null, ActorAnimationTimeline, tokens);
            yield break;
        }
        foreach (string role in actors.Keys)
        {
            var local = TimelineKeyReference.ForActor(tokens, role, false);
            if (local.Count > 0) yield return (role, BoneEditTimeline(role, actors), local);
        }
    }

    private bool BoneGroupMembersExist(HashSet<string> members, IReadOnlyDictionary<string, TimelineActorEntity> actors)
    {
        int resolved = 0;
        foreach (var (role, timeline, local) in SelectedBoneTimelines(members, actors))
        {
            var roots = LocalKeyIds(local, "root:");
            if (roots.Count != 0)
            {
                var rootIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in RootEditTimeline(role, actors).Keyframes)
                    if (roots.Contains(key.Id) && (IsPlaybackHold(key.Id) || !rootIds.Add(key.Id))) return false;
                resolved += rootIds.Count;
            }
            var ids = LocalKeyIds(local, "bones:");
            if (ids.Count == 0) continue;
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in timeline.BoneTracks)
                foreach (var key in track.Keyframes)
                    if (ids.Contains(key.Id) && !found.Add(key.Id)) return false;
            resolved += found.Count;
        }
        return resolved == members.Count;
    }

    // A selected fragment owns its keys. Only an entire named Take also owns its authored hold boundaries.
    private static IEnumerable<ActorBoneTakeRange> WholeSelectedTakeRanges(ActorAnimationTimeline timeline, HashSet<string> ids)
    {
        if (ids.Count == 0 || timeline.RenderedBoneTakes.Count == 0) yield break;
        var complete = new HashSet<string>(StringComparer.Ordinal);
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in timeline.BoneTracks)
        {
            string id = track.RenderedTakeId;
            if (!track.RenderedCapture || string.IsNullOrEmpty(id) || track.Keyframes.Count == 0 || incomplete.Contains(id)) continue;
            if (track.Keyframes.All(k => ids.Contains(k.Id))) complete.Add(id);
            else { incomplete.Add(id); complete.Remove(id); }
        }
        foreach (var range in timeline.RenderedBoneTakes)
            if (complete.Contains(range.Id)) yield return range;
    }

    private float EarliestBoneMoveTime(ActorAnimationTimeline timeline, HashSet<string> ids)
    {
        float earliest = float.PositiveInfinity;
        if (ids.Count == 0) return earliest;
        foreach (var track in timeline.BoneTracks)
            foreach (var key in track.Keyframes)
                if (ids.Contains(key.Id)) earliest = Math.Min(earliest, ToDirectorActorAnimationTime(key.Time));
        foreach (var range in WholeSelectedTakeRanges(timeline, ids))
            earliest = Math.Min(earliest, ToDirectorActorAnimationTime(range.StartTime));
        return earliest;
    }

    private float MinimumBoneKeyTime(HashSet<string> selection)
    {
        var tokens = selection.Select(GroupMemberToken).ToHashSet(StringComparer.Ordinal);
        var actors = ActorWorkspaceEntries.ToDictionary(a => a.Id, StringComparer.Ordinal);
        float earliest = float.PositiveInfinity;
        foreach (var (role, timeline, local) in SelectedBoneTimelines(tokens, actors))
        {
            var roots = LocalKeyIds(local, "root:");
            if (roots.Count != 0)
                foreach (var key in RootEditTimeline(role, actors).Keyframes)
                    if (roots.Contains(key.Id)) earliest = Math.Min(earliest, ToDirectorActorRootTime(key.Time));
            earliest = Math.Min(earliest, EarliestBoneMoveTime(timeline, LocalKeyIds(local, "bones:")));
        }
        return float.IsFinite(earliest) ? earliest : 0;
    }

    private sealed record BoneTimeEdit(ActorAnimationTimeline Timeline, BoneEditScope Scope,
        List<(ActorBoneTrack Track, List<ActorBoneKeyframe> Keys)> Changes, Dictionary<string, ActorBoneTakeRange> Ranges,
        ActorTimeline Root, List<ActorRootKeyframe>? RootFrames);

    // Resolve the whole selection against its owning actors before changing any key, range or history.
    private bool EditBoneKeyTimes(IEnumerable<string> selection, Func<float, float, float>? mapTime, bool recordUndo, string? followBoneKey = null, float? companionTime = null,
        PoseMarkerDrag? drag = null, bool includeCameraKeys = false)
    {
        var tokens = selection.Select(GroupMemberToken).ToHashSet(StringComparer.Ordinal);
        var actors = ActorWorkspaceEntries.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var edits = new List<BoneTimeEdit>();
        bool changed = false;
        var cameras = new List<CameraLaneEdit>();
        var cameraHistory = new List<CameraLaneHistory>();
        if (includeCameraKeys && (mapTime == null || !TryPlanCameraGroupTimes(tokens, mapTime, found, cameras,
                recordUndo ? cameraHistory : null, out changed))) return false;
        foreach (var (role, timeline, localTokens) in SelectedBoneTimelines(tokens, actors))
        {
            var ids = LocalKeyIds(localTokens, "bones:");
            var scope = new BoneEditScope(role, [], ids, new(StringComparer.Ordinal)) { RootKeys = LocalKeyIds(localTokens, "root:") };
            if (ids.Count == 0 && scope.RootKeys.Count == 0) continue;
            float Move(float time, float rate, string lane, string id) =>
                mapTime!(drag?.OriginalTime(role, lane, id, time) ?? time, rate);
            var root = RootEditTimeline(role, actors);
            var replacement = new List<ActorRootKeyframe>();
            if (scope.RootKeys.Count > 0)
                foreach (var key in root.Keyframes)
                {
                    if (!scope.RootKeys.Contains(key.Id)) continue;
                    if (IsPlaybackHold(key.Id) || !found.Add(PoseKeyToken(role, "root", key.Id))) return false;
                    if (mapTime == null) { changed = true; continue; }
                    var frame = CloneActorFrame(key);
                    frame.Time = Move(key.Time, ActorRootPlaybackScale, "root", key.Id);
                    changed |= frame.Time != key.Time;
                    replacement.Add(frame);
                }
            if (!TryPlanPoseRootKeys(root, scope.RootKeys, replacement, out var rootKeys)) return false;
            var changes = new List<(ActorBoneTrack, List<ActorBoneKeyframe>)>();
            foreach (var track in timeline.BoneTracks)
            {
                if (ids.Count == 0) break;
                if (!track.Keyframes.Exists(key => ids.Contains(key.Id))) continue;
                scope.Tracks.Add((track.Bone, track.RenderedCapture, track.RenderedTakeId));
                if (track.RenderedCapture && track.RenderedTakeId.Length != 0) scope.Takes.Add(track.RenderedTakeId);
                var keys = new List<ActorBoneKeyframe>(track.Keyframes.Count);
                foreach (var key in track.Keyframes)
                {
                    if (!ids.Contains(key.Id)) { keys.Add(key); continue; }
                    string token = PoseKeyToken(role, "bones", key.Id);
                    if (!found.Add(token)) return false;
                    if (mapTime == null) { changed = true; continue; }
                    float next = Move(key.Time, ActorAnimationPlaybackScale, "bones", key.Id);
                    if (!float.IsFinite(next) || next < 0) return false;
                    changed |= next != key.Time;
                    keys.Add(key with { Time = next });
                }
                if (mapTime != null)
                {
                    keys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
                    for (int i = 1; i < keys.Count; i++)
                        if (keys[i].Time == keys[i - 1].Time) return false;
                }
                changes.Add((track, keys));
            }
            var ranges = new Dictionary<string, ActorBoneTakeRange>(StringComparer.Ordinal);
            if (mapTime != null && scope.Tracks.Any(t => t.Rendered) &&
                !TryRetimeRenderedTakes(timeline, localTokens,
                    key => Move(key.Time, ActorAnimationPlaybackScale, "bones", key.Id),
                    (range, end) => Move(end ? range.EndTime : range.StartTime, ActorAnimationPlaybackScale,
                        end ? "take-end" : "take-start", range.Id), out ranges)) return false;
            edits.Add(new(timeline, scope, changes, ranges, root, rootKeys));
        }
        if (!changed || !tokens.SetEquals(found)) return false;

        var groups = mapTime == null ? timelineKeyGroups.Where(g => g.Members.Any(tokens.Contains))
            .Select(g => g.Id).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        if (recordUndo) PushEditorUndoSnapshot(ReadBoneTrackHistory(edits.Select(e => e.Scope), groups, actors) with
        {
            CameraKeys = cameraHistory.ToArray(),
        }, clearRedo: true);
        CommitCameraKeyEdits(cameras);
        foreach (var edit in edits)
        {
            foreach (var (track, keys) in edit.Changes)
            {
                if (keys.Count == 0) edit.Timeline.BoneTracks.Remove(track);
                else
                {
                    track.Keyframes = keys;
                    track.InvalidateSampleIndex();
                }
            }
            ApplyRenderedTakeRanges(edit.Timeline, edit.Ranges);
            if (mapTime == null && edit.Scope.Takes.Count != 0)
            {
                var active = edit.Timeline.BoneTracks.Where(t => t.RenderedCapture).Select(t => t.RenderedTakeId).ToHashSet(StringComparer.Ordinal);
                edit.Timeline.RenderedBoneTakes.RemoveAll(range => edit.Scope.Takes.Contains(range.Id) && !active.Contains(range.Id));
            }
            if (edit.RootFrames != null) edit.Root.Keyframes = edit.RootFrames;
            SyncEditedBoneTracks(edit.Scope);
        }
        if (groups.Count != 0)
        {
            foreach (var group in timelineKeyGroups.Where(g => groups.Contains(g.Id))) group.Members.RemoveAll(tokens.Contains);
            timelineKeyGroups.RemoveAll(g => groups.Contains(g.Id) && g.Members.Count < 2);
        }
        if (edits.Count != 0) RefreshAfterBoneTrackEdit(followBoneKey, edits.Where(e => e.RootFrames != null).Select(e => e.Scope.Role), companionTime);
        RefreshEditedCameraKeys(cameras);
        return true;
    }

    // Drag distances are absolute from mouse-down. Never integrate rounded timestamps from successive UI frames.
    internal sealed class PoseMarkerDrag(float? companionStart, float companionRate)
    {
        private readonly Dictionary<(string? Role, string Lane, string Id), float> origins = new();

        internal float OriginalTime(string? role, string lane, string id, float time)
        {
            var key = (role, lane, id);
            if (origins.TryGetValue(key, out float original)) return original;
            origins.Add(key, time);
            return time;
        }

        internal bool Move(TimelineController controller, IEnumerable<string> keys, string marker, float distance, bool recordUndo)
        {
            float Shift(float origin, float rate) => Math.Max(0, (float)(origin + (double)distance * rate));
            float? companion = companionStart is { } start ? Shift(start, companionRate) : null;
            return controller.EditBoneKeyTimes(keys, Shift, recordUndo, marker, companion, this);
        }
    }

    internal PoseMarkerDrag BeginPoseMarkerDrag(IEnumerable<string> keys, string marker, float displayTime)
    {
        var (time, rate) = PoseMarkerCompanion(keys, marker, displayTime);
        return new(time, rate);
    }

    internal bool PreviewPoseMarker(IEnumerable<string> keys, string marker, float displayTime) =>
        FollowMovedBoneKey(marker, PoseMarkerCompanion(keys, marker, displayTime).Time);

    private (float? Time, float Rate) PoseMarkerCompanion(IEnumerable<string> keys, string marker, float displayTime)
    {
        var actor = SelectedActorWorkspaceEntry;
        var local = TimelineKeyReference.ForActor([marker], actor?.Id ?? "", true);
        bool rootMarker = local.Any(token => token.StartsWith("root:", StringComparison.Ordinal));
        float rate = rootMarker ? ActorAnimationPlaybackScale : ActorRootPlaybackScale;
        if (actor == null) return new(null, rate);
        var ids = LocalKeyIds(TimelineKeyReference.ForActor(keys, actor.Id, true), rootMarker ? "bones:" : "root:");
        if (ids.Count == 0) return new(null, rate);
        var times = rootMarker
            ? ActorAnimationTimeline.BoneTracks.SelectMany(t => t.Keyframes).Where(k => ids.Contains(k.Id)).Select(k => k.Time)
            : ActorTimeline.Keyframes.Where(k => ids.Contains(k.Id)).Select(k => k.Time);
        // If two actual cuts collapse onto the same ruler coordinate, only the grabbed lane is unambiguous.
        var matched = times.Where(t => t / rate == displayTime).Distinct().Take(2).ToArray();
        return new(matched.Length == 1 ? matched[0] : null, rate);
    }

    private bool FollowMovedBoneKey(string token, float? companionTime)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || IsActorRecording || IsActorWorkspaceRecording) return false;
        var ids = TimelineKeyReference.ForActor([token], actor.Id, true);
        if (ids.Count != 1) return false;
        var local = ids.First();
        if (local.StartsWith("root:", StringComparison.Ordinal))
        {
            string rootId = local["root:".Length..];
            var root = ActorTimeline.Keyframes.Find(key => key.Id == rootId);
            if (root == null) return false;
            float displayTime = ToDirectorActorRootTime(root.Time);
            SeekActorPoseKey(companionTime ?? ActorAnimationTimelineTimeFromDirector(displayTime), displayTime, followEdit: true, exactRootTime: root.Time);
            return true;
        }
        if (!local.StartsWith("bones:", StringComparison.Ordinal)) return false;
        string id = local["bones:".Length..];
        foreach (var track in ActorAnimationTimeline.BoneTracks)
        {
            if (track.Keyframes.Find(key => key.Id == id) is not { } key) continue;
            SeekActorPoseKey(key.Time, ToDirectorActorAnimationTime(key.Time), followEdit: true, exactRootTime: companionTime);
            return true;
        }
        return false;
    }
}
