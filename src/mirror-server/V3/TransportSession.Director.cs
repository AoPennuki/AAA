using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    private (RoomDirectorSchedule Schedule, long Revision)? pendingDirector;
    private (RoomDirectorCommand Command, long FirstRevision, long Revision)? currentDirector;

    private WriteReceipt WriteRoomDirector(WriteMessage message, Publisher publisher, int payloadBytes)
    {
        if (pairing?.NetworkRoom != true || !ReferenceEquals(publisher, hostPublisher))
            return Reject(message, "Only the room host controls the director");
        if (message.Key != RoomDirectorSchedule.Key || payloadBytes is <= 0 or > 2048 || message.ProfileRevision != null ||
            message.LifetimeMs != null || message.ActorControlEpoch != null || message.ActorStateBaseSequence != null ||
            RoomDirectorSchedule.ReadCommand(message.Payload) is not { } command)
            return Reject(message, "Invalid director transport command");

        long current = projectVersions.GetValueOrDefault(RoomDirectorSchedule.Key);
        if (message.ExpectedRevision != current)
            return Reject(message, "Director transport changed", current);
        var schedule = new RoomDirectorSchedule(command, Environment.TickCount64 + RoomDirectorSchedule.LeadMilliseconds);
        JsonElement data = TransportSocket.PayloadElement(schedule);
        int bytes = TransportSocket.RawPayloadBytes(data);
        if (!CanCache(RoomDirectorSchedule.Key, bytes) || !CanVersion(RoomDirectorSchedule.Key))
            return Reject(message, "Project cache limit reached", current);

        var delivery = new Delivery("project_upsert", ++revision, ++deliverySequence, RoomDirectorSchedule.Key, data);
        Commit(delivery, bytes);
        ApplyDueDirector();
        pendingDirector = (schedule, delivery.Revision);
        publisher.LastWrite = message;
        publisher.LastReceipt = new WriteReceipt("ack", message.Sequence, revision, ProjectRevision: revision,
            DeliverySequence: delivery.Sequence);
        Notify();
        return publisher.LastReceipt;
    }

    private void ApplyDueDirector()
    {
        if (pendingDirector is not { } pending || Environment.TickCount64 < pending.Schedule.ApplyAtRelayMs) return;
        pendingDirector = null;
        var command = pending.Schedule.Command;
        long start = currentDirector is { } previous && previous.Command.ProjectSha256 == command.ProjectSha256 &&
            previous.Command.Layout == command.Layout ? previous.FirstRevision : pending.Revision;
        currentDirector = command.Operation == RoomDirectorOperation.Stop ? null : (command, start, pending.Revision);
    }

    private bool DirectorOwnsActorRoot(string key, ActorStream actor, JsonElement frame)
    {
        ApplyDueDirector();
        return currentDirector is { } active && ActorController(key, actor) == actor.Owner &&
            actor.Profile.Payload.TryGetProperty("layoutId", out var layout) && layout.ValueKind == JsonValueKind.String &&
            layout.GetString() == active.Command.Layout &&
            RoomDirectorActorClaim.Matches(frame, active.Command.ProjectSha256, (active.FirstRevision, active.Revision), out _);
    }
}
