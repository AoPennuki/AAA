#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    private enum FurnitureCommand { None, Copy, Paste, Clear }
    private int furnitureCommand;
    private bool furnitureSceneLoading;
    private HousingFurnitureCapture.Item[] furnitureBlueprint = [];
    private PendingFurniturePaste? pendingFurniturePaste;
    internal delegate IReadOnlyList<HousingFurnitureCapture.Item> IndoorFurnitureReader(out int omitted);
    private sealed class PendingFurniturePaste(SceneObjectEntry[] entries, ISceneObjectDriver driver)
    {
        internal SceneObjectEntry[] Entries { get; } = entries;
        internal ISceneObjectDriver Driver { get; } = driver;
        internal int Created;
        internal ActiveSceneCue? Retry;
    }

    internal string FurnitureCopyStatus { get; private set; } = "";
    internal string? LastPastedFurnitureId { get; private set; }
    internal int FurnitureBlueprintCount => furnitureBlueprint.Length;
    internal bool IsPastingFurniture => pendingFurniturePaste != null;
    internal bool IsFurnitureSceneReady => !furnitureSceneLoading && sceneObjectDriver is { IsAvailable: true } &&
        !IsDirectorPlaying && !IsCameraPlaying && !IsActorPlaying && !IsActorWorkspacePlaying;
    private sealed record FurnitureGroupHistory(SceneFrameEditorHistory[] Members) : EditorUndoSnapshot;

    internal void RequestIndoorFurnitureCopy() => Interlocked.Exchange(ref furnitureCommand, (int)FurnitureCommand.Copy);
    internal void RequestIndoorFurniturePaste() => Interlocked.Exchange(ref furnitureCommand, (int)FurnitureCommand.Paste);
    internal void RequestClearFurnitureBlueprint() => Interlocked.Exchange(ref furnitureCommand, (int)FurnitureCommand.Clear);

    internal void UpdateIndoorFurnitureCopy(bool loading, IndoorFurnitureReader? read = null)
    {
        furnitureSceneLoading = loading;
        var command = (FurnitureCommand)Interlocked.Exchange(ref furnitureCommand, (int)FurnitureCommand.None);
        if (pendingFurniturePaste != null && (!IsFurnitureSceneReady || sceneObjectDriver != pendingFurniturePaste.Driver))
            CancelFurniturePaste("场景状态已变化，已取消粘贴。暂存布局仍可使用。");
        if (pendingFurniturePaste != null && command != FurnitureCommand.None) return;
        switch (command)
        {
            case FurnitureCommand.Copy: CaptureFurnitureBlueprint(read ?? HousingFurnitureCapture.ReadIndoor); break;
            case FurnitureCommand.Paste: BeginFurniturePaste(); break;
            case FurnitureCommand.Clear:
                furnitureBlueprint = [];
                FurnitureCopyStatus = "已清除暂存的家具布局。";
                break;
        }
        if (pendingFurniturePaste is { } paste) AdvanceFurniturePaste(paste);
    }

    private void CaptureFurnitureBlueprint(IndoorFurnitureReader read)
    {
        if (!IsFurnitureSceneReady)
        {
            FurnitureCopyStatus = "当前无法复制房间家具，请在房间加载完成后尝试。";
            return;
        }
        FurnitureCopyStatus = "读取房间家具失败。已有暂存保留。";
        var items = read(out int omitted);
        if (items.Count == 0)
        {
            FurnitureCopyStatus = $"没有可复制的室内家具。未识别 {omitted} 件。已有暂存保留。";
            return;
        }
        var center = items.Aggregate(Vector3.Zero, (sum, item) => sum + item.Position) / items.Count;
        var blueprint = new HousingFurnitureCapture.Item[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var relative = item.Position - center;
            if (string.IsNullOrWhiteSpace(item.Path) || item.Path.Contains('\0') ||
                !item.Path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) ||
                !ActorRootKeyframe.IsFinitePosition(relative) || !ActorRootKeyframe.IsValidRotation(item.Rotation))
            {
                FurnitureCopyStatus = "家具资源或变换无效。已有暂存保留。";
                return;
            }
            blueprint[i] = item with { Position = relative };
        }
        furnitureBlueprint = blueprint;
        FurnitureCopyStatus = $"已暂存 {blueprint.Length} 件家具，未识别 {omitted} 件。前往目标地点后点击粘贴。";
    }

    private void BeginFurniturePaste()
    {
        if (furnitureBlueprint.Length == 0)
        {
            FurnitureCopyStatus = "请先复制房间家具。";
            return;
        }
        if (!IsFurnitureSceneReady || sceneObjectDriver is not { Anchor: { } destination } driver ||
            !ActorRootKeyframe.IsFinitePosition(destination))
        {
            FurnitureCopyStatus = "当前无法粘贴。请停止播放并等待场景和本地角色加载完成。";
            return;
        }

        string group = Guid.NewGuid().ToString("N");
        var staged = new SceneObjectEntry[furnitureBlueprint.Length];
        for (int i = 0; i < staged.Length; i++)
        {
            var item = furnitureBlueprint[i];
            var entry = new SceneObjectEntry
            {
                Kind = SceneObjectKind.Furniture,
                Name = item.Name,
                Path = item.Path,
                FurnitureGroupId = group,
            };
            var transform = entry.Initial.Value;
            transform.Position = destination + item.Position;
            transform.Rotation = item.Rotation;
            entry.Initial.Value = transform;
            if (!entry.Initial.Normalize())
            {
                FurnitureCopyStatus = "目标位置或家具变换无效，无法粘贴。";
                return;
            }
            staged[i] = entry;
        }
        pendingFurniturePaste = new(staged, driver);
    }

    private void AdvanceFurniturePaste(PendingFurniturePaste paste)
    {
        try
        {
            for (int remaining = 8; remaining > 0 && paste.Created < paste.Entries.Length; remaining--)
            {
                if (paste.Retry is { } waiting && !CanRetrySceneObject(waiting)) return;
                var entry = paste.Entries[paste.Created];
                entry.Initial.Visible = false;
                var result = paste.Driver.Create(entry);
                entry.Initial.Visible = true;
                int attempts = (paste.Retry?.Attempts ?? 0) + 1;
                if (result == SceneObjectCreateResult.Waiting && attempts < MaxSceneCreateAttempts)
                {
                    paste.Retry = AfterSceneCreate("always", attempts, result, paste.Driver.Status);
                    break;
                }
                if (result != SceneObjectCreateResult.Started || !paste.Driver.Contains(entry.Id))
                {
                    CancelFurniturePaste($"无法粘贴「{entry.Name}」。{paste.Driver.Status} 整组已撤回，暂存布局仍可使用。");
                    return;
                }
                paste.Created++;
                paste.Retry = null;
            }
            if (paste.Created < paste.Entries.Length)
            {
                FurnitureCopyStatus = $"正在加载家具组 {paste.Created}/{paste.Entries.Length}。";
                return;
            }
            foreach (var entry in paste.Entries)
                if (!paste.Driver.TryApply(entry.Id, entry.Initial))
                {
                    CancelFurniturePaste($"无法显示「{entry.Name}」。整组已撤回，暂存布局仍可使用。");
                    return;
                }
        }
        catch
        {
            CancelFurniturePaste("粘贴失败，整组已撤回。暂存布局仍可使用。");
            throw;
        }

        PushSceneTransferHistory(paste.Entries);
        sceneObjects.AddRange(paste.Entries);
        foreach (var entry in paste.Entries)
            sceneActiveCues[entry.Id] = AfterSceneCreate("always", 1, SceneObjectCreateResult.Started, null);
        pendingFurniturePaste = null;
        LastPastedFurnitureId = paste.Entries[0].Id;
        SelectSceneObject(LastPastedFurnitureId);
        FurnitureCopyStatus = $"已在当前位置粘贴 {paste.Entries.Length} 件家具，可整体调整位置和旋转。";
    }

    private void CancelFurniturePaste(string message)
    {
        if (pendingFurniturePaste is not { } paste) return;
        pendingFurniturePaste = null;
        FurnitureCopyStatus = message;
        foreach (var entry in paste.Entries)
            if (paste.Driver.Contains(entry.Id)) paste.Driver.Remove(entry.Id);
    }

    private void CancelFurniturePasteForSceneChange()
    {
        furnitureSceneLoading = true;
        Interlocked.CompareExchange(ref furnitureCommand, (int)FurnitureCommand.None, (int)FurnitureCommand.Paste);
        CancelFurniturePaste("场景已切换，已取消粘贴。暂存布局仍可使用。");
    }

    internal Vector3 FurnitureGroupCenter(string group)
    {
        var sum = Vector3.Zero;
        int count = 0;
        foreach (var entry in sceneObjects)
        {
            if (entry.FurnitureGroupId != group) continue;
            sum += entry.Initial.Value.Position;
            count++;
        }
        return count == 0 ? Vector3.Zero : sum / count;
    }

    internal bool CanEditViewportFurnitureGroup(string group) =>
        SelectedSceneObject?.FurnitureGroupId == group && !IsDirectorPlaying &&
        SceneOutputTime == DirectorCurrentTime && sceneObjectDriver?.IsAvailable == true;

    internal bool MoveFurnitureGroup(string group, Vector3 center, bool beginEdit) =>
        TransformFurnitureGroup(group, center, Quaternion.Identity, beginEdit);

    internal bool TryEditViewportFurnitureGroup(string group, Vector3 center, Quaternion rotation,
        Matrix4x4 previous, bool beginEdit) =>
        CanEditViewportFurnitureGroup(group) &&
        Matrix4x4.Decompose(previous, out _, out var previousRotation, out _) &&
        TransformFurnitureGroup(group, center, rotation * Quaternion.Inverse(previousRotation), beginEdit);

    private bool TransformFurnitureGroup(string group, Vector3 center, Quaternion rotation, bool beginEdit)
    {
        if (IsDirectorPlaying || !ActorRootKeyframe.IsFinitePosition(center) ||
            !ActorRootKeyframe.IsValidRotation(rotation)) return false;
        var members = sceneObjects.Where(entry => entry.FurnitureGroupId == group).ToArray();
        if (members.Length == 0) return false;
        var origin = members.Aggregate(Vector3.Zero, (sum, entry) => sum + entry.Initial.Value.Position) / members.Length;
        rotation = Quaternion.Normalize(rotation);
        if (rotation.W < 0) rotation = Quaternion.Negate(rotation);
        bool rotates = rotation != Quaternion.Identity;
        var offset = center - origin;
        if (!rotates && offset == Vector3.Zero) return false;

        var draft = SelectedSceneObject?.FurnitureGroupId == group ? sceneFrameDraft : null;
        foreach (var frame in Frames())
        {
            if (!ActorRootKeyframe.IsFinitePosition(Position(frame)) ||
                (rotates && !ActorRootKeyframe.IsValidRotation(frame.Value.Rotation))) return false;
        }
        if (beginEdit)
            PushEditorUndoSnapshot(new FurnitureGroupHistory(members.Select(entry => CaptureSceneFrameEdit(entry, draftOnly: false)).ToArray()),
                clearRedo: true);
        foreach (var frame in Frames())
        {
            var value = frame.Value;
            value.Position = Position(frame);
            if (rotates) value.Rotation = Quaternion.Normalize(rotation * value.Rotation);
            frame.Value = value;
        }
        foreach (var entry in members)
            if (sceneObjectDriver?.Contains(entry.Id) == true) EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
        return true;

        Vector3 Position(SceneObjectFrame frame) => rotates
            ? center + Vector3.Transform(frame.Value.Position - origin, rotation) : frame.Value.Position + offset;

        IEnumerable<SceneObjectFrame> Frames()
        {
            foreach (var entry in members)
            {
                yield return entry.Initial;
                foreach (var key in entry.Keys) yield return key;
            }
            if (draft != null) yield return draft;
        }
    }
}
