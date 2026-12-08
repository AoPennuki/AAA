#nullable enable
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;

namespace TimelineRecorder.Ui;

internal sealed class WorldModelHoverPreview
{
    private string? current;
    private double hoverStart;
    private CancellationTokenSource? source;
    private Task<WorldModelThumbnail.Run[]?>? result;

    internal void Draw(string key, Func<CancellationToken, Task<WorldModelThumbnail.Run[]?>> read, string? caption = null)
    {
        if (current != key)
        {
            if (result?.IsFaulted == true) _ = result.Exception;
            source?.Cancel();
            source?.Dispose();
            source = null;
            result = null;
            current = key;
            hoverStart = ImGui.GetTime();
        }
        if (ImGui.GetTime() - hoverStart < .35) return;
        if (result == null)
        {
            source = new();
            var token = source.Token;
            result = Task.Run(() => read(token), token);
        }
        if (result is { IsCompletedSuccessfully: true, Result: { } runs })
        {
            var origin = ImGui.GetCursorScreenPos();
            var size = new Vector2(WorldModelThumbnail.Width, WorldModelThumbnail.Height);
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(origin, origin + size, 0xff242121);
            foreach (var run in runs)
                draw.AddRectFilled(origin + new Vector2(run.X, run.Y),
                    origin + new Vector2(run.X + run.Width, run.Y + 1), run.Color);
            ImGui.Dummy(size);
            ImGui.TextDisabled(caption ?? UiText.T("原始网格预览", "Mesh preview"));
        }
        else if (!result.IsCompleted)
            ImGui.TextDisabled(UiText.T("正在读取网格…", "Reading meshes…"));
        else
        {
            _ = result.Exception;
            ImGui.TextDisabled(UiText.T("暂无网格预览", "Mesh preview unavailable"));
        }
    }
}
