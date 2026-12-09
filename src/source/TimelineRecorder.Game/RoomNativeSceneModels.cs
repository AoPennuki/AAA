#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// The room uses the native layout identity to avoid duplicating its own map. Only
// AAA-owned visual copies are removed, including when the active layout changes.
internal sealed class RoomNativeSceneModels(ISceneObjectDriver scene, Func<string, bool> hasResource)
{
    internal const int Capacity = 24;
    private (Guid Visit, nint Layout)? targetScope;
    private (Guid Visit, NativeSceneModelFrame Frame)? baseline;
    private readonly Dictionary<NativeSceneModelKey, (string Id, string Path)> owned = [];
    private readonly Dictionary<NativeSceneModelKey, long> retryAfter = [];

    internal NativeSceneModel[]? Capture(Guid visit, NativeSceneModelFrame? frame)
    {
        if (frame == null) return null;
        if (baseline is not { } initial || initial.Visit != visit || initial.Frame.Layout != frame.Layout)
        {
            baseline = (visit, frame);
            return [];
        }
        return frame.Models.Values.Where(model => model.Visible &&
            (model.Key.Part == 0 || !frame.IncompleteGroups.Contains((model.Key.Layer, model.Key.Instance))) &&
            (initial.Frame.Models.TryGetValue(model.Key, out var original)
                ? original != model : !initial.Frame.MayContain(model.Key)))
            .OrderBy(model => model.Key.Layer).ThenBy(model => model.Key.Instance).ThenBy(model => model.Key.Part)
            .Take(Capacity).ToArray();
    }

    internal void Apply(Guid? visit, NativeSceneModel[]? models, NativeSceneModelFrame? local, long now)
    {
        if (visit == null || models == null || local == null)
        {
            Clear();
            return;
        }
        var scope = (visit.Value, local.Layout);
        if (targetScope != scope)
        {
            Clear();
            targetScope = scope;
        }

        var desired = models.Where(model => model.Visible && !local.MayContain(model.Key))
            .ToDictionary(model => model.Key);
        foreach (var (key, handle) in owned.ToArray())
            if (!desired.TryGetValue(key, out var sample) || sample.Path != handle.Path || !scene.Contains(handle.Id))
            {
                scene.Remove(handle.Id);
                owned.Remove(key);
            }
        foreach (var key in retryAfter.Keys.Where(key => !desired.ContainsKey(key)).ToArray())
            retryAfter.Remove(key);

        int remainingStarts = 2;
        foreach (var (key, model) in desired)
        {
            var frame = model.Frame(0);
            if (owned.TryGetValue(key, out var handle))
                scene.TryApply(handle.Id, frame);
            else if (remainingStarts > 0 && now >= retryAfter.GetValueOrDefault(key))
            {
                retryAfter[key] = now + 500;
                if (!hasResource(model.Path)) continue;
                var entry = new SceneObjectEntry { Kind = SceneObjectKind.Model, Path = model.Path, Initial = frame };
                --remainingStarts;
                var status = scene.Create(entry);
                if (status == SceneObjectCreateResult.Started) owned.Add(key, (entry.Id, model.Path));
                else if (scene.Contains(entry.Id)) scene.Remove(entry.Id);
            }
        }
    }

    private void Clear()
    {
        foreach (var handle in owned.Values) scene.Remove(handle.Id);
        owned.Clear();
        retryAfter.Clear();
        targetScope = null;
    }
}
