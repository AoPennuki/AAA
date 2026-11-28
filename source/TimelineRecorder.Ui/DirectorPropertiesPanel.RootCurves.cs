#nullable enable
using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private void DrawRootPositionCurves(ActorTimeline timeline)
    {
        if (!UiLayout.Header(UiText.T("根位移 XYZ 曲线", "Root Position XYZ Curves"))) return;
        var keys = timeline.Keyframes;
        if (keys.Count == 0)
        {
            ImGui.TextDisabled(UiText.T("暂无根位移关键帧", "No root position keys"));
            return;
        }

        float cursor = controller.ViewportRootTime;
        int center = keys.BinarySearch(new ActorRootKeyframe { Time = cursor },
            System.Collections.Generic.Comparer<ActorRootKeyframe>.Create(static (a, b) => a.Time.CompareTo(b.Time)));
        if (center < 0) center = Math.Min(~center, keys.Count - 1);
        int first = Math.Max(0, center - 24);
        int last = Math.Min(keys.Count - 1, center + 24);
        float firstTime = keys[first].Time;
        float timeSpan = Math.Max(.001f, keys[last].Time - firstTime);
        var offset = timeline.AuthoredPositionOffset;
        const int subdivisions = 8;
        Span<Vector3> samples = stackalloc Vector3[48 * subdivisions + 1];
        samples[0] = keys[first].Position + offset;
        for (int index = first + 1; index <= last; index++)
        {
            var start = keys[index - 1];
            var end = keys[index];
            for (int part = 1; part <= subdivisions; part++)
                samples[(index - first - 1) * subdivisions + part] =
                    (end.Interpolation == KeyframeInterpolationMode.Cut && part < subdivisions
                        ? start.Position : TimelineMath.RootRouteIntervalPosition(keys, index, part / (float)subdivisions)) + offset;
        }

        for (int axis = 0; axis < 3; axis++)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (var sample in samples[..((last - first) * subdivisions + 1)])
            {
                float value = sample[axis];
                min = Math.Min(value, min);
                max = Math.Max(value, max);
            }
            if (max - min < .01f) { min -= .005f; max += .005f; }
            ImGui.TextUnformatted($"{(char)('X' + axis)}  {min:0.###} … {max:0.###}");
            Vector2 origin = ImGui.GetCursorScreenPos();
            Vector2 size = new(Math.Max(1f, ImGui.GetContentRegionAvail().X), 58f);
            ImGui.InvisibleButton($"##root_curve_{axis}", size);
            bool clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
            var mouse = ImGui.GetMousePos();
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(origin, origin + size, 0x80202020);
            Vector2 Point(float time, float value) => origin + new Vector2(
                4f + (size.X - 8f) * (time - firstTime) / timeSpan,
                4f + (size.Y - 8f) * (max - value) / (max - min));

            if (cursor >= firstTime && cursor <= keys[last].Time)
            {
                float x = Point(cursor, min).X;
                draw.AddLine(new(x, origin.Y), new(x, origin.Y + size.Y), 0x80ffffff);
            }

            float radius = 12f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            float nearest = radius * radius;
            string? hit = null;
            for (int index = first; index <= last; index++)
            {
                var key = keys[index];
                var point = Point(key.Time, (key.Position + offset)[axis]);
                if (index > first)
                {
                    var start = keys[index - 1];
                    var previous = Point(start.Time, (start.Position + offset)[axis]);
                    if (key.Interpolation == KeyframeInterpolationMode.Cut)
                    {
                        var hold = new Vector2(point.X, previous.Y);
                        draw.AddLine(previous, hold, 0xffedbd4a, 1.5f);
                        draw.AddLine(hold, point, 0x80edbd4a, 1f);
                    }
                    else for (int part = 1; part <= subdivisions; part++)
                    {
                        float time = start.Time + (key.Time - start.Time) * (part / (float)subdivisions);
                        var current = Point(time, samples[(index - first - 1) * subdivisions + part][axis]);
                        draw.AddLine(previous, current, 0xffedbd4a, 1.5f);
                        previous = current;
                    }
                }
                if (TimelineController.IsPlaybackHold(key.Id)) continue;
                bool selected = key.Id == controller.ActorState.SelectedKeyframeId;
                Vector2 box = new(selected ? radius * .9f : radius * .7f);
                draw.AddRectFilled(point - box, point + box, selected ? 0xffffffff : 0xffedbd4a, 2f);
                float distance = Vector2.DistanceSquared(mouse, point);
                if (clicked && distance < nearest)
                {
                    nearest = distance;
                    hit = key.Id;
                }
            }
            if (hit != null && controller.SelectedActorWorkspaceEntry is { } actor && controller.SelectViewportRootKey(hit))
            {
                int index = keys.FindIndex(key => key.Id == hit);
                SelectTrajectoryKey(keys, index, key => TimelineKeyReference.Actor(actor.Id, "root", key.Id),
                    TimelineController.CanJoinRootTrajectoryKeys);
                controller.SelectActorKeyframe(index, preview: false);
                state.SelectedActorRootKeyIndex = index;
                state.ActiveTimelineTrack = "root";
            }
        }

        int selectedIndex = keys.FindIndex(key => key.Id == controller.ActorState.SelectedKeyframeId);
        if (selectedIndex < 0) return;
        var selectedKey = keys[selectedIndex];
        var position = selectedKey.Position + offset;
        if (ImGui.InputFloat3(UiText.T("曲线节点世界坐标", "Curve Key World Position"), ref position,
                0f, 0f, "%.3f", ImGuiInputTextFlags.EnterReturnsTrue) && position != selectedKey.Position + offset)
            controller.TryEditViewportRoot(selectedKey.Time, selectedKey.Id, position,
                selectedKey.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, selectedKey.Rotation), true, out _);
    }
}
