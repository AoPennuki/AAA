#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private readonly Dictionary<string, JsonElement> publishedTracks = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (ActorTimeline? Root, ActorAnimationTimeline? Animation)> receivedTracks = [];
    private readonly Dictionary<Guid, (long Root, long Animation)> receivedTrackRevisions = [];
    private readonly HashSet<string> rejectedTracks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> confirmedTrackWrites = new(StringComparer.Ordinal);
    private (Guid Role, AaaSharedTrack Track, Task<MirrorWriteResult> Completion)? trackWrite;
    private long nextTrackPass;
    private long nextTrackRead;
    private IReadOnlyDictionary<string, JsonElement>? lastTrackProject;
    private Dictionary<Guid, MirrorLocalRole> lastTrackRoles = [];
    internal int ReceivedActorTrackCount => receivedTracks.Count;

    internal bool HasReceivedActorTrack(TimelineActorEntity actor, string lane)
    {
        foreach (var (role, tracks) in receivedTracks)
            if (ReferenceEquals(actors.GetValueOrDefault(role), actor))
                return lane == "root" ? tracks.Root != null : tracks.Animation != null;
        return false;
    }

    private void AdvanceActorTracks(string? layout, long now)
    {
        var session = room!;
        var view = session.Receiver.View;
        if (layout == null || !view.Revision.HasValue || session.Receiver.Completion.IsCompleted || now < nextTrackRead) return;
        nextTrackRead = now + 250;

        var roles = session.ReadSharedSceneRoles();
        bool bindingsChanged = roles.Count != lastTrackRoles.Count ||
            roles.Any(pair => lastTrackRoles.GetValueOrDefault(pair.Key) != pair.Value);
        if (bindingsChanged || !ReferenceEquals(lastTrackProject, view.Project))
        {
            lastTrackProject = view.Project;
            lastTrackRoles = roles;
            foreach (var (role, actor) in actors)
            {
                if (!editor.IsTransientRoomActor(actor) ||
                    !view.Actors.TryGetValue(role, out var remote) ||
                    remote.Profile.Data.GetProperty("layoutId").GetString() != layout) continue;
                var revisions = (view.ProjectRevisions.GetValueOrDefault(AaaSharedTimeline.ActorKey(role, "root")),
                    view.ProjectRevisions.GetValueOrDefault(AaaSharedTimeline.ActorKey(role, "animation")));
                if (revisions == default || !bindingsChanged && receivedTrackRevisions.GetValueOrDefault(role) == revisions)
                    continue;
                try
                {
                    var tracks = AaaSharedTimeline.ReadActorTracks(role, view, roles);
                    if (!roles.ContainsKey(role)) continue;
                    receivedTrackRevisions[role] = revisions;
                    if (tracks.Root != null || tracks.Animation != null) receivedTracks[role] = tracks;
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
                {
                    log.Debug(error, "AAA could not read a shared actor track.");
                }
            }
        }

        if (trackWrite is { } pending)
        {
            if (!pending.Completion.IsCompleted) return;
            if (writing.Contains(pending.Role) && pending.Completion.IsCompletedSuccessfully && pending.Completion.Result.Accepted)
            {
                publishedTracks[pending.Track.Key] = pending.Track.Payload;
                confirmedTrackWrites[pending.Track.Key] = pending.Completion.Result.ProjectRevision ?? 0;
            }
            else Observe(pending.Completion);
            trackWrite = null;
        }
        if (now < nextTrackPass) return;
        nextTrackPass = now + 1000;
        var gazeRoles = roles.ToDictionary(pair => pair.Value.Slot, pair => pair.Key);
        foreach (var role in writing.ToArray())
        {
            if (!view.Actors.ContainsKey(role) || !actors.TryGetValue(role, out var actor) ||
                !editor.ActorWorkspaceEntries.Contains(actor)) continue;
            var (root, animation) = editor.CaptureAuthoredRoomTracks(actor);
            if (Submit(role, AaaSharedTimeline.ActorRoot(role, root), root.Keyframes.Count != 0) ||
                Submit(role, AaaSharedTimeline.ActorAnimation(role, animation, gazeRoles), TimelineMath.HasActorAnimationContent(animation)))
                return;
        }

        bool Submit(Guid role, AaaSharedTrack track, bool hasKeys)
        {
            long expected = view.ProjectRevisions.GetValueOrDefault(track.Key);
            if (!hasKeys && expected == 0 && !publishedTracks.ContainsKey(track.Key) ||
                expected < confirmedTrackWrites.GetValueOrDefault(track.Key) ||
                publishedTracks.TryGetValue(track.Key, out var published) && JsonElement.DeepEquals(published, track.Payload))
                return false;
            try
            {
                var baseline = expected == confirmedTrackWrites.GetValueOrDefault(track.Key)
                    ? publishedTracks.GetValueOrDefault(track.Key) : default;
                trackWrite = (role, track, session.PublishTimelineTrackAsync(track, expected, baseline, stop!.Token));
                rejectedTracks.Remove(track.Key);
                return true;
            }
            catch (ArgumentException error)
            {
                if (rejectedTracks.Add(track.Key)) log.Warning(error, "AAA actor track is too large to share: {Track}", track.Key);
                return false;
            }
        }
    }

    private void RestoreActorTracks(Guid role, TimelineActorEntity actor)
    {
        if (receivedTracks.TryGetValue(role, out var tracks))
            editor.RestoreRetainedRoomTracks(actor, tracks.Root is { Keyframes.Count: > 0 } ? tracks.Root : null, tracks.Animation);
    }

    private void ForgetPublishedActorTracks(Guid role)
    {
        if (trackWrite is { } pending && pending.Role == role)
        {
            Observe(pending.Completion);
            trackWrite = null;
        }
        foreach (string lane in new[] { "root", "animation" })
        {
            string key = AaaSharedTimeline.ActorKey(role, lane);
            publishedTracks.Remove(key);
            confirmedTrackWrites.Remove(key);
            rejectedTracks.Remove(key);
        }
    }

    private void ClearActorTracks()
    {
        if (trackWrite is { } pending) Observe(pending.Completion);
        trackWrite = null;
        publishedTracks.Clear();
        receivedTracks.Clear();
        receivedTrackRevisions.Clear();
        rejectedTracks.Clear();
        confirmedTrackWrites.Clear();
        lastTrackProject = null;
        lastTrackRoles.Clear();
        nextTrackPass = nextTrackRead = 0;
    }
}
