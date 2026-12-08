#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public sealed partial class AaaMirrorRoomSession
{
    private sealed class SharedTimeline(SceneProjectFile project, Func<IReadOnlyDictionary<Guid, MirrorLocalRole>> readRoles)
    {
        internal SceneProjectFile Project { get; } = project;
        internal Func<IReadOnlyDictionary<Guid, MirrorLocalRole>> ReadRoles { get; } = readRoles;
        internal AaaSharedTimeline Adapter { get; } = new(project);
        internal MirrorReplicaView? LastChecked;
        internal MirrorReplicaView? LastValid;
        internal Dictionary<Guid, MirrorLocalRole> Roles = [];
        internal (int Slot, SceneActorSlot Entry)[] Slots = [];
    }

    private SharedTimeline? sharedTimeline;
    public IReadOnlyList<AaaTrackResult> TimelineTrackStatuses { get; private set; } = [];
    public Exception? TimelineFault { get; private set; }

    // The chosen project is updated on the controller thread as Advance consumes confirmed room data.
    public void EnableSharedTimeline(SceneProjectFile project, Func<IReadOnlyDictionary<Guid, MirrorLocalRole>> readLocalRoles)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(readLocalRoles);
        if (sharedTimeline != null || Receiver.Completion.IsCompleted)
            throw new InvalidOperationException("Expected an open room without an active timeline project.");
        sharedTimeline = new(project, readLocalRoles);
    }

    public void DisableSharedTimeline()
    {
        sharedTimeline?.Adapter.Restore();
        sharedTimeline = null;
        TimelineTrackStatuses = [];
        TimelineFault = null;
    }

    public Task<MirrorWriteResult> PublishTimelineTrackAsync(AaaSharedTrack track, long expectedRevision,
        CancellationToken cancellation = default) => PublishTimelineTrackAsync(track, expectedRevision, default, cancellation);

    internal Task<MirrorWriteResult> PublishTimelineTrackAsync(AaaSharedTrack track, long expectedRevision, JsonElement baseline,
        CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellation.ThrowIfCancellationRequested();
        bool privateTrack = AaaSharedTimeline.IsActorTrack(track.Key);
        var payload = MirrorTimelinePayload.Pack(track.Payload);
        if (track.Key == CameraKeyframeDelta.Key && expectedRevision > 0 && baseline.ValueKind == JsonValueKind.Object &&
            CameraKeyframeDelta.TryCreate(MirrorTimelinePayload.Unpack(baseline), track.Payload, out var cameraDelta) &&
            TransportSocket.RawPayloadBytes(cameraDelta) < TransportSocket.RawPayloadBytes(payload))
            return WriteProjectAsync((writer, ct) => writer.UpdateCameraTrackAsync(expectedRevision, payload, cameraDelta, ct), cancellation);
        if (expectedRevision > 0 && publisher.SupportsTrackDeltas(track.Key) &&
            TimelineKeyframeDelta.TryCreateTrack(track.Key, baseline, track.Payload, out var delta) &&
            TransportSocket.RawPayloadBytes(delta) < TransportSocket.RawPayloadBytes(payload))
            return publisher.PublishActorTrackUpdateAsync(track.Key, expectedRevision, payload, delta, cancellation);
        return privateTrack
            ? publisher.UpsertActorTrackAsync(track.Key, expectedRevision, payload, cancellation)
            : WriteProjectAsync((writer, ct) => writer.UpsertAsync(track.Key, expectedRevision, payload, ct), cancellation);
    }

    public Task<MirrorWriteResult> RemoveTimelineTrackAsync(string key, long expectedRevision,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return AaaSharedTimeline.IsActorTrack(key)
            ? publisher.RemoveActorTrackAsync(key, expectedRevision, cancellation)
            : WriteProjectAsync((writer, ct) => writer.RemoveAsync(key, expectedRevision, ct), cancellation);
    }

    private void AdvanceSharedTimeline()
    {
        if (sharedTimeline is not { } timeline) return;
        if (Receiver.Completion.IsCompleted)
        {
            DisableSharedTimeline();
            return;
        }
        var view = Receiver.View;
        if (!view.Revision.HasValue) return;
        var roles = timeline.ReadRoles().Where(pair => view.Actors.ContainsKey(pair.Key) ||
            publications.TryGetValue(pair.Key, out var source) && source.Feed.LastWrite?.Accepted == true)
            .ToDictionary();
        var slots = timeline.Project.Actors.Select(entry => (Slot: entry.ActorSlot, Entry: entry));
        if (timeline.LastChecked is { } previous && ReferenceEquals(previous.Project, view.Project) &&
            ReferenceEquals(previous.ProjectRevisions, view.ProjectRevisions) &&
            timeline.Roles.Count == roles.Count && roles.All(entry => timeline.Roles.GetValueOrDefault(entry.Key) == entry.Value) &&
            slots.SequenceEqual(timeline.Slots)) return;
        timeline.LastChecked = view;
        timeline.Roles = roles;
        timeline.Slots = slots.ToArray();
        try
        {
            TimelineTrackStatuses = timeline.Adapter.Apply(view, roles);
            timeline.LastValid = view;
            TimelineFault = null;
        }
        catch (Exception error) when (IsTimelineDataError(error))
        {
            TimelineFault = error;
            if (timeline.LastValid is not { } valid) return;
            var remaining = AaaSharedTimeline.KeepConfirmedTracks(valid, view);
            try
            {
                TimelineTrackStatuses = timeline.Adapter.Apply(remaining, roles);
                timeline.LastValid = remaining;
            }
            catch (Exception fallbackError) when (IsTimelineDataError(fallbackError))
            {
                timeline.Adapter.Restore();
                TimelineTrackStatuses = [];
            }
        }
    }

    private static bool IsTimelineDataError(Exception error) => error is InvalidDataException or JsonException or ArgumentException;
}
