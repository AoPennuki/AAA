#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private ActorAnimationTimeline? boneKeyCacheTimeline;
    private ActorAnimationTimeline? bonePoseSetCacheTimeline;
    private readonly Dictionary<string, (int Signature, (ActorBoneId Bone, ActorBoneKeyframe Key)[] Keys)> boneKeyCache = new();
    private readonly Dictionary<string, (int Signature, IGrouping<float, (ActorBoneId Bone, ActorBoneKeyframe Key)>[] Sets)> bonePoseSetCache = new();

    private int BoneLaneSignature(ActorAnimationTimeline timeline, string lane)
    {
        var signature = new HashCode();
        foreach (var track in timeline.BoneTracks)
        {
            if (ActorBoneLanes.For(track) != lane) continue;
            signature.Add(RuntimeHelpers.GetHashCode(track));
            signature.Add(track.MutationVersion);
            signature.Add(track.Keyframes.Count);
        }
        return signature.ToHashCode();
    }

    private (ActorBoneId Bone, ActorBoneKeyframe Key)[] ActorBoneKeys(string lane)
    {
        var timeline = controller.ActorAnimationTimeline;
        if (!ReferenceEquals(boneKeyCacheTimeline, timeline))
        {
            boneKeyCacheTimeline = timeline;
            boneKeyCache.Clear();
        }
        if (!ReferenceEquals(bonePoseSetCacheTimeline, timeline))
        {
            bonePoseSetCacheTimeline = timeline;
            bonePoseSetCache.Clear();
        }
        int signature = BoneLaneSignature(timeline, lane);
        if (boneKeyCache.TryGetValue(lane, out var cached) && cached.Signature == signature) return cached.Keys;
        var keys = timeline.BoneTracks.Where(track => ActorBoneLanes.For(track) == lane)
            .SelectMany(track => track.Keyframes.Select(key => (track.Bone, Key: key)))
            .OrderBy(item => item.Key.Time).ToArray();
        boneKeyCache[lane] = (signature, keys);
        return keys;
    }

    private void DrawActorBoneTracks(Vector2 origin, float duration, float pixelsPerSecond)
    {
        detailBoneMembers.Clear();
        if (!state.BoneWorkspace && controller.SelectedActorWorkspaceEntry is { } owner)
        {
            string prefix = ActorKeyToken(owner.Id, ActorBoneLanes.All, "");
            foreach (string token in state.SelectedTimelineKeys) Remember(token);
            foreach (var group in controller.TimelineKeyGroups)
                foreach (string token in group.Members) Remember(token);
            void Remember(string token)
            {
                if (token.StartsWith(prefix, StringComparison.Ordinal)) detailBoneMembers[token[prefix.Length..]] = token;
            }
        }
        DrawActorBoneTrack(origin, duration, pixelsPerSecond, ActorBoneLanes.Body);
        DrawActorBoneTrack(origin, duration, pixelsPerSecond, ActorBoneLanes.Face);
        DrawActorBoneTrack(origin, duration, pixelsPerSecond, ActorBoneLanes.Rendered);
    }

    private void DrawActorBoneTrack(Vector2 origin, float duration, float pixelsPerSecond, string lane)
    {
        if (controller.SelectedActorWorkspaceEntry is not { } actor) return;
        bool face = lane == ActorBoneLanes.Face;
        bool rendered = lane == ActorBoneLanes.Rendered;
        float y = state.BoneWorkspace
            ? (rendered ? 142f : face ? 102f : 62f) * VisualScale
            : trackLayout.Y(lane);
        string label = rendered ? UiText.T("渲染结果", "Rendered Take", "レンダー結果") : face
            ? UiText.T("面部骨骼", "Facial Bones", "表情ボーン")
            : UiText.T("身体骨骼", "Body Bones", "体のボーン");
        DrawTrackBase(origin, y, label, pixelsPerSecond, lane, state.BoneWorkspace ? lane : lane + "_main");
        if (state.BoneWorkspace)
        {
            var poseSets = BonePoseSets(lane);
            var (start, end) = VisibleBoneRange(poseSets.Length, index => poseSets[index].Key,
                origin, pixelsPerSecond, duration);
            for (int i = start; i < end; i++)
            {
                var set = poseSets[i];
                var tokens = set.Select(item => ActorKeyToken(actor.Id, ActorBoneLanes.All, item.Key.Id)).ToArray();
                DrawKey(tokens[0], lane, i, tokens[0], origin, y, set.Key,
                    false, duration, pixelsPerSecond,
                    () => state.SelectedBoneKey = null, tokens);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{controller.ToDirectorActorAnimationTime(set.Key):0.000}s · {tokens.Length} " +
                        UiText.T("个骨骼关键帧", "bone keys"));
            }
            return;
        }
        var frames = ActorBoneKeys(lane);
        var (first, last) = VisibleBoneRange(frames.Length, index => frames[index].Key.Time,
            origin, pixelsPerSecond, duration);
        string prefix = ActorKeyToken(actor.Id, ActorBoneLanes.All, "");
        var mouse = ImGui.GetIO().MousePos;
        float screenY = origin.Y + y;
        float halfWidth = 8f * VisualScale, halfHeight = 14f * VisualScale;
        float zero = origin.X + TrackLabelWidth;
        bool onRow = Math.Abs(mouse.Y - screenY) <= halfHeight && mouse.X >= StickyLabelX(origin) + TrackLabelWidth &&
            ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        float nearestTime = onRow ? NearestTime() : float.NaN;
        bool keyboard = ImGui.GetIO().NavVisible && !ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsMouseClicked(ImGuiMouseButton.Right);
        bool boxing = state.IsBoxSelecting && ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        for (int i = first; i < last;)
        {
            float time = frames[i].Key.Time;
            int end = i + 1;
            if (end < last && frames[end].Key.Time == time)
                end = TimeBound(i, last, time, afterEqual: true);

            bool overlapsPointer = onRow && Math.Abs(zero + controller.ToDirectorActorAnimationTime(time) * pixelsPerSecond - mouse.X) <= halfWidth;
            bool paintOnly = overlapsPointer && time != nearestTime && !keyboard;
            if (end == i + 1 || keyboard)
            {
                for (int k = i; k < end; k++) DrawMember(k, paintOnly);
            }
            else
            {
                // Equal timestamps occupy exactly one rectangle. Keep its topmost bone as the
                // mouse target, or the existing focused bone while it is being edited.
                int pick = end - 1;
                bool selected = false;
                string? focusedId = state.SelectedBoneKey is { } focused && focused.RoleId == actor.Id ? focused.KeyId : null;
                if (focusedId != null || detailBoneMembers.Count != 0)
                {
                    for (int k = i; k < end; k++)
                    {
                        string id = frames[k].Key.Id;
                        if (focusedId == id) pick = k;
                        if (detailBoneMembers.TryGetValue(id, out string? token) && state.SelectedTimelineKeys.Contains(token)) selected = true;
                    }
                }
                int before = keyHits.Count;
                DrawMember(pick, paintOnly, selected);
                if (keyHits.Count != before && (boxing || controller.TimelineKeyGroups.Count != 0))
                {
                    var hit = keyHits[^1];
                    bool all = boxing && hit.Intersects(Vector2.Min(state.BoxSelectStart, mouse), Vector2.Max(state.BoxSelectStart, mouse));
                    // In addition to grouped keys, retain one ungrouped snap guide at this time.
                    bool needGuide = controller.TimelineKeyGroups.Count != 0 && detailBoneMembers.ContainsKey(frames[pick].Key.Id);
                    for (int k = i; k < end && (all || needGuide || detailBoneMembers.Count != 0); k++)
                    {
                        if (k == pick) continue;
                        string id = frames[k].Key.Id;
                        if (detailBoneMembers.TryGetValue(id, out string? member))
                            keyHits.Add(hit with { Id = member });
                        else if (all || needGuide)
                        {
                            keyHits.Add(hit with { Id = prefix + id });
                            needGuide = false;
                        }
                    }
                }
            }
            i = end;
        }

        int TimeBound(int low, int high, float time, bool afterEqual)
        {
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                float keyTime = frames[middle].Key.Time;
                if (keyTime < time || afterEqual && keyTime == time) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        float NearestTime()
        {
            if (first == last) return float.NaN;
            float cursor = controller.ActorAnimationTimelineTimeFromDirector((mouse.X - zero) / pixelsPerSecond);
            int next = TimeBound(first, last, cursor, afterEqual: false);
            if (next == last || next > first && cursor - frames[next - 1].Key.Time <= frames[next].Key.Time - cursor) next--;
            return frames[next].Key.Time;
        }

        void DrawMember(int index, bool paintOnly, bool selected = false)
        {
            var (bone, key) = frames[index];
            string token = prefix + key.Id;
            // Keep an ongoing drag alive as the pointer crosses the neighbouring marker.
            if (paintOnly && ImGui.GetCurrentContext().ActiveId == ImGui.GetID(token)) paintOnly = false;
            DrawKey(token, lane, index, token, origin, y, key.Time, selected ||
                state.SelectedBoneKey?.KeyId == key.Id && state.SelectedBoneKey?.RoleId == actor.Id,
                duration, pixelsPerSecond, () => state.SelectedBoneKey = (actor.Id, bone, key.Id), paintOnly: paintOnly);
            if (!paintOnly && ImGui.IsItemHovered()) ImGui.SetTooltip($"{BoneNames.Get(bone.Name, state.BoneNameMode)} · {controller.ToDirectorActorAnimationTime(key.Time):0.000}s");
        }
    }

    private readonly Dictionary<string, string> detailBoneMembers = new(StringComparer.Ordinal);

    private (int Start, int End) VisibleBoneRange(int count, Func<int, float> timeAt, Vector2 origin,
        float pixelsPerSecond, float duration)
    {
        if (count == 0 || pixelsPerSecond <= 0) return (0, 0);
        float left = Math.Max(StickyLabelX(origin) + TrackLabelWidth, ImGui.GetWindowPos().X);
        float right = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X;
        float margin = 18f * VisualScale;
        float firstDirectorTime = Math.Max(0, (left - origin.X - TrackLabelWidth - margin) / pixelsPerSecond);
        float lastDirectorTime = Math.Min(duration, Math.Max(firstDirectorTime,
            (right - origin.X - TrackLabelWidth + margin) / pixelsPerSecond));
        float ProjectTime(int index)
        {
            float projected = controller.ToDirectorTrackTime(ActorBoneLanes.Rendered, timeAt(index));
            return float.IsFinite(projected) ? Math.Clamp(projected, 0, duration) : duration;
        }
        int Bound(float directorTime, bool afterEqual = false)
        {
            int low = 0, high = count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                float projected = ProjectTime(middle);
                if (projected < directorTime || afterEqual && projected == directorTime) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        int start = Bound(firstDirectorTime);
        int end = Bound(lastDirectorTime, afterEqual: true);
        return (start, Math.Max(start, end));
    }

    private IGrouping<float, (ActorBoneId Bone, ActorBoneKeyframe Key)>[] BonePoseSets(string lane)
    {
        var keys = ActorBoneKeys(lane);
        int signature = boneKeyCache[lane].Signature;
        if (bonePoseSetCache.TryGetValue(lane, out var cached) && cached.Signature == signature) return cached.Sets;
        var sets = keys.GroupBy(item => item.Key.Time).ToArray();
        bonePoseSetCache[lane] = (signature, sets);
        return sets;
    }

    private IEnumerable<string> GetActorBoneRangeTokens(string lane, int min, int max)
    {
        if (controller.SelectedActorWorkspaceEntry is not { } actor) return [];
        return state.BoneWorkspace
            ? BonePoseSets(lane).Skip(min).Take(max - min + 1).SelectMany(set => set).Select(item => ActorKeyToken(actor.Id, ActorBoneLanes.All, item.Key.Id))
            : ActorBoneKeys(lane).Skip(min).Take(max - min + 1).Select(item => ActorKeyToken(actor.Id, ActorBoneLanes.All, item.Key.Id));
    }
}
