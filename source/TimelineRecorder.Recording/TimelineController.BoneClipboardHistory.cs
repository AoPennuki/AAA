#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private ActorAnimationTimeline BoneEditTimeline(string? role, IReadOnlyDictionary<string, TimelineActorEntity> actors) =>
        role == null || role == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording
            ? ActorAnimationTimeline : actors[role].AnimationTimeline;

    private bool MatchClipboardBoneKeys(List<ClipboardKey> staged, IReadOnlyDictionary<string, TimelineActorEntity> actors,
        bool exactMarker, float? companionTime, bool overwrite, HashSet<(string? Role, string Key)> replaced)
    {
        foreach (var batch in staged.Select((item, index) => (item.ActorId, Index: index, Bone: item.Data as BoneClipboardKey))
                     .Where(item => item.Bone != null).GroupBy(item => item.ActorId))
        {
            var tracks = BoneEditTimeline(batch.Key, actors).BoneTracks.ToLookup(track => (track.Bone, track.RenderedCapture));
            foreach (var item in batch)
            {
                var incoming = item.Bone!;
                // Plain insertion checks the whole Rendered Take interval in TryPlanRenderedPaste.
                // A key in an adjacent Take can be closer than the editor's replacement tolerance.
                if (incoming.RenderedCapture && !overwrite) continue;
                ActorBoneKeyframe? match = null;
                var lane = tracks[(incoming.Bone, incoming.RenderedCapture)];
                if (companionTime is { } marker && staged[item.Index].DirectorTime == marker)
                {
                    foreach (var track in lane)
                    {
                        if (!TryFindSingleKeyAtDisplayTime(track.Keyframes, static k => k.Time, marker, ActorAnimationPlaybackScale, out int i)) return false;
                        if (i < 0) continue;
                        if (match != null) return false;
                        match = track.Keyframes[i];
                    }
                }
                if (match == null)
                {
                    float distance = float.PositiveInfinity;
                    bool tied = false;
                    foreach (var track in lane)
                    {
                        int i = track.FindNearestKey(incoming.Key.Time);
                        if (i < 0) continue;
                        var candidate = track.Keyframes[i];
                        float d = MathF.Abs(candidate.Time - incoming.Key.Time);
                        if (exactMarker && d != 0 || d > distance) continue;
                        if (d == distance) { tied = true; continue; }
                        match = candidate;
                        distance = d;
                        tied = false;
                    }
                    if (tied) return false;
                }
                if (match == null) continue;
                if (!overwrite || !replaced.Add((batch.Key, match.Id))) return false;
                // Overwriting a key keeps the target's exact timestamp and membership in timeline groups.
                staged[item.Index] = staged[item.Index] with { Data = incoming with {
                    Key = incoming.Key with { Id = match.Id, Time = match.Time },
                    TimeBeforeSnap = incoming.Key.Time
                } };
            }
        }
        return true;
    }

    private sealed record BoneEditScope(string? Role, HashSet<(ActorBoneId Bone, bool Rendered, string Take)> Tracks,
        HashSet<string> Keys, HashSet<string> Takes)
    {
        public HashSet<string> RootKeys { get; init; } = new(StringComparer.Ordinal);
    }
    private sealed record BoneHistoryTrack(int Index, ActorBoneId Bone, bool Rendered, string Take, ActorBoneKeyframe[] Keys);
    private sealed record BoneHistoryRole(BoneEditScope Scope, List<BoneHistoryTrack> Tracks, (int Index, ActorBoneTakeRange Range)[] Ranges,
        ActorRootKeyframe[] Roots);
    private sealed record BoneTrackHistory(BoneHistoryRole[] Roles, HashSet<string> GroupIds,
        (int Index, TimelineKeyGroup Group)[] Groups) : EditorUndoSnapshot
    {
        public CameraLaneHistory[] CameraKeys { get; init; } = [];
    }

    private BoneTrackHistory CaptureBonePaste(List<ClipboardKey> staged, IReadOnlyDictionary<string, TimelineActorEntity> actors,
        HashSet<(string? Role, string Key)> replaced, string? replaceTrack)
    {
        var scopes = new List<BoneEditScope>();
        var removedTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in staged.Where(item => item.Data is ActorRootKeyframe or BoneClipboardKey).GroupBy(item => item.ActorId))
        {
            var timeline = BoneEditTimeline(batch.Key, actors);
            var scope = new BoneEditScope(batch.Key, [], [], new(StringComparer.Ordinal));
            scopes.Add(scope);
            var lanes = new HashSet<(ActorBoneId, bool)>();
            foreach (var item in batch)
            {
                if (item.Data is ActorRootKeyframe root)
                {
                    scope.RootKeys.Add(root.Id);
                    continue;
                }
                var bone = (BoneClipboardKey)item.Data;
                lanes.Add((bone.Bone, bone.RenderedCapture));
                scope.Tracks.Add((bone.Bone, bone.RenderedCapture, bone.RenderedTakeId));
                scope.Keys.Add(bone.Key.Id);
                if (!string.IsNullOrEmpty(bone.RenderedTakeId)) scope.Takes.Add(bone.RenderedTakeId);
            }
            if (replaceTrack is ActorBoneLanes.All or ActorBoneLanes.Rendered)
                scope.Takes.UnionWith(timeline.RenderedBoneTakes.Select(range => range.Id));
            foreach (var track in timeline.BoneTracks)
            {
                bool replaceLane = replaceTrack == ActorBoneLanes.All || replaceTrack == ActorBoneLanes.For(track);
                if (replaceLane) scope.Tracks.Add((track.Bone, track.RenderedCapture, track.RenderedTakeId));
                else if (replaced.Count == 0 || !lanes.Contains((track.Bone, track.RenderedCapture))) continue;
                foreach (var key in track.Keyframes)
                {
                    if (!replaceLane && !replaced.Contains((batch.Key, key.Id))) continue;
                    scope.Tracks.Add((track.Bone, track.RenderedCapture, track.RenderedTakeId));
                    scope.Keys.Add(key.Id);
                    if (track.RenderedCapture && track.RenderedTakeId.Length != 0) scope.Takes.Add(track.RenderedTakeId);
                    if (replaceLane) removedTokens.Add(batch.Key == null ? TimelineKeyId(ActorBoneLanes.All, key.Id)
                        : TimelineKeyReference.Actor(batch.Key, ActorBoneLanes.All, key.Id));
                }
            }
        }
        var groups = timelineKeyGroups.Where(group => group.Members.Any(removedTokens.Contains)).Select(group => group.Id)
            .ToHashSet(StringComparer.Ordinal);
        var cameraKeys = staged.Where(item => IsCameraKeyLane(item.Track)).GroupBy(item => item.Track)
            .Select(batch => ReadCameraKeyHistory(batch.Key, batch.Select(item => ((ITimedKeyframe)item.Data).Id).ToHashSet(StringComparer.Ordinal)))
            .ToArray();
        return ReadBoneTrackHistory(scopes, groups, actors) with { CameraKeys = cameraKeys };
    }

    private BoneTrackHistory ReadBoneTrackHistory(IEnumerable<BoneEditScope> scopes, HashSet<string> groupIds,
        IReadOnlyDictionary<string, TimelineActorEntity> actors)
    {
        var roles = new List<BoneHistoryRole>();
        foreach (var scope in scopes)
        {
            var timeline = BoneEditTimeline(scope.Role, actors);
            var tracks = new List<BoneHistoryTrack>();
            for (int i = 0; i < timeline.BoneTracks.Count; i++)
            {
                var t = timeline.BoneTracks[i];
                if (!scope.Tracks.Contains((t.Bone, t.RenderedCapture, t.RenderedTakeId))) continue;
                var keys = t.Keyframes.Where(key => scope.Keys.Contains(key.Id)).ToArray();
                if (keys.Length > 0 || t.Keyframes.Count == 0) tracks.Add(new(i, t.Bone, t.RenderedCapture, t.RenderedTakeId, keys));
            }
            var ranges = timeline.RenderedBoneTakes.Select((range, i) => (i, range)).Where(x => scope.Takes.Contains(x.range.Id)).ToArray();
            var roots = scope.RootKeys.Count == 0 ? Array.Empty<ActorRootKeyframe>() : RootEditTimeline(scope.Role, actors)
                .Keyframes.Where(key => scope.RootKeys.Contains(key.Id)).Select(CloneActorFrame).ToArray();
            roles.Add(new(scope, tracks, ranges, roots));
        }
        var groups = timelineKeyGroups.Select((group, i) => (i, group)).Where(x => groupIds.Contains(x.group.Id))
            .Select(x => (x.i, x.group.Clone())).ToArray();
        return new(roles.ToArray(), groupIds, groups);
    }

    private static void ReplacePasteRanges(List<ActorBoneTakeRange> ranges, HashSet<string> ids,
        IEnumerable<(int Index, ActorBoneTakeRange Range)> saved)
    {
        ranges.RemoveAll(range => ids.Contains(range.Id));
        foreach (var (index, range) in saved) ranges.Insert(Math.Min(index, ranges.Count), range);
    }

    private void SyncEditedBoneTracks(BoneEditScope scope)
    {
        if (SelectedActorWorkspaceEntry is not { } actor || actor.Id != scope.Role) return;
        SyncEditedRootKeys(scope);
        if (scope.Tracks.Count == 0 && scope.Takes.Count == 0) return;
        var source = ActorAnimationTimeline;
        var target = actor.AnimationTimeline;
        if (IsActorWorkspaceRecording) (source, target) = (target, source);
        if (!ReferenceEquals(source.BoneTracks, target.BoneTracks))
        {
            target.BoneTracks.RemoveAll(t => scope.Tracks.Contains((t.Bone, t.RenderedCapture, t.RenderedTakeId)));
            for (int i = 0; i < source.BoneTracks.Count; i++)
            {
                var track = source.BoneTracks[i];
                if (scope.Tracks.Contains((track.Bone, track.RenderedCapture, track.RenderedTakeId)))
                    target.BoneTracks.Insert(Math.Min(i, target.BoneTracks.Count), track.Clone());
            }
        }
        if (!ReferenceEquals(source.RenderedBoneTakes, target.RenderedBoneTakes))
            ReplacePasteRanges(target.RenderedBoneTakes, scope.Takes,
                source.RenderedBoneTakes.Select((range, i) => (i, range)).Where(x => scope.Takes.Contains(x.range.Id)));
    }

    private bool CanRestoreBoneGroups(BoneTrackHistory saved, IReadOnlyDictionary<string, TimelineActorEntity> actors)
    {
        if (saved.Groups.Length == 0 && timelineKeyGroups.Count == 0) return true;
        var claimed = saved.Groups.SelectMany(entry => entry.Group.Members).ToHashSet(StringComparer.Ordinal);
        var needsKey = new HashSet<string>(claimed, StringComparer.Ordinal);
        foreach (var role in saved.Roles)
        {
            if (!CheckGroupKeys(role.Scope.Role, "bones", role.Scope.Keys, role.Tracks.SelectMany(t => t.Keys).Select(k => k.Id)) ||
                !CheckGroupKeys(role.Scope.Role, "root", role.Scope.RootKeys, role.Roots.Select(k => k.Id))) return false;
        }
        foreach (var camera in saved.CameraKeys)
            if (!CheckGroupKeys(null, camera.Lane, camera.Ids, camera.Keys.Select(key => key.Id))) return false;
        if (timelineKeyGroups.Any(g => !saved.GroupIds.Contains(g.Id) && g.Members.Any(claimed.Contains))) return false;
        if (needsKey.Count == 0) return true;
        if (IsPoseKeySelection(needsKey)) return BoneGroupMembersExist(needsKey, actors);
        var available = TimelineKeyTimeIndex();
        return needsKey.All(available.ContainsKey);

        bool CheckGroupKeys(string? role, string lane, HashSet<string> ids, IEnumerable<string> returningIds)
        {
            if (ids.Count == 0) return true;
            var returning = returningIds.ToHashSet(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                string token = PoseKeyToken(role, lane, id);
                if (returning.Contains(id)) needsKey.Remove(token);
                else
                {
                    if (needsKey.Contains(token)) return false;
                    claimed.Add(token);
                }
            }
            return true;
        }
    }

    private bool SwapBoneTrackHistory(BoneTrackHistory saved, out BoneTrackHistory counterpart)
    {
        counterpart = saved;
        var actors = ActorWorkspaceEntries.ToDictionary(actor => actor.Id, StringComparer.Ordinal);
        if (saved.Roles.Any(role => role.Scope.Role == null ? actors.Count != 0 : !actors.ContainsKey(role.Scope.Role))) return false;
        if (!CanRestoreBoneGroups(saved, actors)) return false;
        var plans = new List<(ActorAnimationTimeline Timeline, List<ActorBoneTrack> Tracks, List<ActorBoneTakeRange> Ranges)>();
        var rootPlans = new List<(ActorTimeline Timeline, List<ActorRootKeyframe> Keys)>();
        foreach (var role in saved.Roles)
        {
            var scope = role.Scope;
            if (scope.RootKeys.Count > 0)
            {
                var root = RootEditTimeline(scope.Role, actors);
                if (!TryPlanPoseRootKeys(root, scope.RootKeys, role.Roots.Select(CloneActorFrame), out var keys)) return false;
                rootPlans.Add((root, keys!));
            }
            if (scope.Tracks.Count == 0 && scope.Takes.Count == 0) continue;
            var timeline = BoneEditTimeline(scope.Role, actors);
            var tracks = new List<ActorBoneTrack>(timeline.BoneTracks.Count);
            foreach (var track in timeline.BoneTracks)
            {
                if (!scope.Tracks.Contains((track.Bone, track.RenderedCapture, track.RenderedTakeId))) { tracks.Add(track); continue; }
                var retained = track.Clone();
                retained.Keyframes.RemoveAll(k => scope.Keys.Contains(k.Id));
                if (retained.Keyframes.Count > 0) tracks.Add(retained);
            }
            foreach (var part in role.Tracks)
            {
                var track = tracks.Find(t => t.Bone == part.Bone && t.RenderedCapture == part.Rendered && t.RenderedTakeId == part.Take);
                if (track == null)
                {
                    track = new() { Bone = part.Bone, RenderedCapture = part.Rendered, RenderedTakeId = part.Take };
                    tracks.Insert(Math.Min(part.Index, tracks.Count), track);
                }
                var times = track.Keyframes.Select(k => k.Time).ToHashSet();
                if (part.Keys.Any(k => !times.Add(k.Time))) return false;
                track.Keyframes.AddRange(part.Keys);
                track.Keyframes.Sort(static (a, b) => a.Time.CompareTo(b.Time));
                track.InvalidateSampleIndex();
            }
            var ranges = new List<ActorBoneTakeRange>(timeline.RenderedBoneTakes);
            ReplacePasteRanges(ranges, scope.Takes, role.Ranges);
            if (scope.Tracks.Any(track => track.Rendered))
            {
                var byId = ranges.ToDictionary(range => range.Id, StringComparer.Ordinal);
                var spans = new List<RenderedSpan>();
                foreach (var track in tracks.Where(t => t.RenderedCapture && t.Keyframes.Count != 0))
                {
                    float first = track.Keyframes[0].Time, last = track.Keyframes[^1].Time;
                    if (track.RenderedTakeId.Length == 0)
                        spans.Add(new(track.Bone, new("", first, last), scope.Tracks.Contains((track.Bone, true, ""))));
                    else
                    {
                        if (!byId.TryGetValue(track.RenderedTakeId, out var range)) return false;
                        spans.Add(new(track.Bone, range, scope.Takes.Contains(range.Id)));
                    }
                }
                if (HasRenderedTakeConflict(spans)) return false;
            }
            plans.Add((timeline, tracks, ranges));
        }
        if (!TryPlanCameraKeyHistory(saved.CameraKeys, out var cameraPlans)) return false;
        counterpart = ReadBoneTrackHistory(saved.Roles.Select(role => role.Scope), saved.GroupIds, actors) with
        {
            CameraKeys = saved.CameraKeys.Select(camera => ReadCameraKeyHistory(camera.Lane, camera.Ids)).ToArray(),
        };
        CommitCameraKeyEdits(cameraPlans);
        foreach (var (timeline, tracks, ranges) in plans) { timeline.BoneTracks = tracks; timeline.RenderedBoneTakes = ranges; }
        foreach (var (timeline, keys) in rootPlans) timeline.Keyframes = keys;
        foreach (var role in saved.Roles) SyncEditedBoneTracks(role.Scope);
        timelineKeyGroups.RemoveAll(group => saved.GroupIds.Contains(group.Id));
        foreach (var (index, group) in saved.Groups) timelineKeyGroups.Insert(Math.Min(index, timelineKeyGroups.Count), group.Clone());
        if (plans.Count > 0 || rootPlans.Count > 0)
            RefreshAfterBoneTrackEdit(editedRoots: saved.Roles.Where(role => role.Scope.RootKeys.Count > 0).Select(role => role.Scope.Role));
        RefreshEditedCameraKeys(cameraPlans);
        return true;
    }

    private void RefreshAfterBoneTrackEdit(string? followBoneKey = null, IEnumerable<string?>? editedRoots = null, float? companionTime = null)
    {
        var roots = editedRoots?.ToArray() ?? Array.Empty<string?>();
        if (roots.Length > 0) SyncActorStateDuration(clampCursor: false);
        SyncActorAnimationStateDuration(clampCursor: false);
        SyncActorWorkspaceDuration(normalizeTracks: false, clampCursor: false);
        BoneDraftHistoryRevision++;
        string? selected = SelectedActorWorkspaceEntry?.Id;
        foreach (string? role in roots)
            if (followBoneKey == null || role != selected) RefreshEditedRoot(role);
        if (followBoneKey != null)
        {
            if (FollowMovedBoneKey(followBoneKey, companionTime)) return;
            if (roots.Contains(selected)) RefreshEditedRoot(selected);
        }
        // Refresh the actors that already have a preview, draft or playback owner.
        PublishBonePreview();
    }
}
