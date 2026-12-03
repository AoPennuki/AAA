using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Timeline;
using TimelineRecorder.Recording;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private string? parentGroupSeed;
    private float parentGroupOffset;
    private Vector3 groupSpaceOffset;
    private string? parentAdjustmentStatus;
    private float parentGroupScale = 1;
    private bool appendAt30Fps;
    private string? draggedTimelineKeyGroup;
    private Vector2 timelineKeyGroupDragMouse;
    private float timelineKeyGroupDragStartTime;
    private float timelineKeyGroupDragEndTime;
    private float timelineKeyGroupDragMinimumTime;
    private float timelineKeyGroupDragApplied;
    private bool timelineKeyGroupDragUndoStarted;
    private bool timelineKeyGroupHandledPointer;
    private bool OwnsTimelineGroupPointer => draggedTimelineKeyGroup != null || stretchedTimelineKeyGroup != null;
    private bool timelineKeyGroupUseRouteGuides;
    private (List<(float Start, float End)> Ranges, HashSet<string> Keys)? timelineGroupSnapGuides;
    private string? stretchedTimelineKeyGroup;
    private Vector2 timelineKeyGroupStretchMouse;
    private float timelineKeyGroupStretchAnchor;
    private float timelineKeyGroupStretchEdge;
    private float timelineKeyGroupStretchApplied = 1;
    private bool timelineKeyGroupStretchUndoStarted;

    private void DrawTimelineKeyGroups(Vector2 origin, float pixelsPerSecond)
    {
        timelineKeyGroupHandledPointer = false;
        var groups = controller.TimelineKeyGroups;
        if (groups.Count == 0)
        {
            ClearTimelineKeyGroupGesture();
            return;
        }
        var draw = ImGui.GetWindowDrawList();
        float zero = origin.X + TrackLabelWidth;
        var clipMin = draw.GetClipRectMin();
        var clipMax = draw.GetClipRectMax();
        clipMin.X = Math.Max(clipMin.X, StickyLabelX(origin) + TrackLabelWidth);
        if (clipMin.X >= clipMax.X)
        {
            ContinueTimelineKeyGroupGesture(pixelsPerSecond);
            return;
        }

        Vector2 mouse = ImGui.GetMousePos();
        bool isHovered = ImGui.IsWindowHovered() && !state.IsKeyframeDragging && Contains(mouse, clipMin, clipMax);
        var keyHitsByToken = new Dictionary<string, TimelineKeyHit>(StringComparer.Ordinal);
        foreach (var hit in keyHits) keyHitsByToken.TryAdd(hit.Id, hit);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var visible in groups.Where(group => group.Members.Any(keyHitsByToken.ContainsKey)))
            foreach (var member in visible.Members)
                if (!keyHitsByToken.ContainsKey(member)) missing.Add(member);
        var hiddenTimes = controller.CollectTimelineKeyTimes(missing);
        bool overKey = keyHits.Any(hit => hit.Contains(mouse));
        var grab = (Priority: 0, Start: (Action?)null);
        draw.PushClipRect(clipMin, clipMax, true);
        var parentLabels = groups.Where(group => group.ParentId != null).GroupBy(group => group.ParentId!)
            .ToDictionary(parent => parent.Key, parent => parent.First().Name, StringComparer.Ordinal);
        foreach (var group in groups.ToArray())
        {
            var hits = new System.Collections.Generic.List<TimelineKeyHit>(group.Members.Count);
            foreach (var member in group.Members)
                if (keyHitsByToken.TryGetValue(member, out var hit)) hits.Add(hit);
            if (hits.Count == 0) continue;
            // Keep mixed pose or event groups on their detailed lanes. Root/camera groups can span
            // a main lane and an overview, or the two overviews in the pose workspace.
            bool useRouteGuides = hits.All(hit => hit.IsRoute);
            if (!useRouteGuides) hits.RemoveAll(hit => hit.IsOverview);
            if (hits.Count == 0) continue;
            float groupStart = float.PositiveInfinity, groupEnd = float.NegativeInfinity;
            foreach (string member in group.Members)
            {
                float time;
                if (keyHitsByToken.TryGetValue(member, out var hit)) time = hit.DirectorTime;
                else if (!hiddenTimes.TryGetValue(member, out time)) continue;
                groupStart = Math.Min(groupStart, time);
                groupEnd = Math.Max(groupEnd, time);
            }
            if (!float.IsFinite(groupStart) || !float.IsFinite(groupEnd)) continue;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            foreach (var hit in hits)
            {
                minX = Math.Min(minX, hit.Min.X);
                minY = Math.Min(minY, hit.Min.Y);
                maxX = Math.Max(maxX, hit.Max.X);
                maxY = Math.Max(maxY, hit.Max.Y);
            }
            float startX = zero + groupStart * pixelsPerSecond;
            float endX = zero + groupEnd * pixelsPerSecond;
            bool startVisible = startX >= clipMin.X && startX < clipMax.X;
            bool endVisible = endX >= clipMin.X && endX < clipMax.X;
            // Clipped groups continue to the viewport edge. The visible keys do not become new stretch endpoints.
            float clipMargin = 12 * VisualScale;
            float left = Math.Max(Math.Min(startX, minX) - 4 * VisualScale, clipMin.X - clipMargin);
            float right = Math.Min(Math.Max(endX, maxX) + 4 * VisualScale, clipMax.X + clipMargin);
            if (left >= clipMax.X || right <= clipMin.X) continue;
            Vector2 min = new(left, minY - 3 * VisualScale);
            Vector2 max = new(right, maxY + 3 * VisualScale);
            uint edge = group.Color;
            uint fill = (edge & 0x00FFFFFF) | 0x26000000;
            draw.AddRectFilled(min, max, fill, 5 * VisualScale);
            draw.AddRect(min, max, edge, 5 * VisualScale, ImDrawFlags.None, 1.5f * VisualScale);

            string label = group.ParentId is { } parentId && parentLabels.TryGetValue(parentId, out var parentName)
                ? $"{UiText.T("上层组", "Parent")} {parentName} / {group.Name}"
                : group.Name;
            Vector2 labelSize = ImGui.CalcTextSize(label) + new Vector2(10 * VisualScale, 2 * VisualScale);
            Vector2 labelCenter = new((Math.Max(min.X, clipMin.X) + Math.Min(max.X, clipMax.X)) * .5f,
                (min.Y + max.Y) * .5f);
            Vector2 labelPos = labelCenter - labelSize * .5f;
            // In short and same-time groups the centered title can cover the very
            // key that the user needs to be able to drag independently.
            if (keyHits.Any(hit => hit.Intersects(labelPos, labelPos + labelSize)))
            {
                float gap = 2 * VisualScale;
                float above = min.Y - labelSize.Y - gap;
                labelPos.Y = above >= clipMin.Y ? above : max.Y + gap;
            }
            uint labelFill = (edge & 0x00FFFFFF) | 0xB8000000;
            draw.AddRectFilled(labelPos, labelPos + labelSize, labelFill, 3 * VisualScale);
            draw.AddText(labelPos + new Vector2(5, 1) * VisualScale, ImGui.GetColorU32(ImGuiCol.Text), label);

            bool labelHovered = isHovered && Contains(mouse, labelPos, labelPos + labelSize);
            float borderHit = 4 * VisualScale;
            bool onBorder = isHovered && !overKey &&
                Contains(mouse, min - new Vector2(borderHit), max + new Vector2(borderHit)) &&
                (Math.Abs(mouse.X - min.X) <= borderHit || Math.Abs(mouse.X - max.X) <= borderHit ||
                 Math.Abs(mouse.Y - min.Y) <= borderHit || Math.Abs(mouse.Y - max.Y) <= borderHit);
            bool overRouteGroupBody = useRouteGuides && isHovered && !overKey &&
                Contains(mouse, min, max) && hits.Any(hit => mouse.Y >= hit.Min.Y && mouse.Y <= hit.Max.Y) &&
                !DirectorInput.IsShiftDown() && !DirectorInput.IsCtrlDown();
            if (labelHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                parentGroupOffset = 0;
                parentGroupScale = 1;
                parentAdjustmentStatus = null;
                groupSpaceOffset = Vector3.Zero;
                ImGui.OpenPopup("timeline_group_" + group.Id);
            }
            if (ImGui.BeginPopup("timeline_group_" + group.Id))
            {
                if (ImGui.MenuItem(UiText.T("选为上层组起点", "Start Parent Group Here")))
                    parentGroupSeed = group.Id;
                if (group.ParentId == null && parentGroupSeed is { } seed && seed != group.Id &&
                    ImGui.MenuItem(UiText.T("加入上层组", "Attach to Parent Group")))
                    parentAdjustmentStatus = controller.NestTimelineKeyGroups(seed, group.Id) ? null :
                        UiText.T("无法加入，请先复位目标上层组。", "Reset the destination parent before attaching a group.");
                if (ImGui.MenuItem(UiText.T("复制子组", "Copy This Group")))
                    controller.CopyTimelineGroupTree(group.Id, includeSiblings: false);
                ImGui.InputFloat3(UiText.T("空间位移 XYZ", "Position Offset XYZ"), ref groupSpaceOffset);
                if (ImGui.Button(UiText.T("平移此组", "Translate This Group")) &&
                    controller.TranslateTimelineGroup(group.Id, false, groupSpaceOffset))
                    groupSpaceOffset = Vector3.Zero;
                if (group.ParentId is { } parentSpace &&
                    ImGui.Button(UiText.T("平移上层组", "Translate Parent Group")) &&
                    controller.TranslateTimelineGroup(parentSpace, true, groupSpaceOffset))
                    groupSpaceOffset = Vector3.Zero;
                if (ImGui.MenuItem(UiText.T("复制组树", "Copy Group Tree")))
                    controller.CopyTimelineGroupTree(group.Id);
                ImGui.Checkbox(UiText.T("拼贴和吸附间隔按 30 fps（默认 60 fps）", "Use 30 fps for Append and Snap Gap (Default 60)"), ref appendAt30Fps);
                if (controller.HasCopiedGroupTree)
                {
                    if (ImGui.MenuItem(UiText.T("粘贴组树到播放头", "Paste Group Tree at Playhead")))
                        controller.PasteTimelineGroupTree(controller.DirectorCurrentTime);
                    int appendRate = appendAt30Fps ? 30 : 60;
                    if (ImGui.MenuItem(UiText.T("拼贴到组尾并对齐位置", "Append and Align Position")))
                        controller.AppendTimelineGroupTree(group.Id, alignPosition: true, editFramesPerSecond: appendRate);
                    if (ImGui.MenuItem(UiText.T("拼贴到组尾，仅对齐时间", "Append by Time Only")))
                        controller.AppendTimelineGroupTree(group.Id, alignPosition: false, editFramesPerSecond: appendRate);
                }
                if (group.ParentId != null && ImGui.MenuItem(UiText.T("退出上层组", "Detach From Parent")))
                    controller.DetachTimelineKeyGroup(group.Id);
                if (group.ParentId is { } parent)
                {
                    ImGui.InputFloat(UiText.T("上层移动（秒）", "Parent Move (s)"), ref parentGroupOffset);
                    ImGui.InputFloat(UiText.T("上层时长倍率", "Parent Duration Scale"), ref parentGroupScale);
                    if (ImGui.Button(UiText.T("应用上层时间调整", "Apply Parent Timing")))
                    {
                        bool applied = controller.TransformTimelineParent(parent, parentGroupOffset, parentGroupScale);
                        parentAdjustmentStatus = applied ? null : ParentTimingFailureText(group) ??
                            UiText.T("上层时间调整未应用。", "Parent timing was not applied.");
                        if (applied)
                        {
                            parentGroupOffset = 0;
                            parentGroupScale = 1;
                        }
                    }
                }
                if (group.ParentId is { } adjustmentParent)
                {
                    var offset = group.ParentPositionOffset;
                    ImGui.TextUnformatted(UiText.T("上层位置", "Parent position") + $"  ({offset.X:0.###}, {offset.Y:0.###}, {offset.Z:0.###})");
                    ImGui.TextUnformatted(UiText.T("上层时长倍率", "Parent duration scale") + $"  ×{group.ParentTimeScale:0.###}");
                    if (offset != Vector3.Zero && ImGui.Button(UiText.T("复位上层位置", "Reset Parent Position")))
                        parentAdjustmentStatus = controller.ResetTimelineParentPosition(adjustmentParent) ? null :
                            UiText.T("当前位置复位失败，组未改变。", "Position reset failed. The group was left as is.");
                    if ((group.ParentTimeScale != 1 || group.ParentTimeShift != 0) &&
                        ImGui.Button(UiText.T("复位上层时间", "Reset Parent Timing")))
                        parentAdjustmentStatus = controller.ResetTimelineParentTiming(adjustmentParent) ? null : ParentTimingFailureText(group) ??
                            UiText.T("时间复位与当前键或 Take 冲突，组未改变。", "Timing reset conflicts with a key or Take. The group was left as is.");
                }
                if (parentAdjustmentStatus != null) ImGui.TextWrapped(parentAdjustmentStatus);
                if (!string.IsNullOrEmpty(controller.TimelineKeyClipboardStatus))
                    ImGui.TextWrapped(controller.TimelineKeyClipboardStatus);
                ImGui.EndPopup();
            }
            if (labelHovered || onBorder)
                OfferGrab(labelHovered ? 4 : 2, StartMove);
            else if (overRouteGroupBody)
                OfferGrab(1, StartMove);

            void StartMove()
            {
                draggedTimelineKeyGroup = group.Id;
                timelineKeyGroupDragMouse = mouse;
                timelineKeyGroupDragStartTime = groupStart;
                timelineKeyGroupDragEndTime = groupEnd;
                // A complete Take can have a held interval before its first visible key.
                timelineKeyGroupDragMinimumTime = controller.MinimumTimelineKeyTime(group.Members);
                timelineKeyGroupDragApplied = 0;
                timelineKeyGroupDragUndoStarted = false;
                timelineKeyGroupUseRouteGuides = useRouteGuides;
                timelineGroupSnapGuides = controller.TimelineGroupSnapGuides(group);
            }
            if (labelHovered || onBorder || overRouteGroupBody)
                ImGui.SetTooltip(UiText.T("拖动此处可整体移动组内关键帧。", "Drag here to move all member keys together."));

            if (groupEnd - groupStart < .001f) continue;
            if (startVisible)
                DrawStretchHandle(group, new Vector2(min.X, labelCenter.Y), groupStart, groupEnd, useRouteGuides);
            if (endVisible)
                DrawStretchHandle(group, new Vector2(max.X, labelCenter.Y), groupEnd, groupStart, useRouteGuides);
        }

        draw.PopClipRect();
        if (!OwnsTimelineGroupPointer && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            grab.Start?.Invoke();
        ContinueTimelineKeyGroupGesture(pixelsPerSecond);

        void OfferGrab(int priority, Action start)
        {
            // Equal-priority overlaps are drawn in list order. The last surface
            // drawn is the one the user can see under the pointer.
            if (priority >= grab.Priority) grab = (priority, start);
        }

        void DrawStretchHandle(TimelineKeyGroup group, Vector2 center, float edgeTime, float anchorTime, bool useRouteGuides)
        {
            string id = group.Id;
            Vector2 size = new(10 * VisualScale);
            Vector2 pos = center - size * .5f;
            draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(new Vector4(.92f, .94f, .98f, 1)), 2 * VisualScale);
            bool hovered = isHovered && !overKey && Contains(mouse, pos, pos + size);
            if (hovered) OfferGrab(3, StartStretch);

            void StartStretch()
            {
                stretchedTimelineKeyGroup = id;
                timelineKeyGroupStretchMouse = mouse;
                timelineKeyGroupStretchAnchor = anchorTime;
                timelineKeyGroupStretchEdge = edgeTime;
                timelineKeyGroupStretchApplied = 1;
                timelineKeyGroupStretchUndoStarted = false;
                timelineKeyGroupUseRouteGuides = useRouteGuides;
                timelineGroupSnapGuides = controller.TimelineGroupSnapGuides(group);
            }
            if (hovered)
                ImGui.SetTooltip(UiText.T("拖动边缘可拉伸组内关键帧时间。", "Drag a group edge to scale member key times."));

        }
    }

    private string? ParentTimingFailureText(TimelineKeyGroup group)
    {
        if (controller.TimelineParentTimingFailure == TimelineController.ParentTimingFailure.GroupOverlap)
            return UiText.T("上层组与同一轨道上的另一组时间重叠，未调整。",
                "The parent group overlaps another group on the same track. No changes applied.");

        if (controller.TimelineParentTimingFailure == TimelineController.ParentTimingFailure.MissingRates)
            return UiText.T("此上层调整缺少原轨道倍率，无法安全复位或继续调整。",
                "This parent adjustment has no original track rates. Timing cannot safely be changed.");

        if (controller.TimelineParentTimingFailure != TimelineController.ParentTimingFailure.RatesChanged ||
            group.ParentClockRates is not { } rates) return null;
        string original = string.Join(" / ", new[]
        {
            rates.Root is { } root ? UiText.T("根", "Root") + $" {root:G}×" : null,
            rates.Animation is { } animation ? UiText.T("动画", "Animation") + $" {animation:G}×" : null,
            rates.Camera is { } camera ? UiText.T("相机", "Camera") + $" {camera:G}×" : null,
        }.OfType<string>());
        return UiText.T("请恢复记录的轨道倍率后重试。", "Restore the recorded track rates and retry.") + " " + original;
    }

    private void ContinueTimelineKeyGroupGesture(float pixelsPerSecond)
    {
        string? id = draggedTimelineKeyGroup ?? stretchedTimelineKeyGroup;
        if (id == null) return;
        timelineKeyGroupHandledPointer = true;
        var group = controller.TimelineKeyGroups.FirstOrDefault(group => group.Id == id);
        if (group == null || !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            ClearTimelineKeyGroupGesture();
            return;
        }
        ImGui.SetNextFrameWantCaptureMouse(true);
        if (!ImGui.IsMousePosValid()) return;

        // A group can leave the timeline viewport while the mouse button is held.
        if (draggedTimelineKeyGroup != null)
        {
            float pointerDelta = HorizontalDrag(timelineKeyGroupDragMouse);
            float targetDelta = pointerDelta == 0 ? 0 : Math.Max(-timelineKeyGroupDragMinimumTime,
                SnapGroupOffset(pointerDelta, timelineKeyGroupDragStartTime, timelineKeyGroupDragEndTime, pixelsPerSecond, group, timelineKeyGroupUseRouteGuides));
            float nextDelta = targetDelta - timelineKeyGroupDragApplied;
            if (Math.Abs(nextDelta) >= .001f)
            {
                if (controller.MoveTimelineKeyGroup(id, nextDelta, recordUndo: !timelineKeyGroupDragUndoStarted))
                {
                    timelineKeyGroupDragUndoStarted = true;
                    timelineKeyGroupDragApplied += nextDelta;
                }
                else ShowGroupPointerOverlap();
            }
            return;
        }

        float stretchDelta = HorizontalDrag(timelineKeyGroupStretchMouse);
        bool leading = timelineKeyGroupStretchEdge < timelineKeyGroupStretchAnchor;
        float snapped = stretchDelta == 0 ? 0 : SnapGroupOffset(stretchDelta,
            leading ? timelineKeyGroupStretchEdge : null, leading ? null : timelineKeyGroupStretchEdge,
            pixelsPerSecond, group, timelineKeyGroupUseRouteGuides);
        float target = Math.Max(0, timelineKeyGroupStretchEdge + snapped);
        float originalSpan = timelineKeyGroupStretchEdge - timelineKeyGroupStretchAnchor;
        float nextScale = (target - timelineKeyGroupStretchAnchor) / originalSpan;
        if (!float.IsFinite(nextScale) || nextScale <= .05f) return;
        float deltaScale = nextScale / timelineKeyGroupStretchApplied;
        if (Math.Abs(deltaScale - 1) > .001f)
        {
            if (controller.ScaleTimelineKeyGroup(id, timelineKeyGroupStretchAnchor, deltaScale, recordUndo: !timelineKeyGroupStretchUndoStarted))
            {
                timelineKeyGroupStretchUndoStarted = true;
                timelineKeyGroupStretchApplied = nextScale;
            }
            else ShowGroupPointerOverlap();
        }

        void ShowGroupPointerOverlap()
        {
            if (controller.TimelineGroupPointerOverlap)
                ImGui.SetTooltip(UiText.T("同一轨道上的组时间重叠。", "Groups overlap on the same track."));
        }

        float HorizontalDrag(Vector2 start)
        {
            float pixels = ImGui.GetMousePos().X - start.X;
            return Math.Abs(pixels) < 3 * VisualScale ? 0 : pixels / pixelsPerSecond;
        }
    }

    private void ClearTimelineKeyGroupGesture()
    {
        draggedTimelineKeyGroup = null;
        stretchedTimelineKeyGroup = null;
        timelineGroupSnapGuides = null;
    }

    private float SnapGroupOffset(float offset, float? start, float? end, float pixelsPerSecond, TimelineKeyGroup group, bool useRouteGuides)
    {
        var excluded = group.Members.ToHashSet(StringComparer.Ordinal);
        float snapped = offset, closest = float.PositiveInfinity;
        int bestPriority = -1;
        if (start is { } left) CheckEdge(left, leading: true);
        if (end is { } right) CheckEdge(right, leading: false);
        return snapped;

        void CheckEdge(float edge, bool leading)
        {
            float rawTime = edge + offset;
            if (state.Grid.TrySnap(rawTime, pixelsPerSecond, out float grid)) Consider(grid, 0);
            if (!HideAnimationEnds && AnimationEndMarker.TrySnap(rawTime, animationEnds, pixelsPerSecond, out float marker, excluded))
                Consider(marker, 1);
            foreach (var hit in keyHits)
                if ((!hit.IsOverview || useRouteGuides) && !excluded.Contains(hit.Id) &&
                    timelineGroupSnapGuides?.Keys.Contains(hit.Id) != true &&
                    Math.Abs((hit.DirectorTime - rawTime) * pixelsPerSecond) < 9 * VisualScale)
                    Consider(hit.DirectorTime, 2);
            if (timelineGroupSnapGuides is { } groupGuides)
            {
                float gap = appendAt30Fps ? 1f / 30 : 1f / 60;
                foreach (var range in groupGuides.Ranges)
                {
                    float guide = leading ? range.End + gap : range.Start - gap;
                    if (guide >= 0 && Math.Abs((guide - rawTime) * pixelsPerSecond) < 9 * VisualScale)
                        Consider(guide, 3);
                }
            }

            void Consider(float guide, int priority)
            {
                float distance = Math.Abs(guide - rawTime);
                if (priority < bestPriority || priority == bestPriority && distance >= closest) return;
                bestPriority = priority;
                closest = distance;
                snapped = guide - edge;
            }
        }
    }
}
