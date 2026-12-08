#nullable enable
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Game;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private sealed record PartPress(SceneObjectEntry Owner, string? Selection, float Time, Vector2 Mouse, int Frame);
    private PartPress? partPress;
    private (PartPress Press, Task<ScenePartPlacement?> Hit, CancellationTokenSource Cancellation)? partPick;

    private unsafe void PickAssemblyPart(SceneCamera* camera, Vector2 viewport, Vector2 mouse, bool pressed,
        bool eligible, bool occupied)
    {
        var entry = controller.SelectedSceneObject;
        var currentPart = controller.SelectedScenePart?.Id;
        int frame = ImGui.GetFrameCount();
        bool Matches(PartPress click) => eligible && ReferenceEquals(click.Owner, entry) &&
            click.Selection == currentPart && click.Time == controller.DirectorCurrentTime;
        if (partPick is { } job && (job.Hit.IsCompleted || !Matches(job.Press) || pressed))
        {
            partPick = null;
            if (!job.Hit.IsCompleted) job.Cancellation.Cancel();
            job.Cancellation.Dispose();
            if (job.Hit.IsCompletedSuccessfully && !pressed && Matches(job.Press) && job.Hit.Result is { } hit &&
                controller.ViewportPartPlacements(entry!.Id, hit.Part.Id) is [var live] &&
                live.World.IsApproximatelySame(hit.World))
            {
                controller.SelectScenePart(live.Part);
                state.EditFurnitureGroup = false;
                state.ActiveTimelineTrack = TimelineController.ScenePartLane;
                state.ClearTimelineKeySelection();
            }
        }
        if (pressed)
        {
            partPress = eligible && !occupied && entry != null && (entry.ModelParts != null || entry.Kind == SceneObjectKind.Furniture)
                ? new(entry, currentPart, controller.DirectorCurrentTime, mouse, frame) : null;
            return;
        }
        if (partPress is not { } press) return;
        if (occupied || !Matches(press) || press.Frame < frame - 1 ||
            Vector2.DistanceSquared(mouse, press.Mouse) > MathF.Pow(ImGui.GetIO().MouseDragThreshold, 2))
        {
            partPress = null;
            return;
        }
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left)) { partPress = press with { Frame = frame }; return; }
        partPress = null;
        if (!ImGui.IsMouseReleased(ImGuiMouseButton.Left) || SceneCamera.Addresses.ScreenPointToRay.Value == 0 ||
            GameDataProvider.Instance is not { } data) return;
        var parts = controller.ViewportPartPlacements(press.Owner.Id);
        if (parts.Count == 0) return;
        var ray = camera->ScreenPointToRay(press.Mouse - viewport);
        Vector3 origin = ray.Origin, direction = ray.Direction;
        if (!float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < .00001f) return;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(data.WorldIndexToken);
        var token = lifetime.Token;
        var task = Task.Run(() => WorldModelThumbnail.PickPartAsync(data, parts, origin, Vector3.Normalize(direction), token), token);
        _ = task.ContinueWith(failed => SceneObjectLog.Debug($"Picking an assembly mesh failed: {failed.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        partPick = (press, task, lifetime);
    }
}
