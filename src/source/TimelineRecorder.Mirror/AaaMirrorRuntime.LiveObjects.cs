#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private sealed record LiveObject(string WireId, SceneObjectEntry Entry)
    {
        internal SceneObjectFrame? Captured;
        internal SceneObjectFrame? Shown;
        internal Dictionary<string, JsonElement> Pending { get; } = new(StringComparer.Ordinal);
        internal Task<MirrorWriteResult>? Write;
        internal string? SubmittedChannel;
        internal JsonElement SubmittedValue;
        internal long ConfirmedRevision;
        internal bool Removing;
        internal JsonElement? Metadata;
    }

    private readonly Dictionary<string, LiveObject> objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> ownedObjectIds = new(StringComparer.Ordinal);
    private long nextObjectPass;

    private readonly HashSet<string> pausedObjects = new(StringComparer.Ordinal);

    internal void SetObjectSharing(string id, bool enabled) => commands.Enqueue(() =>
    {
        if (room == null || !editor.SceneObjects.Any(entry => entry.Id == id && !editor.IsRoomSceneReplica(entry))) return;
        if (enabled)
        {
            pausedObjects.Remove(id);
            return;
        }
        pausedObjects.Add(id);
        if (objects.TryGetValue(id, out var local)) local.Removing = true;
    });

    private void DiscoverLocalObjects(AaaMirrorRoomSession session)
    {
        foreach (var entry in editor.SceneObjects)
        {
            if (editor.IsRoomSceneReplica(entry) || editor.IsRetainedRoomSceneObject(entry) ||
                pausedObjects.Contains(entry.Id) || objects.ContainsKey(entry.Id)) continue;
            if (!ownedObjectIds.TryGetValue(entry.Id, out var id))
                ownedObjectIds.Add(entry.Id, id = "live-" + Guid.NewGuid().ToString("N"));
            objects.Add(entry.Id, new(id, entry));
            session.OwnLiveObject(id);
        }
    }

    private bool EditObjectFrame(SceneObjectEntry entry, SceneObjectFrame frame)
    {
        if (room == null || editor.IsRetainedRoomSceneObject(entry)) return false;
        if (!objects.TryGetValue(entry.Id, out var state))
        {
            if (!editor.IsLiveSceneMirror(entry)) return false;
            objects.Add(entry.Id, state = new(entry.Id, entry));
        }
        if (state.Removing) return false;
        foreach (var (channel, value) in AaaSharedScene.LiveDelta(editor.SceneObjectEditorFrame(entry), frame))
            state.Pending[channel] = value;
        state.Shown = frame.Clone();
        editor.ApplyRoomSceneFrame(entry, state.Shown);
        return true;
    }

    private void AdvanceObjects(string? layout)
    {
        var session = room!;
        var replica = session.Receiver.View;
        editor.EditRoomSceneFrame = EditObjectFrame;
        long now = Environment.TickCount64;
        if (now < nextObjectPass) return;
        nextObjectPass = now + 75;
        if (layout != null) DiscoverLocalObjects(session);

        foreach (var (localId, state) in objects.ToArray())
        {
            bool owns = localId != state.WireId;
            var entry = editor.SceneObjects.FirstOrDefault(e => e.Id == localId);
            var key = AaaSharedScene.Key(state.WireId);
            if (state.Write == null && state.ConfirmedRevision > replica.Revision) continue;
            if (state.Write is { IsCompleted: true } completed)
            {
                state.Write = null;
                if (completed.IsCompletedSuccessfully && completed.Result.Accepted)
                {
                    state.ConfirmedRevision = completed.Result.ProjectRevision ?? 0;
                    if (state.SubmittedChannel == null && !state.Removing) state.Metadata = state.SubmittedValue;
                }
                else
                {
                    Observe(completed);
                    state.ConfirmedRevision = 0;
                    if (state.SubmittedChannel == null)
                        actorNotice = "物体同步等待更新";
                }
                if (state.SubmittedChannel is { } channel && state.Pending.TryGetValue(channel, out var pending) &&
                    JsonElement.DeepEquals(pending, state.SubmittedValue))
                    state.Pending.Remove(channel);
            }
            if (state.Write != null) continue;
            if (!owns && (entry == null || !editor.IsLiveSceneMirror(entry))) { objects.Remove(localId); continue; }
            if (owns && (state.Removing || entry == null))
            {
                state.Removing = true;
                if (replica.Project.ContainsKey(key))
                {
                    SubmitObject(key, replica.ProjectRevisions.GetValueOrDefault(key), null, null);
                }
                else if (state.ConfirmedRevision == 0 || replica.Revision >= state.ConfirmedRevision)
                {
                    if (entry != null)
                    {
                        editor.RetainRoomSceneFrame(entry);
                        editor.ApplyRoomSceneFrame(entry, null);
                    }
                    else ownedObjectIds.Remove(localId);
                    objects.Remove(localId);
                }
                continue;
            }
            if (layout == null || entry == null) continue;

            if (owns)
            {
                JsonElement data;
                try { data = session.EncodeLiveObject(entry, state.WireId, layout); }
                catch (Exception error) when (error is InvalidOperationException or System.IO.InvalidDataException)
                {
                    actorNotice = "物体等待可用资源或演员绑定";
                    continue;
                }
                var current = AaaSharedScene.Decode(data, state.WireId);
                if (state.Captured != null)
                    foreach (var (channel, value) in AaaSharedScene.LiveDelta(state.Captured, current.Entry.Initial))
                        state.Pending.TryAdd(channel, value);
                state.Captured = current.Entry.Initial;
                if (state.Metadata is not { } metadata || !SameMetadata(metadata, data))
                {
                    SubmitObject(key, replica.ProjectRevisions.GetValueOrDefault(key), data, null);
                    continue;
                }
            }
            if (!replica.Project.TryGetValue(key, out var confirmed)) continue;
            if (state.ConfirmedRevision > replica.Revision) continue;
            var update = AaaSharedScene.Decode(confirmed, state.WireId);
            if (update.LayoutId != layout) continue;
            var displayed = AaaSharedScene.MergeLiveFrame(update.Entry.Initial, state.WireId, replica, state.Pending);
            if (state.Shown == null || state.Shown.LightSettings != displayed.LightSettings ||
                AaaSharedScene.LiveDelta(state.Shown, displayed).Count != 0)
            {
                state.Shown = displayed;
                editor.ApplyRoomSceneFrame(entry, displayed);
            }

            if (state.Pending.FirstOrDefault() is { Key: { } pendingChannel, Value: var payload })
            {
                var channelKey = AaaSharedScene.LiveKey(state.WireId, pendingChannel);
                SubmitObject(channelKey, replica.ProjectRevisions.GetValueOrDefault(channelKey), payload, pendingChannel);
            }

            void SubmitObject(string wireKey, long revision, JsonElement? payload, string? channel)
            {
                state.SubmittedChannel = channel;
                state.SubmittedValue = payload.GetValueOrDefault();
                state.Write = channel != null
                    ? session.SendLiveChannelAsync(wireKey, revision, payload!.Value, stop!.Token)
                    : session.SendLiveObjectAsync(state.WireId, revision, payload, stop!.Token);
            }
        }
    }

    private static bool SameMetadata(JsonElement first, JsonElement second)
    {
        foreach (string name in new[] { "LayoutId", "CasterRole", "TargetRole" })
            if (!JsonElement.DeepEquals(first.GetProperty(name), second.GetProperty(name))) return false;
        var entry = first.GetProperty("Entry");
        var next = second.GetProperty("Entry");
        bool firstHasLightSettings = entry.GetProperty("Initial").TryGetProperty("LightSettings", out var firstLightSettings);
        bool nextHasLightSettings = next.GetProperty("Initial").TryGetProperty("LightSettings", out var nextLightSettings);
        if (firstHasLightSettings != nextHasLightSettings ||
            firstHasLightSettings && !JsonElement.DeepEquals(firstLightSettings, nextLightSettings)) return false;
        return entry.EnumerateObject().Count() == next.EnumerateObject().Count() &&
            entry.EnumerateObject().Where(p => p.Name != "Initial").All(p =>
                next.TryGetProperty(p.Name, out var value) && JsonElement.DeepEquals(p.Value, value));
    }

    private SharedObjectView[] ObjectSnapshot()
    {
        if (room == null) return [];
        return editor.SceneObjects.Where(entry => !editor.IsRetainedRoomSceneObject(entry)).Select(entry => editor.IsRoomSceneReplica(entry)
            ? new SharedObjectView(entry.Id, entry.Name, false)
            : new SharedObjectView(entry.Id, entry.Name, true, pausedObjects.Contains(entry.Id),
                objects.TryGetValue(entry.Id, out var state) && !state.Removing && state.Metadata.HasValue)).ToArray();
    }

    private void ClearLiveObjects()
    {
        editor.EditRoomSceneFrame = null;
        foreach (var (id, state) in objects)
        {
            if (state.Write != null) Observe(state.Write);
            if (id != state.WireId && editor.SceneObjects.FirstOrDefault(entry => entry.Id == id) is { } entry)
            {
                editor.RetainRoomSceneFrame(entry);
                editor.ApplyRoomSceneFrame(entry, null);
            }
        }
        objects.Clear();
        ownedObjectIds.Clear();
        pausedObjects.Clear(); nextObjectPass = 0;
    }
}
