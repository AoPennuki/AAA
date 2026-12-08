using System.Diagnostics;

namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    private const int MaxRetainedCues = 1024;
    private const int MaxCueReaders = 128;
    private static readonly TimeSpan CueReaderGrace = TimeSpan.FromSeconds(45);
    private readonly Dictionary<long, Delivery> retainedCues = [];
    private readonly Dictionary<(Guid Member, Guid Reader), CueReader> cueReaders = [];

    internal sealed class CueReader(long floor)
    {
        internal long Floor { get; } = floor;
        internal Subscription? Attached { get; set; }
        internal long DetachedAt { get; set; }
        internal Dictionary<long, bool> Acknowledged { get; } = [];
        internal Dictionary<string, long> RoleFloors { get; } = new(StringComparer.Ordinal);
    }

    private static bool IsActorCue(Delivery delivery) => delivery.Type is "event" or "actor_cue" && delivery.Key == "actor:cue";

    private bool AttachCueReader(Subscription subscriber, Guid readerId, int capacity)
    {
        foreach (var (key, reader) in cueReaders.ToArray())
            if (reader.Attached == null && Stopwatch.GetElapsedTime(reader.DetachedAt) >= CueReaderGrace)
                cueReaders.Remove(key);
        var identity = (subscriber.MemberId!.Value, readerId);
        var current = cueReaders.GetValueOrDefault(identity);
        var previous = current?.Attached;
        if (previous == null && subscribers.Count >= capacity) return false;
        if (current == null)
        {
            if (cueReaders.Count >= MaxCueReaders) return false;
            cueReaders.Add(identity, current = new(revision));
        }
        current.Attached = subscriber;
        subscriber.CueReader = current;
        if (previous != null)
        {
            // Only the authenticated member and reader identity can resume. Fence the
            // former socket immediately even if its close has not reached the relay.
            subscribers.Remove(previous);
            previous.Revoked.Cancel();
        }
        return true;
    }

    private void ForgetCueReaders(Guid member)
    {
        foreach (var key in cueReaders.Keys.Where(key => key.Member == member).ToArray()) cueReaders.Remove(key);
    }

    private bool CanRetainCue()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var retired = retainedCues.Values.Where(item => item.ExpiresAtUnixMs <= now || !IsCurrentActorCue(item))
            .Select(item => item.Revision).ToArray();
        foreach (long id in retired)
        {
            retainedCues.Remove(id);
            foreach (var reader in cueReaders.Values) reader.Acknowledged.Remove(id);
            foreach (var subscriber in subscribers) subscriber.SentCues.Remove(id);
        }
        return retainedCues.Count < MaxRetainedCues;
    }

    internal Delivery[] ReadActorCues(long through, Subscription subscriber)
    {
        lock (gate)
        {
            if (ended || subscriber.Revoked.IsCancellationRequested || subscriber.CueReader is not { } reader)
                return [];
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<Delivery> result = [];
            foreach (var item in retainedCues.Values.OrderBy(cue => cue.Revision))
            {
                if (item.Revision <= reader.Floor || item.Revision > through || item.ExpiresAtUnixMs <= now ||
                    reader.Acknowledged.ContainsKey(item.Revision) || subscriber.SentCues.Contains(item.Revision) ||
                    !subscriber.CanSend(item) || !IsCurrentActorCue(item)) continue;
                if (!item.Payload.TryGetProperty("roleId", out var role) || !role.TryGetGuid(out var id) ||
                    item.Revision <= reader.RoleFloors.GetValueOrDefault(id.ToString("N"))) continue;
                subscriber.SentCues.Add(item.Revision);
                result.Add(item with { Type = "actor_cue" });
            }
            return result.ToArray();
        }
    }

    internal bool CanDeliverActorCue(Subscription subscriber, Delivery item)
    {
        lock (gate)
            return !ended && !subscriber.Revoked.IsCancellationRequested && subscriber.CanSend(item) && IsCurrentActorCue(item);
    }

    internal void AcknowledgeActorCue(Subscription subscriber, CueApplicationReceipt receipt)
    {
        lock (gate)
        {
            if (subscriber.CueReader is { } reader && !subscriber.Revoked.IsCancellationRequested &&
                subscriber.SentCues.Contains(receipt.Revision) && retainedCues.ContainsKey(receipt.Revision))
                reader.Acknowledged.TryAdd(receipt.Revision, receipt.Applied);
        }
    }
}
