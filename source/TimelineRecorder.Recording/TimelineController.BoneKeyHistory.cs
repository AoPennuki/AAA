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
    private sealed record BoneKeyChange(int TrackIndex, ActorBoneId? BeforeBone, ActorBoneKeyframe? Before,
        ActorBoneId? AfterBone, ActorBoneKeyframe? After);
    private sealed record BoneKeyGroupChange(int Index, TimelineKeyGroup Before, TimelineKeyGroup? After);
    private sealed record BakedDraft(ActorBinding Binding, long SceneRevision, long EditRevision, ActorBoneId Focus,
        Dictionary<ActorBoneId, ManualBoneEdit> Values, Dictionary<ActorBoneId, ActorBoneId[]> Chains, FaceDraft? Face);
    private sealed record BoneKeyHistory(string RoleId, List<BoneKeyChange> Keys, BakedDraft? Draft,
        BoneKeyGroupChange[] Groups, bool Undo = true) : EditorUndoSnapshot;

    // Baking transfers manual channels to keys. A live IK target never becomes part of this history entry.
    private static BakedDraft? CaptureBakedDraft(TimelineActorEntity actor, BoneDraft? before, BoneDraft? after)
    {
        if (before == null) return null;
        var values = new Dictionary<ActorBoneId, ManualBoneEdit>();
        foreach (var (bone, edit) in before.Values)
        {
            var released = edit.Value.Without(after?.Values.GetValueOrDefault(bone).Value ?? default);
            if (!released.IsEmpty) values.Add(bone, edit with { Value = released, BasePose = edit.BasePose.ForChannels(released) });
        }
        var chains = before.Chains.Where(pair => after?.Chains.ContainsKey(pair.Key) != true).ToDictionary();
        var face = after?.Face == null ? before.Face : null;
        return values.Count != 0 || chains.Count != 0 || face != null
            ? new(before.Binding, before.SceneRevision, actor.PoseEditRevision, before.Focus, values, chains, face) : null;
    }

    private void RestoreBakedDraft(TimelineActorEntity actor, BakedDraft saved, bool undo)
    {
        if (saved.SceneRevision != ObserveBoneScene() || saved.EditRevision != actor.PoseEditRevision ||
            !SameSceneBinding(actor.Binding, saved.Binding)) return;
        var draft = boneDrafts.GetValueOrDefault(actor.Id);
        if (draft == null)
        {
            if (!undo) return;
            draft = new(saved.Focus, CloneBinding(actor.Binding), saved.SceneRevision);
        }
        foreach (var (bone, edit) in saved.Values)
        {
            bool present = draft.Values.TryGetValue(bone, out var live);
            if (present && live.Rig != edit.Rig) continue;
            if (undo)
            {
                var missing = edit.Value.Without(live.Value);
                if (!missing.IsEmpty) draft.SetValue(bone, missing, edit.Rig, merge: true, edit.BasePose);
            }
            else if (present)
            {
                // A later live gesture on the same bone may own only one component.
                var unchanged = new ActorBoneAdjustment(
                    live.Value.Position == edit.Value.Position && live.BasePose.Position == edit.BasePose.Position ? edit.Value.Position : null,
                    live.Value.Rotation == edit.Value.Rotation && live.BasePose.Rotation == edit.BasePose.Rotation ? edit.Value.Rotation : null,
                    live.Value.Scale == edit.Value.Scale && live.BasePose.Scale == edit.BasePose.Scale ? edit.Value.Scale : null);
                var remaining = live.Value.Without(unchanged);
                if (remaining.IsEmpty) draft.Values.Remove(bone);
                else draft.SetValue(bone, remaining, live.Rig, merge: false, live.BasePose);
            }
        }
        foreach (var (end, chain) in saved.Chains)
        {
            if (undo) draft.Chains.TryAdd(end, chain);
            else if (draft.Chains.TryGetValue(end, out var live) && live.SequenceEqual(chain) &&
                !chain.Any(draft.Values.ContainsKey)) draft.Chains.Remove(end);
        }
        if (saved.Face is { } face)
        {
            if (undo) draft.Face ??= face.Clone();
            else if (draft.Face?.HasSameOverrides(face) == true) draft.Face = null;
        }
        if (draft.HasContent) boneDrafts[actor.Id] = draft;
        else boneDrafts.Remove(actor.Id);
    }

    private sealed record BoneKeyRestore(ActorAnimationTimeline Timeline, ActorBoneTrack? Track, int TrackIndex,
        ActorBoneId? ToBone, ActorBoneKeyframe? Live, ActorBoneKeyframe? To);

    private static bool SameStoredChannels(ActorBoneAdjustment? left, ActorBoneAdjustment? right)
    {
        if (left == right) return true;
        if (left is not { } a || right is not { } b || a.Position != b.Position || a.Scale != b.Scale ||
            a.Rotation is not { } q || b.Rotation is not { } r) return false;
        // Loading a mirror can normalize the same rotation again, or use its equivalent negative.
        return (q - (Quaternion.Dot(q, r) < 0 ? -r : r)).LengthSquared() <= 1e-12f;
    }

    private static bool PlanBoneKeyRestore(ActorAnimationTimeline timeline, BoneKeyHistory history, List<BoneKeyRestore> plan)
    {
        foreach (var change in history.Keys)
        {
            var from = history.Undo ? change.After : change.Before;
            var to = history.Undo ? change.Before : change.After;
            var fromBone = history.Undo ? change.AfterBone : change.BeforeBone;
            var toBone = history.Undo ? change.BeforeBone : change.AfterBone;
            var bone = fromBone ?? toBone;
            var track = timeline.BoneTracks.ElementAtOrDefault(change.TrackIndex);
            if (track == null || track.RenderedCapture || track.Bone != bone)
                track = timeline.BoneTracks.FirstOrDefault(t => !t.RenderedCapture && t.Bone == bone);
            var live = from == null ? null : track?.Keyframes.Find(k => k.Id == from.Id);
            if (from != null && (live == null || from.Time != live.Time || from.Interpolation != live.Interpolation ||
                from.IsBodyPoseSnapshot != live.IsBodyPoseSnapshot ||
                !SameStoredChannels(from.Value, live.Value) || !SameStoredChannels(from.SourceRest, live.SourceRest) ||
                !SameStoredChannels(from.BasePose, live.BasePose))) return false;
            // History restores a known ID and timestamp. Adjacent distinct authored or imported keys can coexist.
            if (to != null && track != null &&
                track.Keyframes.Exists(k => k != live && (k.Id == to.Id || k.Time == to.Time))) return false;
            plan.Add(new(timeline, track, change.TrackIndex, toBone, live, to));
        }
        return true;
    }

    private bool RestoreBoneKeyHistory(BoneKeyHistory history)
    {
        var actor = ActorWorkspaceEntries.FirstOrDefault(a => a.Id == history.RoleId);
        if (actor == null) return false;
        bool selected = SelectedActorWorkspaceEntry?.Id == actor.Id;
        var plan = new List<BoneKeyRestore>();
        if (!PlanBoneKeyRestore(actor.AnimationTimeline, history, plan) ||
            selected && !ReferenceEquals(actor.AnimationTimeline.BoneTracks, ActorAnimationTimeline.BoneTracks) &&
            !PlanBoneKeyRestore(ActorAnimationTimeline, history, plan))
        {
            log.Warning("Bone key history could not match the current keys of actor {ActorId}.", actor.Id);
            return false;
        }
        var applied = new HashSet<(ActorBoneTrack, string)>();
        foreach (var step in plan)
        {
            var track = step.Track ?? step.Timeline.BoneTracks.FirstOrDefault(t => !t.RenderedCapture && t.Bone == step.ToBone);
            if (track == null)
            {
                if (step.To == null) continue;
                track = new() { Bone = step.ToBone!.Value };
                step.Timeline.BoneTracks.Insert(Math.Min(step.TrackIndex, step.Timeline.BoneTracks.Count), track);
            }
            if (applied.Add((track, (step.To ?? step.Live)!.Id)))
            {
                if (step.Live != null) track.Keyframes.Remove(step.Live);
                if (step.To is { } to)
                {
                    track.Bone = step.ToBone!.Value;
                    int next = track.Keyframes.FindIndex(k => k.Time > to.Time);
                    track.Keyframes.Insert(next < 0 ? track.Keyframes.Count : next, to);
                }
                track.InvalidateSampleIndex();
            }
            if (step.ToBone == null && track.Keyframes.Count == 0) step.Timeline.BoneTracks.Remove(track);
        }
        foreach (var change in history.Groups)
        {
            var group = history.Undo ? change.Before : change.After;
            int current = timelineKeyGroups.FindIndex(g => g.Id == change.Before.Id);
            if (current >= 0) timelineKeyGroups.RemoveAt(current);
            if (group != null) timelineKeyGroups.Insert(Math.Min(change.Index, timelineKeyGroups.Count), group.Clone());
        }
        if (history.Draft != null) RestoreBakedDraft(actor, history.Draft, history.Undo);
        if (selected) SyncActorAnimationStateDuration(clampCursor: false);
        SyncActorWorkspaceDuration(normalizeTracks: false, clampCursor: false);
        BoneDraftHistoryRevision++;
        PublishBonePreview();
        return true;
    }
}
