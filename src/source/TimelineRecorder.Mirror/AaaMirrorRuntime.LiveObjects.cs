#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private sealed class LiveObject(string wireId, bool source)
    {
        internal string WireId { get; } = wireId;
        internal bool Source = source;
        internal AaaSceneObjectUpdate? LastSample;
        internal JsonElement SampleData;
        internal SceneObjectFrame? SampleFrame;
        internal SceneObjectFrame? Captured;
        internal SceneObjectFrame? Shown;
        internal SceneObjectFrame? Confirmed;
        internal Dictionary<string, JsonElement> Pending { get; } = new(StringComparer.Ordinal);
        internal Task<MirrorWriteResult>? Write;
        internal string? SubmittedChannel;
        internal JsonElement SubmittedValue;
        internal long ConfirmedRevision;
        internal long NameRevision;
        internal IReadOnlyDictionary<string, JsonElement>? LastAwayProject;
        internal bool Removing;
        internal bool DeleteRequested;
        internal JsonElement? Metadata;
        internal JsonElement SubmittedMetadata;
        internal AaaSceneObjectUpdate? StoredPlacement;
        internal long StoredPlacementRevision = -1;
        internal bool InlineLayoutChanged;
        internal JsonElement? RejectedMetadata;
        internal string? InlineLayoutError;
        internal SceneObjectEntry? SentTrack;
        internal SceneObjectEntry? SubmittedTrack;
        internal string? TrackLayout;
        internal SceneObjectEntry? ConfirmedTrack;
        internal Task<MirrorWriteResult>? TrackWrite;
        internal long TrackRevision;
        internal long NextTrackCheck;
        internal FlatRoomMember? Member;
    }

    private readonly Dictionary<string, LiveObject> objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> ownedObjectIds = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> deletedByThisBuilder = [];
    private string? objectRoom;
    private long nextObjectPass;

    private readonly HashSet<string> pausedObjects = new(StringComparer.Ordinal);

    private void OpenLiveObjectRoom(AaaMirrorRoomSession session)
    {
        if (!StringComparer.Ordinal.Equals(objectRoom, session.Member.RoomCode))
        {
            ownedObjectIds.Clear();
            deletedByThisBuilder.Clear();
            editor.BeginNewPlacementRoom();
            objectRoom = session.Member.RoomCode;
        }
        editor.RoomNamesOwnerOnly = !session.SupportsSceneAssemblies;
        editor.EditRoomSceneName = (entry, name) =>
        {
            if (!session.SupportsSceneAssemblies || EditableObject(entry) is not { } state) return false;
            state.Pending["name"] = JsonSerializer.SerializeToElement(new { value = name });
            return true;
        };
        editor.NotifyRoomSceneDeletion = entry =>
        {
            if (initializingRoomArea || entry.SharedPlacementId is not { } placement) return;
            if (!objects.TryGetValue(entry.Id, out var local) || !local.Source)
            {
                if (session.Host == null || !session.Receiver.View.RetainedPlacements.Contains(placement)) return;
                objects[entry.Id] = local = new("live-" + placement.ToString("N"), source: true);
            }
            local.DeleteRequested = true;
            local.Removing = true;
            deletedByThisBuilder.Add(placement);
        };
        editor.ReadConfirmedRoomSceneFrame = entry =>
            objects.TryGetValue(entry.Id, out var state) && state.Source ? ConfirmedEditorFrame(state, entry) : null;
        if (session.SupportsSceneObjectTracks)
            editor.ReadConfirmedRoomSceneTrack = id =>
                objects.TryGetValue(id, out var state) && state.Source ? LatestConfirmedTrack(state) : null;
        else
            editor.ReadConfirmedInlineLayout = id =>
                objects.TryGetValue(id, out var state) && state.Source ? LatestInlineLayout(state, session.Receiver.View) : null;
        // Claim the prior IDs before the first scene snapshot can install replicas.
        DiscoverLocalObjects(session);
    }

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

    private static Guid PlacementIdentity(SceneObjectEntry entry)
    {
        if (entry.SharedPlacementId is { } saved && saved != Guid.Empty) return saved;
        var id = entry.Id.AsSpan();
        if (id.StartsWith("live-", StringComparison.Ordinal)) id = id[5..];
        return Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty ? parsed : Guid.NewGuid();
    }

    private void DiscoverLocalObjects(AaaMirrorRoomSession session)
    {
        Dictionary<string, string>? rowsByWire = null;
        foreach (var entry in editor.SceneObjects)
        {
            if (entry.IsAssembly && !session.SupportsSceneAssemblies || editor.IsRoomSceneReplica(entry) || editor.IsRetainedRoomSceneObject(entry) || editor.IsWaitingRoomPlacement(entry.Id) ||
                pausedObjects.Contains(entry.Id) || objects.ContainsKey(entry.Id) || !editor.IsSceneObjectInCurrentLayout(entry)) continue;
            if (!ownedObjectIds.TryGetValue(entry.Id, out var id))
            {
                // Projects saved by either builder must seed the same relay record.
                id = "live-" + PlacementIdentity(entry).ToString("N");
                rowsByWire ??= ownedObjectIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
                if (rowsByWire.TryGetValue(id, out var priorId))
                {
                    if (editor.SceneObjects.Any(item => item.Id == priorId)) id = "live-" + Guid.NewGuid().ToString("N");
                    else
                    {
                        // The same saved placement may have a different editor row ID on the other builder's machine.
                        ownedObjectIds.Remove(priorId);
                        if (objects.Remove(priorId, out var priorState)) objects.Add(entry.Id, priorState);
                    }
                }
                ownedObjectIds.Add(entry.Id, id);
                rowsByWire[id] = entry.Id;
            }
            entry.SharedPlacementId = Guid.ParseExact(id.AsSpan(5), "N");
            if (objects.TryAdd(entry.Id, new(id, source: true))) session.OwnLiveObject(id);
        }
    }

    private LiveObject? EditableObject(SceneObjectEntry entry)
    {
        if (initializingRoomArea || room == null) return null;
        if (editor.IsRetainedRoomSceneObject(entry) &&
            (entry.SharedPlacementId is not { } placement || !room.Receiver.View.RetainedPlacements.Contains(placement))) return null;
        if (!objects.TryGetValue(entry.Id, out var state))
        {
            if (!editor.IsLiveSceneMirror(entry)) return null;
            var wireId = entry.SharedPlacementId is { } id ? "live-" + id.ToString("N") : entry.Id;
            objects.Add(entry.Id, state = new(wireId, source: false));
        }
        return state.Removing ? null : state;
    }

    private bool EditObjectFrame(SceneObjectEntry entry, SceneObjectFrame frame)
    {
        if (EditableObject(entry) is not { } state) return false;
        var before = editor.SceneObjectEditorFrame(entry);
        var after = frame;
        if (UsesWorldSpaceMember(entry))
        {
            GetFlatRoomMember(state, entry).Local = frame.Value;
            before = editor.RoomMemberWorldFrame(entry, before);
            after = editor.RoomMemberWorldFrame(entry, after);
        }
        foreach (var (channel, value) in AaaSharedScene.LiveDelta(before, after))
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
        if (now < nextObjectPass || !replica.Revision.HasValue) return;
        nextObjectPass = now + 75;
        if (layout != null) DiscoverLocalObjects(session);
        var rows = editor.SceneObjects.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var (localId, state) in objects.ToArray())
        {
            bool owns = state.Source;
            var entry = rows.GetValueOrDefault(localId);
            if (owns && entry != null && !entry.SharedPlacementId.HasValue)
                entry.SharedPlacementId = Guid.ParseExact(state.WireId.AsSpan(5), "N");
            var key = AaaSharedScene.Key(state.WireId);
            if (state.Write == null && state.ConfirmedRevision > replica.Revision) continue;
            if (state.Write is { IsCompleted: true } completed)
            {
                state.Write = null;
                if (completed.IsCompletedSuccessfully && completed.Result.Accepted)
                {
                    state.ConfirmedRevision = completed.Result.ProjectRevision ?? 0;
                    if (state.Member != null && IsTransformChannel(state.SubmittedChannel))
                        state.Member.Seen[state.SubmittedChannel!] = state.ConfirmedRevision;
                    if (!session.SupportsSceneObjectTracks && state.SubmittedChannel == null &&
                        state.SubmittedValue.ValueKind == JsonValueKind.Object && state.ConfirmedRevision > 0)
                        RememberPlacement(state, state.SubmittedValue, state.ConfirmedRevision);
                    if (state.SubmittedChannel == null && !state.Removing)
                    {
                        state.Metadata = state.SubmittedMetadata;
                        state.InlineLayoutChanged = false;
                    }
                }
                else
                {
                    Observe(completed);
                    state.ConfirmedRevision = 0;
                    if (state.SubmittedChannel == null)
                        actorNotice = "物体同步等待更新";
                }
                if (state.SubmittedChannel is { } channel && state.Pending.TryGetValue(channel, out var pending) &&
                    JsonElement.DeepEquals(pending, state.SubmittedValue) &&
                    !((channel == "name" || state.Member != null && IsTransformChannel(channel)) &&
                        completed.IsCompletedSuccessfully && completed.Result.Reason == "Project entry changed"))
                    state.Pending.Remove(channel);
            }
            if (state.Write != null) continue;
            bool hasWireValue = replica.Project.TryGetValue(key, out var wireValue);
            bool legacyDeleted = hasWireValue && AaaSharedScene.IsDeletion(wireValue);
            if (owns && entry?.SharedPlacementId is { } identity &&
                (replica.RemovedPlacements.ContainsKey(identity) || legacyDeleted) &&
                !deletedByThisBuilder.Contains(identity))
            {
                // An older saved archive was opened after the other builder deleted this placement.
                editor.RemoveConfirmedRoomPlacement(entry);
                ownedObjectIds.Remove(localId);
                objects.Remove(localId);
                continue;
            }
            if (owns && !state.DeleteRequested && state.Metadata.HasValue && entry?.SharedPlacementId is { } published &&
                !replica.RemovedPlacements.ContainsKey(published) && !legacyDeleted) deletedByThisBuilder.Remove(published);
            if (owns && entry != null && !state.Removing && state.Metadata == null && hasWireValue && !legacyDeleted)
            {
                // A saved or restored row already belongs to this room. Its current
                // metadata and transforms take priority over the local file.
                state.Source = false;
                state.Member = null;
                session.FollowExistingPlacement(state.WireId, entry);
                continue;
            }
            if (!owns && (entry == null || !editor.IsLiveSceneMirror(entry))) { objects.Remove(localId); continue; }
            if (owns && (state.Removing || entry == null))
            {
                state.Removing = true;
                if (hasWireValue && !legacyDeleted)
                {
                    var removal = state.DeleteRequested && !session.SupportsSceneAssemblies
                        ? (JsonElement?)AaaSharedScene.EncodeDeletion(wireValue, state.WireId) : null;
                    SubmitObject(key, replica.ProjectRevisions.GetValueOrDefault(key), removal, null);
                }
                else if (state.ConfirmedRevision == 0 || replica.Revision >= state.ConfirmedRevision)
                {
                    if (entry != null) editor.RetainOwnedRoomPlacement(entry);
                    else ownedObjectIds.Remove(localId);
                    objects.Remove(localId);
                }
                continue;
            }
            if (entry == null || owns && !editor.IsSceneObjectInCurrentLayout(entry)) continue;
            if (owns && state.Metadata is { } publishedEntry &&
                publishedEntry.GetProperty("LayoutId").GetString() != layout)
            {
                // Travel by a builder does not relocate a room placement. Continue to retain peer edits for saving.
                if (!ReferenceEquals(state.LastAwayProject, replica.Project) && state.ConfirmedRevision <= replica.Revision &&
                    replica.Project.TryGetValue(key, out var placed))
                {
                    ReadConfirmedPlacement(state, entry, AaaSharedScene.Decode(placed, state.WireId), replica);
                    state.LastAwayProject = replica.Project;
                }
                continue;
            }
            state.LastAwayProject = null;
            if (layout == null) continue;
            if (owns && state.Metadata.HasValue && replica.Project.ContainsKey(key) && session.SupportsSceneObjectTracks)
                AdvanceSceneObjectTrack(session, replica, state, entry, layout, now);

            if (owns)
            {
                try
                {
                    var sample = session.CaptureLiveObject(entry, state.WireId, layout, CaptureFlatMember(state, entry));
                    if (state.LastSample == null || !SameLiveSample(state.LastSample, sample))
                    {
                        var encoded = AaaSharedScene.Encode(sample.Entry, layout, sample.CasterRole, sample.TargetRole, sample.RequiresModelParts);
                        state.SampleFrame = AaaSharedScene.Decode(encoded, state.WireId).Entry.Initial;
                        state.SampleData = encoded;
                        state.LastSample = sample;
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.IO.InvalidDataException)
                {
                    actorNotice = "物体等待可用资源或演员绑定";
                    continue;
                }
                var data = state.SampleData;
                var frame = state.SampleFrame!;
                if (state.Captured != null && !ReferenceEquals(state.Captured, frame))
                {
                    foreach (var (channel, value) in AaaSharedScene.LiveDelta(state.Captured, frame))
                    {
                        if (state.Member != null && IsTransformChannel(channel)) state.Pending[channel] = value;
                        else state.Pending.TryAdd(channel, value);
                    }
                }
                // Flattened group members adjust their captured world transform after peer edits.
                state.Captured = state.Member == null ? frame : frame.Clone();
                if (!session.SupportsSceneObjectTracks && (entry.ModelParts != null || entry.PartTracks != null || state.SentTrack != null))
                    CheckInlineOriginalLayout(state, entry, now);
                if (state.Metadata is not { } metadata || !SameMetadata(metadata, data) || state.InlineLayoutChanged)
                {
                    var wire = (JsonElement?)data;
                    if (!session.SupportsSceneObjectTracks && state.SentTrack is { } original)
                    {
                        wire = InlinePlacement(state, original, data);
                    }
                    if (wire.HasValue)
                    {
                        state.SubmittedMetadata = data;
                        SubmitObject(key, replica.ProjectRevisions.GetValueOrDefault(key), wire, null);
                        continue;
                    }
                }
            }
            if (!replica.Project.TryGetValue(key, out var confirmed)) continue;
            if (state.ConfirmedRevision > replica.Revision) continue;
            long storedRevision = replica.ProjectRevisions[key];
            var update = RememberPlacement(state, confirmed, storedRevision);
            if (update.LayoutId != layout) continue;
            ReadConfirmedPlacement(state, entry, update, replica);
            var displayed = state.Pending.Count == 0 ? state.Confirmed! :
                AaaSharedScene.MergeLiveFrame(update.Entry.Initial, state.WireId, replica, state.Pending);
            if (state.Member != null)
            {
                AcceptMemberEdits(state, entry, replica);
                displayed = displayed.Clone();
                SetMemberTransform(displayed, state.Member.Local);
            }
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
                    : session.SendLiveObjectAsync(state.WireId, revision, payload, stop!.Token, deletePlacement: payload == null && state.DeleteRequested);
            }
        }
    }

    private static void CheckInlineOriginalLayout(LiveObject state, SceneObjectEntry entry, long now)
    {
        if (now < state.NextTrackCheck) return;
        state.NextTrackCheck = now + 400;
        if (state.SentTrack is { } prior && prior.ModelParts.AsSpan().SequenceEqual(entry.ModelParts) &&
            TimelineController.SamePartTracks(prior.PartTracks, entry.PartTracks) &&
            prior.DisabledTracks.Contains(TimelineController.ScenePartLane) == entry.DisabledTracks.Contains(TimelineController.ScenePartLane))
            return;
        state.SentTrack = entry.Clone(includeTracks: false);
        state.SentTrack.ModelParts = entry.ModelParts?.ToArray();
        state.SentTrack.PartTracks = entry.ClonePartTracks();
        if (entry.DisabledTracks.Contains(TimelineController.ScenePartLane))
            state.SentTrack.DisabledTracks.Add(TimelineController.ScenePartLane);
        state.InlineLayoutChanged = true;
        state.RejectedMetadata = null;
        state.InlineLayoutError = null;
    }

    private static JsonElement? InlinePlacement(LiveObject state, SceneObjectEntry original, JsonElement metadata)
    {
        if (state.RejectedMetadata is { } previous && SameMetadata(previous, metadata)) return null;
        try
        {
            if (AaaSharedScene.InlineOriginalLayout(metadata, original, state.WireId) is { } wire)
            {
                state.RejectedMetadata = null;
                state.InlineLayoutError = null;
                return wire;
            }
            state.InlineLayoutError = "组合超过本房间的 48 KiB 限额，本次编辑未共享";
        }
        catch (Exception error) when (error is System.IO.InvalidDataException or JsonException or ArgumentException)
        {
            state.InlineLayoutError = "组合的部件或关键帧无效，请检查原版布局";
        }
        state.RejectedMetadata = metadata;
        return null;
    }

    private void ReadConfirmedPlacement(LiveObject state, SceneObjectEntry entry,
        AaaSceneObjectUpdate update, MirrorReplicaView replica)
    {
        long nameRevision = replica.ProjectRevisions.GetValueOrDefault(AaaSharedScene.LiveKey(state.WireId, "name"));
        if (nameRevision > state.NameRevision && AaaSharedScene.ReadPlacementName(state.WireId, replica) is { } confirmedName)
        {
            entry.Name = confirmedName;
            state.NameRevision = nameRevision;
        }
        var wire = AaaSharedScene.MergeLiveFrame(update.Entry.Initial, state.WireId, replica);
        if (state.Member is { } member)
        {
            member.ConfirmedWorld = wire;
            state.Confirmed = editor.RoomMemberLocalFrame(entry, wire);
        }
        else state.Confirmed = wire;
    }

    private static bool SameMetadata(JsonElement first, JsonElement second)
    {
        if (first.Equals(second)) return true;
        foreach (string name in new[] { "LayoutId", "CasterRole", "TargetRole" })
            if (!JsonElement.DeepEquals(first.GetProperty(name), second.GetProperty(name))) return false;
        if (first.TryGetProperty("RequiresModelParts", out _) != second.TryGetProperty("RequiresModelParts", out _)) return false;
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

    private static bool SameLiveSample(AaaSceneObjectUpdate previous, AaaSceneObjectUpdate current)
    {
        var a = previous.Entry;
        var b = current.Entry;
        return previous.LayoutId == current.LayoutId && previous.CasterRole == current.CasterRole &&
            previous.TargetRole == current.TargetRole && previous.RequiresModelParts == current.RequiresModelParts &&
            a.Id == b.Id && a.Name == b.Name && a.FurnitureGroupId == b.FurnitureGroupId &&
            a.LoopStaticVfx == b.LoopStaticVfx && a.TrajectoryColor == b.TrajectoryColor &&
            TimelineController.SameSceneResource(a, b) && TimelineController.SameSceneTimeline(a, b);
    }

    private void AdvanceSceneObjectTrack(AaaMirrorRoomSession session, MirrorReplicaView view, LiveObject state,
        SceneObjectEntry entry, string layout, long now)
    {
        string key = AaaSharedScene.LiveKey(state.WireId, "track");
        if (state.TrackWrite is { } write)
        {
            if (!write.IsCompleted) return;
            state.TrackWrite = null;
            if (write.IsCompletedSuccessfully && write.Result.Accepted)
            {
                state.ConfirmedTrack = state.SubmittedTrack;
                state.TrackRevision = write.Result.ProjectRevision.GetValueOrDefault();
            }
            else
            {
                Observe(write);
                actorNotice = "物体轨道未同步，请检查房间容量与编辑权限";
                if (write.Exception?.GetBaseException() is not (ArgumentException or System.IO.InvalidDataException))
                {
                    state.SentTrack = null;
                    state.NextTrackCheck = now + 2500;
                }
            }
        }
        if (now < state.NextTrackCheck) return;
        state.NextTrackCheck = now + 400;
        long revision = view.ProjectRevisions.GetValueOrDefault(key);
        if (revision < state.TrackRevision) return;
        if (state.SentTrack == null && !entry.IsVfx && !entry.UseAsSkyLayer && entry.Keys.Count == 0 &&
            entry.Cues.Count == 0 && entry.DisabledTracks.Count == 0 && entry.ModelParts == null && entry.PartTracks == null &&
            entry.ParentAssemblyId == null && !entry.IsAssembly && revision == 0) return;
        if (state.SentTrack is { } sent && state.TrackLayout == layout && sent.Kind == entry.Kind && sent.Path == entry.Path &&
            sent.ModelParts.AsSpan().SequenceEqual(entry.ModelParts) && TimelineController.SameSceneTimeline(sent, entry)) return;
        var previous = state.SentTrack;
        state.TrackLayout = layout;
        state.SentTrack = entry.Clone();
        state.SubmittedTrack = state.SentTrack;
        if (entry.Keys.Count == 0 && previous is { Keys.Count: 0 } && state.Confirmed != null &&
            TimelineController.SameSceneFrame(previous.Initial, entry.Initial))
        {
            // Preserve an accepted live move when the builder only changes an effect cue or a track flag.
            state.SubmittedTrack = state.SentTrack.Clone();
            state.SubmittedTrack.Initial = state.Confirmed.Clone();
            state.SubmittedTrack.Initial.Id = entry.Initial.Id;
            state.SubmittedTrack.Initial.Time = entry.Initial.Time;
        }
        try
        {
            state.TrackWrite = session.SendSceneObjectTrackAsync(state.SubmittedTrack, state.WireId, layout, revision, stop!.Token);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.InvalidDataException)
        {
            log.Warning(error, "Scene object track could not be transferred: {ObjectId}", entry.Id);
            actorNotice = "物体轨道未同步，请检查轨道大小与演员绑定";
            if (error is InvalidOperationException)
            {
                state.SentTrack = null;
                state.NextTrackCheck = now + 2500;
            }
        }
    }

    private static AaaSceneObjectUpdate RememberPlacement(LiveObject state, JsonElement payload, long revision)
    {
        if (state.StoredPlacement == null || revision > state.StoredPlacementRevision)
        {
            state.StoredPlacement = AaaSharedScene.Decode(payload, state.WireId);
            state.StoredPlacementRevision = revision;
        }
        return state.StoredPlacement;
    }

    private SceneObjectEntry? LatestInlineLayout(LiveObject state, MirrorReplicaView view)
    {
        // A v3 room acknowledges the name, original model placements and part animation
        // together. A save can run between the acknowledgement and the next framework update.
        string key = AaaSharedScene.Key(state.WireId);
        if (view.ProjectRevisions.TryGetValue(key, out long received) && received > state.StoredPlacementRevision &&
            view.Project.TryGetValue(key, out var payload))
        {
            try { RememberPlacement(state, payload, received); }
            catch (Exception error) when (error is System.IO.InvalidDataException or JsonException or ArgumentException)
            { log.Debug(error, "Cannot read confirmed placement for {ObjectId}", state.WireId); }
        }
        if (state.SubmittedChannel == null && state.SubmittedValue.ValueKind == JsonValueKind.Object &&
            state.Write is { IsCompletedSuccessfully: true } write && write.Result is { Accepted: true, ProjectRevision: long accepted })
            RememberPlacement(state, state.SubmittedValue, accepted);
        return state.StoredPlacement?.Entry;
    }

    private SceneObjectEntry? LatestConfirmedTrack(LiveObject state)
    {
        var confirmed = state.ConfirmedTrack;
        long revision = state.TrackRevision;
        if (state.TrackWrite is { IsCompletedSuccessfully: true } receipt && receipt.Result.Accepted)
        {
            confirmed = state.SubmittedTrack;
            revision = receipt.Result.ProjectRevision.GetValueOrDefault();
        }
        var view = room?.Receiver.View;
        string key = AaaSharedScene.LiveKey(state.WireId, "track");
        // The reader can receive the authoritative edit ahead of the publisher's acknowledgement.
        long received = view?.ProjectRevisions.GetValueOrDefault(key) ?? 0;
        if (view != null && received > revision &&
            view.Project.TryGetValue(key, out var payload))
        {
            try
            {
                confirmed = AaaSharedScene.Decode(MirrorTimelinePayload.Unpack(payload), state.WireId).Entry;
                revision = received;
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or JsonException or ArgumentException)
            { log.Debug(error, "Cannot read confirmed scene track for {ObjectId}", state.WireId); }
        }
        return confirmed != null && view != null
            ? AaaSharedScene.WithConfirmedPlacement(confirmed, state.WireId, view, revision) : confirmed;
    }

    private SharedObjectView[] ObjectSnapshot()
    {
        if (room == null) return [];
        return editor.SceneObjects.Where(entry => !editor.IsRetainedRoomSceneObject(entry)).Select(entry => editor.IsRoomSceneReplica(entry)
            ? new SharedObjectView(entry.Id, entry.Name, false)
            : new SharedObjectView(entry.Id, entry.Name, true, pausedObjects.Contains(entry.Id),
                objects.TryGetValue(entry.Id, out var state) && !state.Removing && state.Metadata.HasValue,
                entry.IsAssembly && !SharesAssemblyGroups ? "当前服务器仅共享组员，组名和父轨道保留在本机" :
                state?.InlineLayoutError)).ToArray();
    }

    private void ClearLiveObjects()
    {
        editor.RoomNamesOwnerOnly = false;
        editor.EditRoomSceneName = null;
        editor.NotifyRoomSceneDeletion = null;
        editor.EditRoomSceneFrame = null;
        foreach (var (id, state) in objects)
        {
            if (state.Write != null) Observe(state.Write);
            if (state.TrackWrite != null) Observe(state.TrackWrite);
            if (state.Source && editor.SceneObjects.FirstOrDefault(entry => entry.Id == id) is { } entry)
                editor.RetainOwnedRoomPlacement(entry);
        }
        editor.ReadConfirmedRoomSceneFrame = null;
        editor.ReadConfirmedRoomSceneTrack = null;
        editor.ReadConfirmedInlineLayout = null;
        objects.Clear();
        pausedObjects.Clear(); nextObjectPass = 0;
    }
}
