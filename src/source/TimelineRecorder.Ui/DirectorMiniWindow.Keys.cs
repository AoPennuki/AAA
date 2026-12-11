using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorMiniWindow
{
    private sealed record MiniKey(string Track, string Id, float Time, string? ActorId = null, ActorAnimationKeyframe? Animation = null)
    {
        public (string Track, string Id, string? ActorId) Identity => (Track, Id, ActorId);
        public string Token => ActorId == null ? $"{Track}:{Id}" : TimelineKeyReference.Actor(ActorId, Track, Id);
    }

    private (string Track, string Id, string? ActorId)? selectedMiniKey;
    private MiniKey? draggingKey;
    private float dragStartX, dragSecondsPerPixel, dragPreviewTime;
    private bool draggedKey;
    private MiniKey? editorKey;
    private string? editorActorId;
    private bool openMiniKeyEditor, searchMiniAnimations;
    private float editorKeyTime;
    private int editorAnimationId;
    private uint editorAnimationSlot;
    private ModelScopedAnimationSelector? miniAnimationSelector;

    private bool CanEditMiniKeys => !controller.IsCameraRecording && !controller.IsActorRecording &&
        !controller.IsActorAnimationRecording && !controller.IsActorWorkspaceRecording;

    private MiniTrack[] GetMiniTracks(float rowHeight)
    {
        var actor = controller.SelectedActorWorkspaceEntry;
        bool showActorKeys = actor != null || controller.ActorWorkspaceEntries.Count == 0;
        var root = controller.IsActorWorkspaceRecording && actor != null ? actor.RootTimeline : controller.ActorTimeline;
        var animation = controller.IsActorWorkspaceRecording && actor != null ? actor.AnimationTimeline : controller.ActorAnimationTimeline;
        var cameraKeys = controller.CameraTimeline.Keyframes.Where(key => !TimelineController.IsPlaybackHold(key.Id))
            .Select(key => new MiniKey("camera", key.Id, controller.ToDirectorCameraTime(key.Time)));
        var rootKeys = root.Keyframes.Where(key => showActorKeys && !TimelineController.IsPlaybackHold(key.Id))
            .Select(key => new MiniKey("root", key.Id, controller.ToDirectorActorRootTime(key.Time), actor?.Id));
        var animationKeys = animation.Keyframes.Where(key => showActorKeys && !TimelineController.IsPlaybackHold(key.Id))
            .Select(key => new MiniKey("anim", key.Id, controller.ToDirectorActorAnimationTime(key.Time), actor?.Id, key));
        var gazeKeys = controller.MiniGazeKeyframes(actor).Where(key => showActorKeys && !TimelineController.IsPlaybackHold(key.Id))
            .Select(key => new MiniKey("gaze", key.Id, controller.ToDirectorActorAnimationTime(key.Time), actor?.Id));
        return
        [
            new(UiText.T("相机", "Camera", "カメラ"), rowHeight * 1.5f, cameraKeys, new(.25f, .68f, 1, 1)),
            new(UiText.T("根位移", "Root Motion", "ルート移動"), rowHeight * 2.5f, rootKeys, new(.95f, .3f, .3f, 1)),
            new(UiText.T("角色动作", "Actor Actions", "キャラクターのアクション"), rowHeight * 3.5f, animationKeys, new(1, .62f, .18f, 1)),
            new(UiText.T("上身/头部/眼神", "Torso/Head/Eyes", "上半身・頭・視線"), rowHeight * 4.5f, gazeKeys, new(.72f, .55f, 1, 1))
        ];
    }

    private MiniKey? HandleMiniTimeline(MiniTrack[] tracks, Vector2 origin, float left, float width, float rowHeight, float duration)
    {
        var mouse = ImGui.GetIO().MousePos;
        float pointerTime = Math.Clamp((mouse.X - left) * duration / width, 0, duration);
        bool hovered = ImGui.IsItemHovered() && mouse.X >= left - 4;
        bool active = ImGui.IsItemActive();
        int row = (int)MathF.Floor((mouse.Y - origin.Y) / rowHeight) - 1;
        var key = hovered && row >= 0 && row < tracks.Length
            ? tracks[row].Keys.Where(k => Math.Abs(left + k.Time / duration * width - mouse.X) <= 6f)
                .MinBy(k => Math.Abs(k.Time - pointerTime))
            : null;

        if (draggingKey != null && (!CanEditMiniKeys || !IsMiniKeyTargetCurrent(draggingKey)))
            draggingKey = null;

        if (draggingKey is { } drag)
        {
            if (ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                draggedKey = true;
            if (draggedKey)
                dragPreviewTime = Math.Clamp(drag.Time + (mouse.X - dragStartX) * dragSecondsPerPixel, 0, duration);
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                draggingKey = null;
                if (draggedKey)
                    MoveMiniKey(drag, dragPreviewTime);
            }
            return key;
        }

        if (hovered && key != null)
        {
            string detail = key.Animation is { } action ? $" · ID {action.ActionTimelineId}" : "";
            ImGui.SetTooltip($"{key.Time:0.000}s{detail}\n" + UiText.T("拖动移动 · 右键编辑", "Drag to move · Right-click to edit"));
            if (CanEditMiniKeys && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                controller.PausePlayback();
                SelectMiniKey(key);
                draggingKey = key;
                dragStartX = mouse.X;
                dragSecondsPerPixel = duration / width;
                dragPreviewTime = key.Time;
                draggedKey = false;
                return key;
            }
        }

        if (hovered && CanEditMiniKeys && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            if (key != null)
            {
                SelectMiniKey(key);
                OpenMiniKeyEditor(key, key.Time);
            }
            else if (row == 2 && controller.SelectedActorWorkspaceEntry != null)
            {
                OpenMiniKeyEditor(null, pointerTime);
            }
        }

        if ((hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) ||
            (active && ImGui.IsMouseDragging(ImGuiMouseButton.Left)))
        {
            selectedMiniKey = null;
            controller.SetDirectorCurrentTime(pointerTime, evaluate: true);
        }
        return key;
    }

    private bool IsMiniKeyTargetCurrent(MiniKey key) =>
        key.Track == "camera" || key.ActorId == controller.SelectedActorWorkspaceEntry?.Id;

    private void SelectMiniKey(MiniKey key)
    {
        selectedMiniKey = key.Identity;
        controller.SetDirectorCurrentTime(key.Time, evaluate: false);
        switch (key.Track)
        {
            case "camera":
                controller.SelectCameraKeyframe(controller.CameraTimeline.Keyframes.FindIndex(k => k.Id == key.Id), preview: false);
                break;
            case "root":
                controller.SelectActorKeyframe(controller.ActorTimeline.Keyframes.FindIndex(k => k.Id == key.Id), preview: false);
                break;
            case "gaze":
                controller.SelectActorGazeKeyframe(controller.ActorAnimationTimeline.GazeKeyframes.FindIndex(k => k.Id == key.Id), preview: false);
                break;
            case "anim":
                controller.SelectActorAnimationKeyframe(controller.ActorAnimationTimeline.Keyframes.FindIndex(k => k.Id == key.Id), preview: false);
                break;
        }
    }

    private void MoveMiniKey(MiniKey key, float time)
    {
        if (!IsMiniKeyTargetCurrent(key) || !float.IsFinite(time))
            return;
        time = Math.Max(0, time);
        controller.CaptureCurrentEditorsToSelectedWorkspaceEntry();
        controller.MoveTimelineKeyframes([key.Token], time - key.Time);
        SelectMiniKey(key with { Time = time });
    }

    private void OpenMiniKeyEditor(MiniKey? key, float time)
    {
        controller.PausePlayback();
        editorKey = key;
        editorActorId = controller.SelectedActorWorkspaceEntry?.Id;
        editorKeyTime = time;
        editorAnimationId = key?.Animation?.ActionTimelineId ?? 0;
        editorAnimationSlot = key?.Animation?.Slot ?? 0;
        searchMiniAnimations = false;
        openMiniKeyEditor = true;
    }

    private void DrawMiniKeyEditor()
    {
        const string popup = "mini_key_editor";
        if (openMiniKeyEditor)
        {
            ImGui.OpenPopup(popup);
            openMiniKeyEditor = false;
        }
        if (!ImGui.BeginPopup(popup))
            return;

        bool animation = editorKey == null || editorKey.Track == "anim";
        bool canApply = CanEditMiniKeys && (editorKey == null
            ? editorActorId != null && editorActorId == controller.SelectedActorWorkspaceEntry?.Id
            : IsMiniKeyTargetCurrent(editorKey));
        ImGui.SetNextItemWidth(115);
        ImGui.InputFloat(UiText.T("时间（秒）", "Time (s)", "時間（秒）"), ref editorKeyTime, 0, 0, "%.3f");
        if (animation)
        {
            ImGui.SetNextItemWidth(115);
            ImGui.InputInt(UiText.T("动画 ID", "Animation ID", "アニメーションID"), ref editorAnimationId, 0, 0);
            ImGui.SameLine();
            if (ImGui.Button(UiText.T("搜索", "Search", "検索")))
            {
                searchMiniAnimations = !searchMiniAnimations;
                if (searchMiniAnimations)
                {
                    miniAnimationSelector ??= new("aaa_mini_animation");
                    miniAnimationSelector.SetModelContext(controller.TryGetActorAppearance(out var appearance) ? appearance.ModelCharaId : 0);
                    miniAnimationSelector.AllowBlending = editorKey?.Animation is { } key && (key.Blend || key.Slot != 0);
                    miniAnimationSelector.Select(null, false);
                }
            }
            if (searchMiniAnimations && miniAnimationSelector is { } selector)
            {
                selector.Draw();
                if (selector.SoftSelectionChanged && selector.SoftSelected is { } choice)
                {
                    editorAnimationId = choice.TimelineId;
                    if (editorKey == null) editorAnimationSlot = (uint)choice.Slot;
                }
            }
            canApply &= editorAnimationId >= (editorKey == null ? 1 : 0) && editorAnimationId <= ushort.MaxValue;
        }
        canApply &= float.IsFinite(editorKeyTime);
        if (Button(editorKey == null ? UiText.T("添加关键帧", "Add Keyframe", "キーフレームを追加") : UiText.T("应用", "Apply"), canApply))
        {
            if (animation)
            {
                if (controller.EditMiniAnimationKey(editorActorId, editorKey?.Id, editorKeyTime, (ushort)editorAnimationId, editorAnimationSlot))
                {
                    var id = controller.ActorAnimationState.SelectedKeyframeId;
                    if (id != null)
                        selectedMiniKey = ("anim", id, editorActorId);
                    ImGui.CloseCurrentPopup();
                }
            }
            else if (editorKey is { } key)
            {
                MoveMiniKey(key, editorKeyTime);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.EndPopup();
    }
}
