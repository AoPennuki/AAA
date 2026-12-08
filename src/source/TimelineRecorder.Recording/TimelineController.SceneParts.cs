#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;

public sealed partial class TimelineController
{
    internal const string ScenePartLane = "scene-part";
    private static readonly IReadOnlyDictionary<string, SceneObjectFrame> NoPartFrames =
        new Dictionary<string, SceneObjectFrame>();
    private (string Owner, string Part, SceneObjectFrame Frame)? partDraft;
    internal SceneObjectPart? SelectedScenePart { get; private set; }

    internal IReadOnlyList<SceneObjectPart> SceneAssemblyParts(SceneObjectEntry entry)
    {
        if (sceneObjectDriver?.GetParts(entry.Id) is { Count: > 0 } native) return native;
        return entry.ModelParts?.Select((part, index) => SceneObjectPart.Layout(index, part.Path, part.Position)).ToArray() ?? [];
    }

    internal IReadOnlyList<ScenePartPlacement> ViewportPartPlacements(string entryId, string? partId = null) =>
        CanEditViewportSceneObject(entryId) && SelectedSceneObject is { } entry && !IsRoomSceneReplica(entry)
            ? sceneObjectDriver?.GetPartPlacements(entryId, partId) ?? [] : [];

    internal bool TryGetViewportScenePart(string owner, string part, out ScenePartPlacement placement)
    {
        placement = default;
        if (SelectedScenePart?.Id != part || ViewportPartPlacements(owner, part) is not [var resolved] ||
            resolved.Part.Id != part) return false;
        placement = resolved;
        return true;
    }

    internal bool TryEditViewportScenePart(string owner, string part, Vector3 position, Quaternion rotation, bool beginEdit)
    {
        if (!TryGetViewportScenePart(owner, part, out var placement)) return false;
        var frame = ScenePartEditorFrame().Clone();
        var value = frame.Value;
        if (!placement.TryGetOffset(position, rotation, ref value)) return false;
        frame.Value = value;
        if (!frame.Normalize()) return false;
        SetScenePartKey(frame, beginEdit);
        return true;
    }

    internal void SelectScenePart(SceneObjectPart? part)
    {
        if (SelectedScenePart?.Id == part?.Id) return;
        bool restore = partDraft != null;
        SelectedScenePart = part;
        partDraft = null;
        if (restore && SelectedSceneObject is { } entry)
            EvaluateSceneAssemblyParts(entry, SceneOutputTime);
    }

    internal IReadOnlyList<SceneObjectFrame> SelectedScenePartKeys =>
        SelectedScenePart is { } part && SelectedSceneObject?.PartTracks?.GetValueOrDefault(part.Id) is { } frames
            ? frames : [];

    internal SceneObjectFrame ScenePartEditorFrame()
    {
        if (!IsDirectorPlaying && partDraft is { } draft && draft.Owner == SelectedSceneObjectId &&
            draft.Part == SelectedScenePart?.Id && draft.Frame.Time == DirectorCurrentTime) return draft.Frame;
        return SceneObjectEntry.SampleFrames(SelectedScenePartKeys, DirectorCurrentTime);
    }

    internal void PreviewScenePart(SceneObjectFrame frame)
    {
        if (SelectedSceneObject is not { } entry || SelectedScenePart is not { } part ||
            IsDirectorPlaying || IsRoomSceneReplica(entry) || !frame.Normalize()) return;
        frame.Time = DirectorCurrentTime;
        partDraft = (entry.Id, part.Id, frame);
        if (SceneOutputTime == DirectorCurrentTime)
            EvaluateSceneAssemblyParts(entry, DirectorCurrentTime, preview: true);
    }

    internal void AddScenePartKey()
    {
        var frame = ScenePartEditorFrame().Clone();
        SetScenePartKey(frame, beginEdit: true);
    }

    internal void SetScenePartKey(SceneObjectFrame frame, bool beginEdit)
    {
        if (SelectedSceneObject is not { } entry || SelectedScenePart is not { } part ||
            IsDirectorPlaying || IsRoomSceneReplica(entry) || !frame.Normalize()) return;
        if (beginEdit) BeginSceneFrameEdit(entry, draftOnly: false);
        var keys = GetOrCreatePartKeys(entry, part.Id);
        var existing = keys.FindLast(key => key.Time == DirectorCurrentTime);
        frame.Id = existing?.Id ?? NewKeyframeId();
        frame.Time = DirectorCurrentTime;
        if (existing != null) keys.Remove(existing);
        keys.Add(frame);
        partDraft = null;
        entry.Normalize();
        EvaluateSceneAssemblyParts(entry, SceneOutputTime);
    }

    internal void ClearSelectedScenePartTrack()
    {
        if (SelectedSceneObject is not { } entry || SelectedScenePart is not { } part ||
            IsRoomSceneReplica(entry) || entry.PartTracks?.GetValueOrDefault(part.Id) is not { } keys) return;
        DeleteTimelineKeyframes(keys.Select(key => SceneKeyToken(entry.Id, ScenePartLane, key.Id)).ToHashSet(StringComparer.Ordinal));
        partDraft = null;
        EvaluateSceneAssemblyParts(entry, SceneOutputTime);
    }

    private static int RemoveScenePartKeys(SceneObjectEntry entry, HashSet<string> ids)
    {
        if (entry.PartTracks is not { } tracks) return 0;
        int removed = 0;
        foreach (var (part, frames) in tracks.ToArray())
        {
            removed += frames.RemoveAll(key => ids.Contains(SceneKeyToken(entry.Id, ScenePartLane, key.Id)));
            if (frames.Count == 0) tracks.Remove(part);
        }
        if (tracks.Count == 0) entry.PartTracks = null;
        return removed;
    }

    private static List<SceneObjectFrame> GetOrCreatePartKeys(SceneObjectEntry entry, string part)
    {
        var tracks = entry.PartTracks ??= new(StringComparer.Ordinal);
        if (!tracks.TryGetValue(part, out var keys)) tracks.Add(part, keys = []);
        return keys;
    }

    private void EvaluateSceneAssemblyParts(SceneObjectEntry entry, float time, bool preview = false)
    {
        if (sceneObjectDriver == null || entry.ModelParts == null && entry.Kind != SceneObjectKind.Furniture) return;
        if (entry.PartTracks == null && partDraft?.Owner != entry.Id)
        {
            sceneObjectDriver.ApplyParts(entry.Id, NoPartFrames);
            return;
        }

        var frames = new Dictionary<string, SceneObjectFrame>(StringComparer.Ordinal);
        if (entry.PartTracks is { } tracks && !entry.DisabledTracks.Contains(ScenePartLane))
            foreach (var (part, track) in tracks)
                frames.Add(part, SceneObjectEntry.SampleFrames(track, time));
        if (preview && !IsDirectorPlaying && partDraft is { } draft && draft.Owner == entry.Id &&
            draft.Part == SelectedScenePart?.Id && draft.Frame.Time == time)
            frames[draft.Part] = draft.Frame;
        sceneObjectDriver.ApplyParts(entry.Id, frames);
    }
}
