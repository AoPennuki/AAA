#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror;

internal sealed partial class AaaMirrorRuntime
{
    private sealed class SharedSky(string layout, bool? local)
    {
        internal readonly string Layout = layout;
        internal readonly string Key = RoomSkyMode.Key(layout);
        internal bool? LocalBeforeOverride = local;
        internal bool? Observed = local;
        internal bool? Desired;
        internal bool? Confirmed;
        internal long Revision;
        internal long AppliedRevision = -1;
        internal Task<MirrorWriteResult>? Write;
        internal bool Sent;
        internal long RetryAt;
    }

    private SharedSky? roomSky;
    private bool skyLayoutReady;

    private void AdvanceRoomSky(AaaMirrorRoomSession session, string? layout, long now, bool followHost = false)
    {
        if (!session.SupportsSceneSkyModes) return;
        skyLayoutReady = !string.IsNullOrWhiteSpace(layout) && layout.Length <= 256;
        if (!skyLayoutReady || layout == null) return;
        var view = session.Receiver.View;
        if (roomSky?.Layout != layout)
        {
            if (roomSky is { } other)
            {
                if (other.Write != null) Observe(other.Write);
                if (other.Confirmed.HasValue && other.Observed == editor.WorldTimeline.CustomSkyEnabled &&
                    other.Observed != other.LocalBeforeOverride) editor.ApplySkyMode(other.LocalBeforeOverride);
            }
            roomSky = new(layout, editor.WorldTimeline.CustomSkyEnabled);
            editor.ReadConfirmedRoomSky = ConfirmedSkyForSave;
        }
        var sky = roomSky;
        bool? authored = editor.WorldTimeline.CustomSkyEnabled;
        if (sky.Observed != authored)
        {
            // Detect the normal panel, undo, and project import. Receiving a room edit updates Observed in the same tick.
            sky.Observed = authored;
            sky.LocalBeforeOverride = authored;
            if (!followHost) sky.Desired = authored ?? editor.CustomSkyActive;
            sky.AppliedRevision = -1;
            sky.RetryAt = 0;
        }
        if (!view.Revision.HasValue) return;
        if (sky.Write is { } write)
        {
            if (!write.IsCompleted) return;
            sky.Write = null;
            if (write.IsCompletedSuccessfully && write.Result is { Accepted: true, ProjectRevision: { } committed })
            {
                sky.Confirmed = sky.Sent;
                sky.Revision = committed;
                if (sky.Desired == sky.Sent) sky.Desired = null;
            }
            else
            {
                Observe(write);
                if (write.IsCompletedSuccessfully && write.Result.Reason == "Project entry changed")
                    sky.RetryAt = now + 100;
                else
                {
                    sky.RetryAt = now + 2500;
                    actorNotice = "天空模式暂未同步";
                }
            }
        }
        long revision = view.ProjectRevisions.GetValueOrDefault(sky.Key);
        if (revision < sky.Revision) return;
        if (revision > sky.Revision && view.Project.TryGetValue(sky.Key, out var record) &&
            RoomSkyMode.TryRead(sky.Key, record, out bool custom))
        {
            sky.Revision = revision;
            sky.Confirmed = custom;
        }
        if (sky.Desired == sky.Confirmed) sky.Desired = null;
        if (sky.Desired == null && sky.Confirmed is { } accepted)
        {
            if (sky.AppliedRevision != sky.Revision)
            {
                ApplyConfirmedSky(sky, accepted);
                sky.AppliedRevision = sky.Revision;
            }
            return;
        }
        if (followHost || now < sky.RetryAt || sky.Desired == null && session.Host == null) return;
        // An entering guest's old project must never replace the host's initial scene.
        sky.Sent = sky.Desired ?? editor.CustomSkyActive;
        sky.Write = session.SendSkyModeAsync(layout, sky.Sent, revision, stop!.Token);
    }

    private void ApplyConfirmedSky(SharedSky sky, bool custom)
    {
        if (editor.CustomSkyActive != custom)
            editor.ApplySkyMode(custom);
        sky.Observed = editor.WorldTimeline.CustomSkyEnabled;
    }

    private bool? ConfirmedSkyForSave()
    {
        if (roomSky is not { } sky) return editor.WorldTimeline.CustomSkyEnabled;
        bool? confirmed = sky.Confirmed;
        long revision = sky.Revision;
        if (sky.Write is { IsCompletedSuccessfully: true } write && write.Result is { Accepted: true, ProjectRevision: { } ack })
            (confirmed, revision) = (sky.Sent, ack);
        if (room?.Receiver.View is { } view && view.ProjectRevisions.GetValueOrDefault(sky.Key) > revision &&
            view.Project.TryGetValue(sky.Key, out var record) && RoomSkyMode.TryRead(sky.Key, record, out bool received))
            confirmed = received;
        if (confirmed == null || editor.WorldTimeline.CustomSkyEnabled == null && editor.CustomSkyActive == confirmed)
            return editor.WorldTimeline.CustomSkyEnabled;
        return confirmed;
    }

    private void CloseRoomSky()
    {
        if (roomSky is not { } sky) return;
        if (sky.Write != null) Observe(sky.Write);
        if (ConfirmedSkyForSave() is { } mode)
        {
            if (skyLayoutReady) ApplyConfirmedSky(sky, mode);
            else editor.WorldTimeline.CustomSkyEnabled = mode;
        }
        roomSky = null;
        editor.ReadConfirmedRoomSky = null;
    }
}
