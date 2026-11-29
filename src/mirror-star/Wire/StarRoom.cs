using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

namespace AaaP2p;

internal sealed record RoomPacket(string Type)
{
    public Guid Member { get; init; }
    public Guid Room { get; init; }
    public string? Resume { get; init; }
    public string? ResumeCode { get; init; }
    public Guid Actor { get; init; }
    public long Sequence { get; init; }
    public long Version { get; init; }
    public ActorChange? Change { get; init; }
    public ActorState[]? Snapshot { get; init; }
    public Origin[]? Subscription { get; init; }
    public Origin? Source { get; init; }
    public RoomCue? Cue { get; init; }
    public bool ActorRemoved { get; init; }
    public bool Duplicate { get; init; }
}

internal sealed record Origin(Guid Room, Guid Member, Guid Actor);
internal sealed record RoomMember(Guid Id, string? Name, bool Connected);
internal sealed record RoomCue(JsonElement Data, int LifetimeMilliseconds);
internal sealed record Position(float X, float Y, float Z);
internal sealed record ActorChange(string? Name = null, Position? Root = null, float? Yaw = null,
    int? Animation = null, float? Expression = null, ActorPacketPatch? Packets = null);

internal sealed record ActorState(Origin Source, long Version, string Name, Position Root, float Yaw,
    int Animation, float Expression)
{
    public ActorPacketState? Packets { get; init; }
    public long ProfileRevision { get; init; }

    internal MirrorActorProfile Profile(string layout) => Packets is { } packets ? MirrorActorPackets.ReadProfile(packets.Profile) : new(Source.Actor, layout, "without-pose", [],
        JsonSerializer.SerializeToElement(new { model = 1 })) { DisplayName = Name };

    internal MirrorActorFrame Frame() => Packets is { } packets
        ? MirrorActorPackets.ReadFrame(packets.Frame, MirrorActorPackets.ReadProfile(packets.Profile)) : new(Source.Actor,
        new MirrorActorRoot(new Vector3(Root.X, Root.Y, Root.Z), Yaw, null), [],
        JsonSerializer.SerializeToElement(new { id = Animation }), JsonSerializer.SerializeToElement(new { expression = Expression }));
}

internal sealed class StarRoom
{
    private sealed class Member(string resume)
    {
        internal string Resume { get; } = resume;
        internal PeerLink? Link { get; set; }
        internal DateTimeOffset? Detached { get; set; }
        internal HashSet<Origin>? Subscription { get; set; }
        internal Dictionary<Guid, long> Input { get; } = [];
    }

    private const int Capacity = 7;
    private const int ActiveActorsPerMember = 4;
    private const int KnownActorsPerMember = 128;
    private const int ReconnectSeconds = 30;
    internal const int MaximumCueMilliseconds = 10_000;
    private const int MaximumCueBytes = 2048;
    private readonly Guid id = Guid.NewGuid();
    private readonly Dictionary<Guid, Member> members = [];
    private readonly Dictionary<Origin, ActorState> actors = [];
    private readonly Dictionary<Guid, long> hostInput = [];
    private readonly Func<MirrorActorCue, bool>? validateCue;

    internal PhantomView HostView { get; } = new();

    internal StarRoom(Func<MirrorActorCue, bool>? validateCue)
    {
        this.validateCue = validateCue;
        HostView.Accept(new("welcome") { Room = id });
    }

    internal Guid Attach(PeerLink link, RoomPacket hello, string? resumeCode = null, bool resumeOnly = false)
    {
        if (hello.Type != "hello") return Guid.Empty;
        Sweep();
        var memberId = hello.Member;
        Member member;
        bool newMember = memberId == Guid.Empty;
        if (newMember)
        {
            if (resumeOnly || hello.Resume != null || members.Count >= Capacity) return Guid.Empty;
            memberId = Guid.NewGuid();
            member = new(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        }
        else
        {
            if (!members.TryGetValue(memberId, out var known) || !SameToken(known.Resume, hello.Resume))
                return Guid.Empty;
            member = known;
        }

        if (!link.Send(new("welcome") { Room = id, Member = memberId, Resume = member.Resume, ResumeCode = resumeCode,
                Snapshot = Snapshot(memberId, member) })) return Guid.Empty;
        var previous = member.Link;
        if (newMember) members.Add(memberId, member);
        member.Link = link;
        member.Detached = null;
        // A resumed connection replaces the old link only after its snapshot is queued.
        previous?.Dispose();
        return memberId;
    }

    internal ActorState? Read(Origin source) => actors.GetValueOrDefault(source);

    internal RoomMember[] ReadMembers() => members.Select(entry => new RoomMember(entry.Key,
        actors.Values.FirstOrDefault(actor => actor.Source.Member == entry.Key)?.Name, entry.Value.Link != null)).ToArray();

    internal RoomPacket CommitHost(RoomPacket packet) => Commit(Guid.Empty, hostInput, packet);

    internal void Accept(Guid memberId, PeerLink link, RoomPacket packet)
    {
        if (!members.TryGetValue(memberId, out var member) || member.Link != link) return;
        if (packet.Type == "leave")
        {
            RemoveMember(memberId, disconnect: false);
            link.Send(new("left"));
            return;
        }
        if (packet.Type == "detach")
        {
            Detach(memberId, link);
            link.Send(new("detached"));
            return;
        }
        if (packet.Type == "subscribe")
        {
            if (packet.Subscription is not { Length: <= 32 } scope || scope.Any(source => source.Room != id)) return;
            member.Subscription = scope.ToHashSet();
            Send(member, new("snapshot") { Snapshot = Snapshot(memberId, member) });
            return;
        }
        if (packet.Type is ("change" or "cue" or "skipcue" or "unpublish"))
            Send(member, Commit(memberId, member.Input, packet));
    }

    private RoomPacket Commit(Guid member, Dictionary<Guid, long> input, RoomPacket packet)
    {
        var source = new Origin(id, member, packet.Actor);
        long previous = input.GetValueOrDefault(packet.Actor);
        var old = actors.GetValueOrDefault(source);
        var rejected = new RoomPacket("reject") { Source = source, Sequence = previous, Version = old?.Version ?? 0 };
        if (packet.Actor == Guid.Empty || packet.Sequence <= 0 || packet.Source != null ||
            packet.Member != Guid.Empty || packet.Room != Guid.Empty || packet.Version != 0 || packet.ActorRemoved ||
            packet.Duplicate || packet.ResumeCode != null)
            return rejected;
        if (packet.Sequence <= previous)
            return rejected with { Type = "ack", Duplicate = true, ActorRemoved = old == null && packet.Type == "unpublish" };
        if (packet.Sequence != previous + 1)
            return rejected;

        Guid? exclude = member == Guid.Empty ? null : member;
        if (packet.Type == "cue")
        {
            var publication = packet.Change == null && packet.Cue != null ? BuildCue(source, packet.Sequence, packet.Cue) : null;
            if (publication == null) return rejected;
            input[packet.Actor] = packet.Sequence;
            Deliver(publication, source, exclude);
            return publication with { Type = "ack" };
        }
        if (packet.Type == "skipcue")
        {
            if (packet.Change != null || packet.Cue != null || old?.Packets == null) return rejected;
            input[packet.Actor] = packet.Sequence;
            return new("ack") { Source = source, Sequence = packet.Sequence, Version = old.Version };
        }
        if (packet.Type == "unpublish")
        {
            if (packet.Change != null || packet.Cue != null || previous == 0) return rejected;
            input[packet.Actor] = packet.Sequence;
            if (actors.Remove(source)) Deliver(new("remove") { Source = source }, source, exclude);
            return new("ack") { Source = source, Sequence = packet.Sequence, ActorRemoved = true };
        }
        if (packet.Type != "change" || packet.Cue != null || packet.Change is not { } change ||
            previous == 0 && input.Count >= KnownActorsPerMember ||
            old == null && actors.Keys.Count(key => key.Member == member) >= ActiveActorsPerMember ||
            !TryMerge(source, packet.Sequence, change, out var patch, out var state))
            return rejected;

        input[packet.Actor] = packet.Sequence;
        if (member == Guid.Empty) HostView.Own(packet.Actor);
        if (patch != null) DeliverState(source, state!, patch, exclude);
        return new("ack") { Source = source, Sequence = packet.Sequence, Version = state!.Version, Change = patch };
    }

    private RoomPacket? BuildCue(Origin source, long sequence, RoomCue input)
    {
        if (actors.GetValueOrDefault(source) is not { Packets: not null } actor || validateCue == null ||
            input.LifetimeMilliseconds is < 50 or > MaximumCueMilliseconds || input.Data.ValueKind != JsonValueKind.Object ||
            System.Text.Encoding.UTF8.GetByteCount(input.Data.GetRawText()) > MaximumCueBytes ||
            !HostView.HasCueCapacity(source)) return null;
        try
        {
            var cue = MirrorActorPackets.ReadCue(input.Data);
            if (cue.RoleId != source.Actor || cue.ProfileRevision != actor.ProfileRevision || !validateCue(cue)) return null;
            return new("cue") { Source = source, Sequence = sequence, Version = actor.Version,
                Cue = new(MirrorActorPackets.Cue(cue), input.LifetimeMilliseconds) };
        }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return null; }
    }

    internal void Detach(Guid memberId, PeerLink ended)
    {
        if (!members.TryGetValue(memberId, out var member) || member.Link != ended) return;
        member.Link = null;
        member.Detached = DateTimeOffset.UtcNow;
    }

    internal bool Kick(Guid memberId) => RemoveMember(memberId, disconnect: true);

    private bool RemoveMember(Guid memberId, bool disconnect)
    {
        if (!members.Remove(memberId, out var member)) return false;
        if (disconnect) member.Link?.Dispose();
        foreach (var source in actors.Keys.Where(source => source.Member == memberId).ToArray())
        {
            actors.Remove(source);
            Deliver(new("remove") { Source = source }, source);
        }
        return true;
    }

    internal void PublishSnapshots()
    {
        foreach (var (memberId, member) in members)
            if (member.Link != null) Send(member, new("snapshot") { Snapshot = Snapshot(memberId, member) });
    }

    internal void Sweep()
    {
        var expired = DateTimeOffset.UtcNow.AddSeconds(-ReconnectSeconds);
        foreach (var entry in members.Where(entry => entry.Value.Detached is { } since && since < expired).ToArray())
            Kick(entry.Key);
    }

    private bool TryMerge(Origin source, long sequence, ActorChange change, out ActorChange? patch, out ActorState? state)
    {
        patch = null;
        var old = actors.GetValueOrDefault(source);
        state = old;
        if (change.Packets is { } packets)
        {
            if (sequence <= 0 || old != null && old.Packets == null ||
                change with { Packets = null } != new ActorChange()) return false;
            try
            {
                var next = ActorPacketPort.Apply(source.Actor, old?.Packets, packets);
                if (ActorPacketPort.Difference(old?.Packets, next) is not { } canonicalPatch) return true;
                patch = new(Packets: canonicalPatch);
                long version = old == null ? sequence : old.Version + 1;
                actors[source] = state = FromPackets(source, version, canonicalPatch.Profile != null ? version : old!.ProfileRevision, next);
                return true;
            }
            catch (JsonException) { return false; }
        }
        if (old?.Packets != null) return false;
        if (sequence <= 0 || source.Actor == Guid.Empty ||
            change.Name is { } name && (name.Trim().Length is < 1 or > 96 || name.Any(char.IsControl)) ||
            change.Root is { } root && (!Valid(root.X, 100_000) || !Valid(root.Y, 100_000) || !Valid(root.Z, 100_000)) ||
            change.Yaw is { } yaw && !Valid(yaw, 7) || change.Animation is < 0 or > 100_000 ||
            change.Expression is { } expression && (!float.IsFinite(expression) || expression is < 0 or > 1) ||
            old == null && (change.Name == null || change.Root == null)) return false;

        var canonical = change with { Name = change.Name?.Trim() };
        var merged = Merge(source, old == null ? sequence : old.Version + 1, old, canonical);
        var diff = new ActorChange(
            old?.Name == merged.Name ? null : merged.Name, old?.Root == merged.Root ? null : merged.Root,
            old?.Yaw == merged.Yaw ? null : merged.Yaw, old?.Animation == merged.Animation ? null : merged.Animation,
            old?.Expression == merged.Expression ? null : merged.Expression);
        if (diff == new ActorChange()) return true;
        patch = diff;
        actors[source] = state = merged;
        return true;
    }

    internal static ActorState Merge(Origin source, long version, ActorState? previous, ActorChange change) =>
        change.Packets is { } packets ? FromPackets(source, version, packets.Profile != null ? version : previous!.ProfileRevision,
            ActorPacketPort.Apply(source.Actor, previous?.Packets, packets)) :
        new(source, version, change.Name ?? previous!.Name, change.Root ?? previous!.Root,
            change.Yaw ?? previous?.Yaw ?? 0, change.Animation ?? previous?.Animation ?? 0,
            change.Expression ?? previous?.Expression ?? 0);

    private static ActorState FromPackets(Origin source, long version, long profileRevision, ActorPacketState packets)
    {
        var profile = MirrorActorPackets.ReadProfile(packets.Profile);
        var root = MirrorActorPackets.ReadFrame(packets.Frame, profile).Root;
        return new(source, version, profile.DisplayName ?? "", new(root.Position.X, root.Position.Y, root.Position.Z),
            root.Yaw, 0, 0) { Packets = packets, ProfileRevision = profileRevision };
    }

    private ActorState[] Snapshot(Guid owner, Member member) => actors.Values.Where(actor =>
        actor.Source.Member == owner || member.Subscription == null || member.Subscription.Contains(actor.Source)).ToArray();

    private void DeliverState(Origin source, ActorState state, ActorChange patch, Guid? exclude = null)
    {
        HostView.ApplyHostState(state);
        Distribute(new("delta") { Source = source, Version = state.Version, Change = patch }, source, exclude);
    }

    private void Deliver(RoomPacket packet, Origin source, Guid? exclude = null)
    {
        HostView.Accept(packet);
        Distribute(packet, source, exclude);
    }

    private void Distribute(RoomPacket packet, Origin source, Guid? exclude)
    {
        foreach (var (id, member) in members)
            if (id != exclude && (member.Subscription == null || member.Subscription.Contains(source))) Send(member, packet);
    }

    private static void Send(Member member, RoomPacket packet)
    {
        if (member.Link is { } link && !link.Send(packet)) link.Dispose();
    }

    private static bool Valid(float value, float maximum) => float.IsFinite(value) && MathF.Abs(value) <= maximum;

    private static bool SameToken(string expected, string? actual) =>
        actual is { Length: 64 } && actual.All(Uri.IsHexDigit) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual));
}

internal sealed class PhantomView
{
    private const int MaximumPendingCues = 128;
    private readonly object gate = new();
    private readonly Dictionary<Origin, ActorState> actors = [];
    private readonly Dictionary<Origin, Queue<MirrorEvent>> pendingCues = [];
    private readonly Dictionary<Origin, long> cueCursors = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> ownActors = new();
    private Guid room;
    private Guid member;
    internal volatile bool ShowOwnPhantom;
    internal IEnumerable<ActorState> Visible
    {
        get
        {
            lock (gate)
                return actors.Values.Where(IsVisible).ToArray();
        }
    }

    private bool IsOwn(Origin source) => source.Room == room && source.Member == member && ownActors.ContainsKey(source.Actor);

    private bool IsVisible(ActorState actor) => ShowOwnPhantom || !IsOwn(actor.Source);

    internal (int States, int Own, int VisibleOwn) ReadPlaybackCounts()
    {
        lock (gate)
        {
            int states = 0, own = 0;
            foreach (var actor in actors.Values)
            {
                if (actor.Packets == null) continue;
                states++;
                if (IsOwn(actor.Source)) own++;
            }
            return (states, own, ShowOwnPhantom ? own : 0);
        }
    }

    internal IReadOnlyList<(ActorState State, MirrorEvent[] Cues, bool Own)> TakePlayback()
    {
        lock (gate)
        {
            var updates = actors.Values.Where(IsVisible).Select(actor =>
                (actor, pendingCues.GetValueOrDefault(actor.Source)?.ToArray() ?? [], IsOwn(actor.Source))).ToArray();
            pendingCues.Clear();
            return updates;
        }
    }

    internal bool HasCueCapacity(Origin source)
    {
        lock (gate)
        {
            if (!pendingCues.TryGetValue(source, out var queued) || queued.Count < MaximumPendingCues) return true;
            RemoveExpiredCues(queued, DateTimeOffset.UtcNow);
            return queued.Count < MaximumPendingCues;
        }
    }

    private static void RemoveExpiredCues(Queue<MirrorEvent> queued, DateTimeOffset now)
    {
        for (int i = queued.Count; i > 0; --i)
        {
            var cue = queued.Dequeue();
            if (cue.ExpiresAt > now) queued.Enqueue(cue);
        }
    }

    internal void Own(Guid actor) => ownActors.TryAdd(actor, 0);
    internal void ApplyHostState(ActorState state)
    {
        lock (gate) actors[state.Source] = state;
    }
    internal ActorState? Read(Origin source)
    {
        lock (gate) return actors.GetValueOrDefault(source);
    }

    internal void Accept(RoomPacket packet)
    {
        lock (gate) AcceptPacket(packet);
    }

    private void AcceptPacket(RoomPacket packet)
    {
        if (packet.Type == "welcome")
        {
            room = packet.Room;
            member = packet.Member;
            pendingCues.Clear();
            cueCursors.Clear();
            Replace(packet.Snapshot);
        }
        else if (packet.Type == "snapshot") Replace(packet.Snapshot);
        else if (packet.Source is { } source && source.Room == room)
        {
            if (packet.Type == "remove" || packet.Type == "ack" && packet.ActorRemoved)
            {
                actors.Remove(source);
                pendingCues.Remove(source);
                cueCursors.Remove(source);
            }
            else if (packet.Type is ("delta" or "ack") && packet.Change is { } change)
            {
                var previous = actors.GetValueOrDefault(source);
                if (previous == null ? packet.Version <= 0 : packet.Version != previous.Version + 1)
                    throw new InvalidDataException("An actor version was skipped.");
                actors[source] = StarRoom.Merge(source, packet.Version, previous, change);
            }
            else if (packet.Type is ("cue" or "ack") && packet.Cue is { } cue && actors.TryGetValue(source, out var state) &&
                IsVisible(state) && packet.Version == state.Version && packet.Sequence > cueCursors.GetValueOrDefault(source) &&
                cue.LifetimeMilliseconds is >= 50 and <= StarRoom.MaximumCueMilliseconds)
            {
                var now = DateTimeOffset.UtcNow;
                if (!pendingCues.TryGetValue(source, out var queued)) pendingCues.Add(source, queued = new());
                if (queued.Count >= MaximumPendingCues) RemoveExpiredCues(queued, now);
                if (queued.Count >= MaximumPendingCues) throw new InvalidDataException("The actor room cue backlog is full.");
                queued.Enqueue(new(packet.Sequence, MirrorActorPlayback.CueKey, now.AddMilliseconds(cue.LifetimeMilliseconds), cue.Data));
                cueCursors[source] = packet.Sequence;
            }
        }
    }

    internal void Clear()
    {
        lock (gate) { actors.Clear(); pendingCues.Clear(); cueCursors.Clear(); room = member = Guid.Empty; }
    }

    private void Replace(ActorState[]? snapshot)
    {
        actors.Clear();
        if (snapshot != null)
            foreach (var actor in snapshot)
                if (actor.Source.Room == room) actors.Add(actor.Source, actor);
        foreach (var source in cueCursors.Keys.Where(source => !actors.ContainsKey(source)).ToArray())
        {
            cueCursors.Remove(source);
            pendingCues.Remove(source);
        }
    }
}
