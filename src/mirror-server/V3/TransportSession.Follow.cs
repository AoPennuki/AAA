namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    internal sealed record RoleBaseline(Delivery Profile, long Grant, IReadOnlyList<Delivery> Tracks);

    private PairingReply QueueFollow(PairingCommand command)
    {
        if (command.SubscriberId is not { } id) return RoomPairing.Denied;
        var subscriber = subscribers.FirstOrDefault(candidate => candidate.Id == id && candidate.MemberId == command.MemberId);
        if (subscriber is null || subscriber.Revoked.IsCancellationRequested) return RoomPairing.Denied;

        bool allApproved = command.Type == "follow_approved";
        var grants = allApproved
            ? SelectApprovedFollows(command)
            : command.ActorGrants is null && TransportSocket.ValidActorRoles(command.ActorRoles, ActorCapacity)
                ? pairing!.SelectGrants(command.MemberId, command.Credential,
                    command.ActorRoles!.ToHashSet(StringComparer.Ordinal), previous: null)?.Grants
                : null;
        if (grants is null) return RoomPairing.Denied;
        foreach (var (key, grant) in grants)
            if (!subscriber.Roles!.Contains(key)) subscriber.PendingFollows[key] = grant;
        if (subscriber.PendingFollows.Count != 0) subscriber.Wake.Writer.TryWrite(true);
        return new PairingReply(true, ActorGrants: allApproved ? grants : null);
    }

    private Dictionary<string, long>? SelectApprovedFollows(PairingCommand command)
    {
        var requested = command.ActorGrants;
        if (command.ActorRoles is not null || requested is not null &&
            (requested.Count > ActorCapacity || requested.Any(entry => entry.Value <= 0 || !TransportSocket.TryActorKey(entry.Key, out _))))
            return null;
        return pairing!.SelectApprovedGrants(command.MemberId, command.Credential, requested);
    }

    internal RoleBaseline[] ReadFollow(long? afterRevision, Subscription subscriber)
    {
        lock (gate)
        {
            // Deliver the existing scope through this watermark before adding new profiles.
            if (ended || subscriber.Revoked.IsCancellationRequested || afterRevision != revision ||
                subscriber.PendingFollows.Count == 0) return [];
            var pending = subscriber.PendingFollows;
            var admitted = pairing!.SelectGrants(subscriber.MemberId!.Value, subscriber.Credential,
                pending.Keys.ToHashSet(StringComparer.Ordinal), pending)?.Grants;
            var baseline = admitted is null ? [] :
                admitted.Select(entry => new RoleBaseline(actors[entry.Key].Profile, entry.Value,
                    subscriber.ActorTracks ? ActorTrackKeys(entry.Key)
                        .Where(project.ContainsKey).Select(key => project[key].Item).ToArray() : [])).ToArray();
            pending.Clear();
            if (baseline.Length != 0)
            {
                subscriber.AddRoles(admitted!.Keys);
                if (subscriber.CueReader is { } cueReader)
                    foreach (var key in admitted.Keys) cueReader.RoleFloors[key] = revision;
            }
            return baseline;
        }
    }
}
