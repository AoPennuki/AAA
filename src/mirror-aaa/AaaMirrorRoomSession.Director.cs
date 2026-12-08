#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.V3;

namespace TimelineRecorder.Mirror.Aaa;

public enum AaaDirectorTransportStatus { Absent, ProjectMismatch, LayoutMismatch, WaitingForClock, Scheduled, Current }

public sealed record AaaDirectorTransportSample(long Revision, AaaDirectorTransportStatus Status,
    RoomDirectorOperation? Operation = null, float? PositionSeconds = null, bool Playing = false, double? DelayMs = null);

public sealed partial class AaaMirrorRoomSession
{
    private (long Revision, RoomDirectorSchedule? Schedule) directorCheckpoint;

    public Task<MirrorWriteResult> PublishDirectorTransportAsync(RoomDirectorCommand command, long expectedRevision,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(command);
        if (!command.IsValid) throw new ArgumentException("Invalid director transport command.", nameof(command));
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        return publisher.PublishDirectorTransportAsync(command, expectedRevision, cancellation);
    }

    // Call on the controller thread after Advance. The caller supplies the identity of
    // the project loaded on this client. Receipt, version and timing alone cannot
    // authorize playback over a different set of assets or a different layout.
    public AaaDirectorTransportSample ReadDirectorTransport(string localProjectSha256) =>
        ReadDirectorTransport(localProjectSha256, layout);

    internal AaaDirectorTransportSample ReadDirectorTransport(string localProjectSha256, string? loadedLayout)
    {
        var replica = Receiver.View;
        if (!replica.Project.TryGetValue(RoomDirectorSchedule.Key, out var value) ||
            !replica.ProjectRevisions.TryGetValue(RoomDirectorSchedule.Key, out long version))
            return new(0, AaaDirectorTransportStatus.Absent);
        if (directorCheckpoint.Revision != version)
            directorCheckpoint = (version, RoomDirectorSchedule.ReadSchedule(value));
        if (directorCheckpoint.Schedule is not { } schedule)
            return new(0, AaaDirectorTransportStatus.Absent);

        var command = schedule.Command;
        if (!string.Equals(localProjectSha256, command.ProjectSha256, StringComparison.OrdinalIgnoreCase))
            return new(version, AaaDirectorTransportStatus.ProjectMismatch);
        if (!string.Equals(loadedLayout, command.Layout, StringComparison.Ordinal))
            return new(version, AaaDirectorTransportStatus.LayoutMismatch);
        if (!Member.TryReadRelayTime(out double relayMs))
            return new(version, AaaDirectorTransportStatus.WaitingForClock);
        if (relayMs < schedule.ApplyAtRelayMs)
            return new(version, AaaDirectorTransportStatus.Scheduled, command.Operation,
                DelayMs: schedule.ApplyAtRelayMs - relayMs);
        return new(version, AaaDirectorTransportStatus.Current, command.Operation,
            Math.Min(86400, schedule.PositionAt(relayMs)), command.Playing);
    }
}
