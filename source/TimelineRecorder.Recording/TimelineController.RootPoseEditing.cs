#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Entities;
using TimelineRecorder.Entities.Capabilities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private ActorTimeline RootEditTimeline(string? role, IReadOnlyDictionary<string, TimelineActorEntity> actors) =>
        role == null || role == SelectedActorWorkspaceEntry?.Id && !IsActorWorkspaceRecording
            ? ActorTimeline : actors[role].RootTimeline;

    private static string PoseKeyToken(string? role, string lane, string id) => role == null
        ? TimelineKeyId(lane, id) : TimelineKeyReference.Actor(role, lane, id);

    private static HashSet<string> LocalKeyIds(HashSet<string> tokens, string prefix) =>
        tokens.Where(token => token.StartsWith(prefix, StringComparison.Ordinal)).Select(token => token[prefix.Length..])
            .ToHashSet(StringComparer.Ordinal);

    // Only the selected root frames change. A recorder can have appended other frames since the edit.
    private static bool TryPlanPoseRootKeys(ActorTimeline root, HashSet<string> ids, IEnumerable<ActorRootKeyframe> replacement,
        out List<ActorRootKeyframe>? keys)
    {
        return TryPlanTimedKeys(root.Keyframes, ids, replacement, out keys);
    }

    private static bool TryPlanTimedKeys<T>(IReadOnlyList<T> current, HashSet<string> ids, IEnumerable<T> replacement,
        out List<T>? keys) where T : ITimedKeyframe
    {
        keys = null;
        if (ids.Count == 0) return true;
        var keep = current.Where(key => !ids.Contains(key.Id)).ToList();
        var occupied = keep.Select(key => key.Time).ToHashSet();
        foreach (var key in replacement)
        {
            if (!float.IsFinite(key.Time) || key.Time < 0 || !occupied.Add(key.Time) || IsPlaybackHold(key.Id)) return false;
            keep.Add(key);
        }
        keep.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        keys = keep;
        return true;
    }

    // A cut on the other lane can have a different native timestamp at the same director tick.
    private static bool TryFindSingleKeyAtDisplayTime<T>(IReadOnlyList<T> keys, Func<T, float> time,
        float display, float rate, out int index)
    {
        int low = 0, high = keys.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (time(keys[mid]) / rate < display) low = mid + 1;
            else high = mid;
        }
        index = low < keys.Count && time(keys[low]) / rate == display ? low : -1;
        return index < 0 || index + 1 == keys.Count || time(keys[index + 1]) / rate != display;
    }

    private bool PlanPastedRootKeys(List<ClipboardKey> staged, IReadOnlyDictionary<string, TimelineActorEntity> actors,
        bool exactMarker, float? companionTime, bool overwrite, List<(string? Role, ActorTimeline Timeline, List<ActorRootKeyframe> Keys)> plans)
    {
        foreach (var group in staged.Where(item => item.Data is ActorRootKeyframe).GroupBy(item => item.ActorId))
        {
            var timeline = RootEditTimeline(group.Key, actors);
            if (!MatchPastedTimedKeys(group, timeline.Keyframes, ActorRootPlaybackScale, exactMarker, companionTime,
                    overwrite, out var frames) || frames == null) return false;
            plans.Add((group.Key, timeline, frames));
        }
        return true;
    }

    private static bool MatchPastedTimedKeys<T>(IEnumerable<ClipboardKey> batch, IReadOnlyList<T> current, float rate,
        bool exactMarker, float? companionTime, bool overwrite, out List<T>? frames) where T : ITimedKeyframe
    {
        frames = null;
        var existing = current.OrderBy(key => key.Time).ToArray();
        var times = existing.Select(key => key.Time).ToArray();
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        var incoming = new List<T>();
        foreach (var item in batch)
        {
            var key = (T)item.Data;
            incoming.Add(key);
            int i = -1;
            if (companionTime is { } marker && item.DirectorTime == marker &&
                !TryFindSingleKeyAtDisplayTime(times, static t => t, marker, rate, out i)) return false;
            if (i < 0) i = Array.BinarySearch(times, key.Time);
            if (i < 0 && !exactMarker)
            {
                i = ~i;
                if (i > 0 && (i == times.Length || key.Time - times[i - 1] <= times[i] - key.Time)) i--;
                if (i == times.Length || Math.Abs(times[i] - key.Time) >= ActorBoneTrack.KeyMergeTolerance) i = -1;
            }
            if (i < 0) continue;
            var old = existing[i];
            if (!overwrite || IsPlaybackHold(old.Id) || !replaced.Add(old.Id) ||
                i > 0 && times[i - 1] == old.Time || i + 1 < times.Length && times[i + 1] == old.Time) return false;
            key.Time = old.Time;
            key.Id = old.Id;
        }
        var ids = incoming.Select(key => key.Id).ToHashSet(StringComparer.Ordinal);
        return ids.Count == incoming.Count && existing.Count(key => ids.Contains(key.Id)) == replaced.Count &&
            TryPlanTimedKeys(current, ids, incoming, out frames);
    }

    private void SyncEditedRootKeys(BoneEditScope scope) => SyncEditedRootKeys(scope.Role, scope.RootKeys);

    private void SyncEditedRootKeys(string? role, HashSet<string> ids)
    {
        if (ids.Count == 0 || SelectedActorWorkspaceEntry is not { } actor || actor.Id != role) return;
        var source = ActorTimeline;
        var target = actor.RootTimeline;
        if (IsActorWorkspaceRecording) (source, target) = (target, source);
        if (ReferenceEquals(source.Keyframes, target.Keyframes)) return;
        target.Keyframes.RemoveAll(key => ids.Contains(key.Id));
        target.Keyframes.AddRange(source.Keyframes.Where(key => ids.Contains(key.Id)).Select(CloneActorFrame));
        target.Keyframes.Sort(static (a, b) => a.Time.CompareTo(b.Time));
    }

    private bool RecordsActorRoot(TimelineActorEntity actor) =>
        IsActorWorkspaceRecording && (actorWorkspaceRecordingEntityIds == null || actorWorkspaceRecordingEntityIds.Contains(actor.Id)) ||
        IsActorRecording && SameSceneBinding(ActorTimeline.Binding, actor.Binding);

    private void RefreshEditedRoot(string? role, float? evaluatedDirectorTime = null)
    {
        if (role == null)
        {
            if (ActorWorkspaceEntries.Count != 0 || IsActorRecording || IsActorWorkspaceRecording || ActorTimeline.Keyframes.Count == 0) return;
            float standaloneTime;
            if (IsActorPlaying || pausedPlayback?.Actor == true)
            {
                if (!TryGetRootPlaybackTimelines(out _, out _)) return;
                standaloneTime = actorPlaybackTime;
            }
            else if (IsDirectorPlaying || pausedPlayback?.Director == true) standaloneTime = directorActorRootPlaybackTime;
            else if (scrubbingBoneTracks) standaloneTime = evaluatedDirectorTime is { } at ? ActorRootTimelineTimeFromDirector(at) : ActorState.CurrentTime;
            else return;
            actorDriver.TryApply(ActorTimeline.Binding, TimelineMath.Sample(ActorTimeline, standaloneTime));
            return;
        }
        var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == role);
        if (actor == null || RecordsActorRoot(actor) || !IsActorTrackEnabled(actor.Id, "root") ||
            !actor.TryGetCapability<PlaybackCapability>(out var capability) || !capability.IsEnabled || !capability.IncludeRootTimeline) return;
        var root = actor.Id == SelectedActorWorkspaceEntry?.Id ? ActorTimeline : actor.RootTimeline;
        if (root.Keyframes.Count == 0) return;
        float time;
        if (IsViewingRootFrame(actor)) time = ActorWorkspaceState.CurrentTime;
        else if (actor.BoneKeyPreviewTime is { } pinned)
        {
            float raw = actor.RootKeyPreviewTime ?? ActorRootTimelineTimeFromDirector(ToDirectorActorAnimationTime(pinned));
            time = groupActorPlaybacks.ContainsKey(actor.Id) ? raw : ActorRootTime(actor, raw);
        }
        else if (groupActorPlaybacks.TryGetValue(actor.Id, out var group)) time = group.Time * ActorRootPlaybackScale;
        else if ((IsActorPlaying || pausedPlayback?.Actor == true) && RootPlaybackOwns(actor)) time = actorPlaybackTime;
        else if ((IsActorWorkspacePlaying || pausedPlayback?.Workspace == true) &&
            (actorWorkspacePlaybackEntityIds == null || actorWorkspacePlaybackEntityIds.Contains(actor.Id)))
            time = ActorRootTime(actor, actorWorkspacePlaybackTime);
        else if (IsDirectorPlaying || pausedPlayback?.Director == true)
            time = ActorRootTime(actor, directorActorRootPlaybackTime);
        else if (scrubbingBoneTracks && !HasSeparateActorTransport(actor))
            time = ActorRootTime(actor, ActorRootTimelineTimeFromDirector(evaluatedDirectorTime ?? DirectorCurrentTime));
        else return;
        actorDriver.TryApply(actor.Binding, TimelineMath.Sample(root, time));
        RefreshViewportRootFollowCamera(actor);
    }
}
