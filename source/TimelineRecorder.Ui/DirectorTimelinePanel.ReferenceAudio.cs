#nullable enable
using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorTimelinePanel
{
    private float ReferenceAudioRowHeight => controller.ReferenceAudio == null ? 0 : 40f * VisualScale;

    private void DrawReferenceAudioRow(Vector2 origin, float pixelsPerSecond)
    {
        if (controller.ReferenceAudio is not { } reference) return;
        float center = origin.Y + 62f * VisualScale;
        string file = Path.GetFileName(reference.FilePath);
        DrawTrackBase(origin, 62f * VisualScale, UiText.T("参考音轨", "Reference Audio", "参照音声"), pixelsPerSecond);

        var draw = ImGui.GetWindowDrawList();
        Vector2 label = new(StickyLabelX(origin) + 8f * VisualScale, center + 3f * VisualScale);
        draw.PushClipRect(label, new Vector2(StickyLabelX(origin) + TrackLabelWidth - 5, center + 19f * VisualScale), true);
        draw.AddText(label, ImGui.GetColorU32(ImGuiCol.TextDisabled), file);
        draw.PopClipRect();
        if (controller.ReferenceAudioWaveform is not { } clip || clip.Peaks.Length == 0) return;

        float start = origin.X + TrackLabelWidth + reference.StartTime * pixelsPerSecond;
        float clipWidth = clip.Duration * pixelsPerSecond;
        float left = Math.Max(StickyLabelX(origin) + TrackLabelWidth, start);
        float right = Math.Min(ImGui.GetWindowPos().X + ImGui.GetWindowSize().X, start + clipWidth);
        if (right <= left) return;
        float amplitude = 12f * VisualScale;
        draw.PushClipRect(new Vector2(left, center - amplitude - 4), new Vector2(right, center + amplitude + 4), true);
        draw.AddRectFilled(new Vector2(left, center - amplitude - 3), new Vector2(right, center + amplitude + 3),
            ImGui.GetColorU32(new Vector4(.15f, .38f, .49f, .48f)), 2);
        uint color = ImGui.GetColorU32(new Vector4(.37f, .79f, .93f, .95f));
        const float pixelStep = 2;
        for (float x = left; x < right; x += pixelStep)
        {
            int first = Math.Clamp((int)((x - start) / clipWidth * clip.Peaks.Length), 0, clip.Peaks.Length - 1);
            int end = Math.Clamp((int)Math.Ceiling((x + pixelStep - start) / clipWidth * clip.Peaks.Length),
                first + 1, clip.Peaks.Length);
            float low = 0, high = 0;
            for (int i = first; i < end; i++)
            {
                low = Math.Min(low, clip.Peaks[i].Minimum);
                high = Math.Max(high, clip.Peaks[i].Maximum);
            }
            draw.AddLine(new Vector2(x, center - Math.Clamp(high, 0, 1) * amplitude),
                new Vector2(x, center + Math.Max(.5f, -Math.Clamp(low, -1, 0) * amplitude)), color);
        }
        draw.PopClipRect();
    }
}
