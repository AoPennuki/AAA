#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private const float TrackSummaryTop = 42f;
    private float TrackSummaryRowHeight => 20f * VisualScale;
    private int TrackSummaryCount
    {
        get
        {
            bool hasActor = controller.SelectedActorWorkspaceEntry != null;
            if (state.BoneWorkspace) return hasActor ? 4 : 2;
            if (SceneGroupTrackScope) return hasActor ? 4 : 1;
            if (ShowActorOverview) return 0;
            if (cameraTrackScope) return hasActor ? 3 : 1;
            return Plugin.BoneEditingVisible ? 3 : 2;
        }
    }
    private bool trackSummariesCollapsed;
    private float TrackSummaryHeight => trackSummariesCollapsed ? 0 : TrackSummaryCount * TrackSummaryRowHeight;
    private string? clickedTrackSummary;
    private string? summaryDestination;
    private (string Token, string Track, string Id)? summaryKeyContext;

    private bool IsOverTrackSummary(Vector2 origin, float mouseY)
    {
        float top = origin.Y + ReferenceAudioRowHeight + TrackSummaryTop * VisualScale;
        return mouseY >= top && mouseY < top + TrackSummaryHeight;
    }

    private void DrawTrackSummaries(Vector2 origin, float duration, float pixelsPerSecond)
    {
        if (TrackSummaryHeight == 0)
        {
            summaryKeyContext = null;
            return;
        }
        float top = origin.Y + TrackSummaryTop * VisualScale;
        var actor = controller.SelectedActorWorkspaceEntry;
        if (!cameraTrackScope || state.BoneWorkspace || SceneGroupTrackScope)
        {
            DrawTrackSummary("camera", UiText.T("相机缩略轨", "Camera Overview", "カメラの概要"),
                new(.25f, .68f, 1f, 1f), origin.X, top, duration, pixelsPerSecond,
                controller.CameraTimeline.Keyframes, static key => (key.Id, key.Time));
            top += TrackSummaryRowHeight;
        }

        if (actor != null && (state.BoneWorkspace || SceneGroupTrackScope || cameraTrackScope))
        {
            DrawActorSummaries(actor, origin.X, top, duration, pixelsPerSecond);
            top += TrackSummaryRowHeight * 2;
        }

        if (!SceneGroupTrackScope || state.BoneWorkspace)
        {
            DrawSceneObjectSummary(origin.X, top, duration, pixelsPerSecond);
            top += TrackSummaryRowHeight;
        }
        if (!state.BoneWorkspace && actor != null && (SceneGroupTrackScope || !cameraTrackScope) && Plugin.BoneEditingVisible)
            DrawPoseSummary(origin.X, top, duration, pixelsPerSecond);

        if (summaryKeyContext is { } key && ImGui.BeginPopup("track_summary_key_context"))
        {
            // Resolve the original stored timestamp on its own lane while the menu is open.
            // The actor and its key may change between the right-click and the menu action.
            float? time = null;
            if (key.Track == "camera")
                time = controller.CameraTimeline.Keyframes.Find(k => k.Id == key.Id)?.Time;
            else if (actor != null && key.Token == ActorKeyToken(actor.Id, "root", key.Id))
            {
                var root = controller.IsActorWorkspaceRecording ? actor.RootTimeline : controller.ActorTimeline;
                time = root.Keyframes.Find(k => k.Id == key.Id)?.Time;
            }
            if (time is { } stored)
                DrawKeyContextItems(key.Token, key.Track, controller.ToDirectorTrackTime(key.Track, stored), keyTime: stored);
            else
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
        else summaryKeyContext = null;
    }

    private void DrawActorSummaries(TimelineRecorder.Entities.TimelineActorEntity actor, float x, float top,
        float duration, float pixelsPerSecond)
    {
        var root = controller.IsActorWorkspaceRecording ? actor.RootTimeline : controller.ActorTimeline;
        var animation = controller.IsActorWorkspaceRecording ? actor.AnimationTimeline : controller.ActorAnimationTimeline;
        DrawTrackSummary("anim", UiText.T("角色动画缩略轨", "Character Animation", "キャラクターアニメーション"),
            new(1f, .62f, .18f, 1f), x, top, duration, pixelsPerSecond,
            animation.Keyframes, static key => (key.Id, key.Time));
        DrawTrackSummary("root", UiText.T("根位移缩略轨", "Root Motion Overview", "ルート移動の概要"),
            new(.95f, .3f, .3f, 1f), x, top + TrackSummaryRowHeight, duration, pixelsPerSecond,
            root.Keyframes, static key => (key.Id, key.Time));
    }

    private void DrawSceneObjectSummary(float x, float top, float duration, float pixelsPerSecond)
    {
        var keys = controller.SceneObjects.SelectMany(entry =>
            entry.Keys.Select(key => (key.Id, key.Time)).Concat(entry.Cues.Select(cue => (cue.Id, cue.Time)))).ToArray();
        DrawTrackSummary("scene-summary", UiText.T("物体缩略轨", "Object / VFX", "オブジェクト / VFX"),
            new(.38f, .82f, .58f, 1f), x, top, duration, pixelsPerSecond,
            keys, static item => item);
    }

    private void DrawPoseSummary(float x, float top, float duration, float pixelsPerSecond)
    {
        if (!BeginTrackSummary(ActorBoneLanes.Body, UiText.T("姿态缩略轨", "Pose Overview", "ポーズの概要"),
                x, top, duration, pixelsPerSecond, out var row)) return;
        var draw = ImGui.GetWindowDrawList();
        var half = new Vector2(2f, 5f) * VisualScale;
        var timeline = controller.IsActorWorkspaceRecording && controller.SelectedActorWorkspaceEntry is { } owner
            ? owner.AnimationTimeline : controller.ActorAnimationTimeline;
        float first = controller.ActorAnimationTimelineTimeFromDirector((row.StartX - row.ZeroX - half.X) / pixelsPerSecond);
        float last = controller.ActorAnimationTimelineTimeFromDirector((row.RightX - row.ZeroX + half.X) / pixelsPerSecond);
        RefreshPoseSummaryTimes(timeline, MathF.BitDecrement(first), MathF.BitIncrement(last));
        uint ink = ImGui.GetColorU32(new Vector4(.72f, .48f, .95f, 1f));
        foreach (float time in poseSummaryTimes)
        {
            var center = new Vector2(row.ZeroX + controller.ToDirectorActorAnimationTime(time) * pixelsPerSecond, row.CenterY);
            draw.AddRectFilled(center - half, center + half, ink, 1f);
        }
        draw.PopClipRect();
    }

    private readonly HashSet<float> poseSummaryTimes = new();
    private readonly List<(ActorBoneTrack Track, List<ActorBoneKeyframe> Keys, int Count, int Revision)> poseSummarySources = new();
    private float poseSummaryFirst = float.NaN, poseSummaryLast = float.NaN;

    private void RefreshPoseSummaryTimes(ActorAnimationTimeline timeline, float first, float last)
    {
        var tracks = timeline.BoneTracks;
        bool valid = poseSummaryFirst == first && poseSummaryLast == last && tracks.Count == poseSummarySources.Count;
        for (int i = 0; valid && i < tracks.Count; i++)
        {
            var track = tracks[i];
            valid = poseSummarySources[i] == (track, track.Keyframes, track.Keyframes.Count, track.MutationVersion);
        }
        if (valid) return;

        poseSummaryFirst = first;
        poseSummaryLast = last;
        poseSummarySources.Clear();
        poseSummaryTimes.Clear();
        foreach (var track in tracks)
        {
            var keys = track.Keyframes;
            poseSummarySources.Add((track, keys, keys.Count, track.MutationVersion));
            for (int i = ActorBoneTrack.FirstKeyAtOrAfter(keys, first); i < keys.Count && keys[i].Time <= last; i++)
                if (!TimelineController.IsPlaybackHold(keys[i].Id)) poseSummaryTimes.Add(keys[i].Time);
        }
    }

    private readonly record struct SummaryRow(float StartX, float ZeroX, float RightX, float CenterY);

    // A visible row leaves its marker clip active for the caller.
    private bool BeginTrackSummary(string track, string label, float originX, float top, float duration,
        float pixelsPerSecond, out SummaryRow row)
    {
        row = default;
        var draw = ImGui.GetWindowDrawList();
        var clipMin = draw.GetClipRectMin();
        var clipMax = draw.GetClipRectMax();
        float bottom = top + TrackSummaryRowHeight;
        float labelX = originX + ImGui.GetScrollX();
        float start = labelX + TrackLabelWidth;
        float zero = originX + TrackLabelWidth;
        float right = clipMax.X;
        if (top >= clipMax.Y || bottom <= clipMin.Y || right <= labelX) return false;

        var min = new Vector2(labelX, top);
        var max = new Vector2(right, bottom);
        ImGui.SetCursorScreenPos(min);
        var labelMax = new Vector2(Math.Min(start, right), bottom);
        bool open = ImGui.InvisibleButton("track_summary_" + track, labelMax - min);
        bool hovered = ImGui.IsItemHovered();
        if (open && (track is "camera" or "scene-summary" || controller.SelectedActorWorkspaceEntry != null) &&
            canvasInteractionId == 0 && !state.IsKeyframeDragging && pressedTrack == null)
            clickedTrackSummary = track;
        if (hovered)
            ImGui.SetTooltip(UiText.T("打开对应主轨道", "Open the corresponding track", "対応するトラックを開く"));

        float y = (top + bottom) * .5f;
        draw.AddRectFilled(min, new Vector2(start, bottom), StickyLabelBackground());
        if (hovered)
            draw.AddRectFilled(min, labelMax, ImGui.GetColorU32(new Vector4(.25f, .68f, 1f, .12f)));
        draw.PushClipRect(min, new Vector2(start - 5f * VisualScale, bottom), true);
        draw.AddText(new Vector2(labelX + 8f * VisualScale, y - ImGui.GetTextLineHeight() * .5f),
            ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
        draw.PopClipRect();
        if (right <= start) return false;

        draw.PushClipRect(new Vector2(start, top), max, true);
        draw.AddLine(new Vector2(zero, y), new Vector2(zero + duration * pixelsPerSecond, y),
            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, .22f)));
        row = new(start, zero, right, y);
        return true;
    }

    private void DrawTrackSummary<T>(string track, string label, Vector4 color, float originX, float top, float duration,
        float pixelsPerSecond, IReadOnlyList<T> keys, Func<T, (string Id, float Time)> keyData)
    {
        if (!BeginTrackSummary(track, label, originX, top, duration, pixelsPerSecond, out var row)) return;
        var draw = ImGui.GetWindowDrawList();
        var (start, zero, right, y) = row;
        float bottom = top + TrackSummaryRowHeight;
        var clipMin = draw.GetClipRectMin();
        var clipMax = draw.GetClipRectMax();
        uint marker = ImGui.GetColorU32(color);
        var halfSize = new Vector2(2f, 5f) * VisualScale;
        string? prefix = track switch
        {
            "camera" when !controller.IsCameraRecording => "camera:",
            "root" when controller.SelectedActorWorkspaceEntry is { } owner => ActorKeyToken(owner.Id, track, ""),
            _ => null
        };
        bool collectHits = prefix != null && (state.IsBoxSelecting || DirectorInput.IsShiftDown() || controller.TimelineKeyGroups.Count > 0);
        var mouse = ImGui.GetIO().MousePos;
        bool pointing = prefix != null && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && mouse.X >= start && mouse.X < right &&
            mouse.Y >= top && mouse.Y < bottom && !state.IsBoxSelecting && !state.IsKeyframeDragging && canvasInteractionId == 0;
        (TimelineKeyHit Hit, string Id)? nearest = null;
        float nearestDistance = float.PositiveInfinity;
        int step = track == "camera" && controller.IsCameraRecording ? Math.Max(1, (keys.Count + 127) / 128) : 1;
        for (int i = 0; i < keys.Count; i = i == keys.Count - 1 ? keys.Count : Math.Min(i + step, keys.Count - 1))
        {
            var key = keys[i];
            var (id, time) = keyData(key);
            if (TimelineController.IsPlaybackHold(id)) continue;
            float directorTime = controller.ToDirectorTrackTime(track, time);
            float x = zero + directorTime * pixelsPerSecond;
            if (x + halfSize.X < start || x - halfSize.X > right) continue;
            var center = new Vector2(x, y);
            draw.AddRectFilled(center - halfSize, center + halfSize, marker, 1f);
            bool nearPointer = pointing && Math.Abs(mouse.X - x) <= 4f * VisualScale && Math.Abs(mouse.Y - y) <= 7f * VisualScale;
            if (prefix == null || !collectHits && !nearPointer && state.SelectedTimelineKeys.Count == 0) continue;
            string token = prefix + id;
            var size = new Vector2(4, 7) * VisualScale;
            var hit = new TimelineKeyHit(token, Vector2.Max(center - size, new Vector2(start, Math.Max(top, clipMin.Y))),
                Vector2.Min(center + size, new Vector2(right, Math.Min(bottom, clipMax.Y))), directorTime, IsRoute: true, IsOverview: true);
            if (collectHits) keyHits.Add(hit);
            if (state.SelectedTimelineKeys.Contains(token))
                draw.AddRect(hit.Min, hit.Max, ImGui.GetColorU32(ImGuiCol.PlotHistogramHovered), 1f);
            float distance = Math.Abs(mouse.X - x);
            if (nearPointer && distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = (hit, id);
            }
        }
        draw.PopClipRect();
        if (nearest is not { } markerKey) return;
        var cursor = ImGui.GetCursorScreenPos();
        var flags = ImGuiButtonFlags.MouseButtonRight;
        if (DirectorInput.IsCtrlDown()) flags |= ImGuiButtonFlags.MouseButtonLeft;
        ImGui.SetCursorScreenPos(markerKey.Hit.Min);
        bool clicked = ImGui.InvisibleButton("summary_key_" + markerKey.Hit.Id, markerKey.Hit.Max - markerKey.Hit.Min, flags);
        if (clicked && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
        {
            summaryKeyContext = (markerKey.Hit.Id, track, markerKey.Id);
            ImGui.OpenPopup("track_summary_key_context");
        }
        else if (ImGui.IsItemActivated() && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && DirectorInput.IsCtrlDown())
            ToggleTimelineKey(markerKey.Hit.Id);
        ImGui.SetCursorScreenPos(cursor);
    }

    private void ApplySummaryNavigation()
    {
        if (clickedTrackSummary is not { } track) return;
        clickedTrackSummary = null;

        var actor = controller.SelectedActorWorkspaceEntry;
        if (track == "scene-summary")
        {
            var entry = controller.SelectedSceneObject ?? controller.SceneObjects.FirstOrDefault();
            if (entry != null) controller.SelectSceneObject(entry.Id);
            state.BoneWorkspace = false;
            state.Selection = entry?.IsLight == true ? DirectorSelectionKind.SceneLight : DirectorSelectionKind.SceneObject;
            state.SelectedActorId = null;
            state.ActorTrackOverview = false;
            state.ActiveTimelineTrack = "scene-transform";
            summaryDestination = "scene-transform";
            return;
        }
        if (track is not ("camera" or "scene-summary") && actor == null) return;
        if (track == ActorBoneLanes.Body)
        {
            state.Selection = DirectorSelectionKind.Actor;
            state.SelectedActorId = actor!.Id;
            state.ActorTrackOverview = false;
            state.ActorPickerVisible = false;
            state.ActiveTimelineTrack = ActorBoneLanes.Body;
            if (fullscreenBackground)
            {
                state.BoneWorkspace = true;
                state.RequestBoneWorkspaceOpen = true;
            }
            else
                summaryDestination = ActorBoneLanes.Body;
            return;
        }
        bool camera = track == "camera";
        state.BoneWorkspace = false;
        state.Selection = camera ? DirectorSelectionKind.Camera : DirectorSelectionKind.Actor;
        state.SelectedActorId = camera ? null : actor!.Id;
        state.ActorPickerVisible = false;
        state.ActorTrackOverview = false;
        state.LastActorSelectionIndex = -1;
        state.ActiveTimelineTrack = track;
        summaryDestination = track;
    }

    private void ScrollToSummaryDestination()
    {
        if (summaryDestination is not { } track) return;
        summaryDestination = null;
        if (FixedTrackScope || ShowActorOverview || (track == "camera") != cameraTrackScope) return;

        state.ActiveTimelineTrack = track;
        float mainRowBottom = ReferenceAudioRowHeight + TrackSummaryHeight + trackLayout.Y(track) + 20f * VisualScale;
        float canvasBottom = ImGui.GetWindowSize().Y - ImGui.GetStyle().ScrollbarSize;
        ImGui.SetScrollY(Math.Max(0f, mainRowBottom - canvasBottom));
    }
}
