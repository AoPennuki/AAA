using System.Net;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

namespace AaaP2p;

internal static class ActorFeedProbe
{
    internal static void Verify()
    {
        const string layout = "feed-fixture.lvb";
        const string rig = "fixture-rig";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var game = new TestGame { ModelsReady = true };
        var clock = new FeedClock();
        using var hostEditor = game.CreateEditor();
        using var guestEditor = game.CreateEditor();
        using var observerEditor = game.CreateEditor();
        var hostActor = hostEditor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Host" });
        var guestActor = guestEditor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Guest" });
        using var playback = new AaaRoomPlayback(observerEditor, _ => rig, id => id == 42);
        var host = new StarHost(null, null, ValidateAnimation);
        try
        {
            host.OpenAsync(ct).GetAwaiter().GetResult();
            var endpoint = host.EnableDirect(new(IPAddress.Loopback, 0)).ToString();
            using var publisherConnection = StarGuest.JoinDirectAsync(endpoint, null, host.Code, new(), ct).GetAwaiter().GetResult();
            using var observer = StarGuest.JoinDirectAsync(endpoint, null, host.Code, new(), ct).GetAwaiter().GetResult();
            var hostPublisher = new AaaStarActorPublisher(host);
            var guestPublisher = new AaaStarActorPublisher(publisherConnection);
            try
            {
                var hostRole = new Origin(observer.Room, Guid.Empty, Guid.NewGuid());
                var guestRole = new Origin(observer.Room, publisherConnection.Member, Guid.NewGuid());
                var hostFeed = new AaaMirrorActorFeed(hostPublisher, new(hostEditor, hostActor, _ => null),
                    hostRole.Actor, rig, [], clock: clock);
                var guestFeed = new AaaMirrorActorFeed(guestPublisher, new(guestEditor, guestActor, _ => null),
                    guestRole.Actor, rig, [], clock: clock);
                try
                {
                    Require(Advance(hostFeed) is { Accepted: true, DeliverySequence: 1 }, "host publishes through the same AAA feed");
                    Require(Advance(guestFeed) is { Accepted: true, DeliverySequence: 1 }, "guest first frame acknowledged");
                    ReadUntil(() => observer.View.Read(hostRole)?.Version == 1 && observer.View.Read(guestRole)?.Version == 1);
                    Require(publisherConnection.View.Visible.Single().Source == hostRole,
                        "the publishing connection receives host edits through the shared reader and hides itself");
                    Tick();
                    ulong guestNative = observerEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "Guest").Binding.GameObjectId;
                    ulong hostNative = observerEditor.ActorWorkspaceEntries.Single(actor => actor.DisplayName == "Host").Binding.GameObjectId;

                    Require(Advance(guestFeed) is { Sequence: 1, DeliverySequence: 1 }, "unchanged sample sends no new update");
                    game.SourceX = 34;
                    Require(Advance(guestFeed) is { Sequence: 2, DeliverySequence: 2 }, "root edit produces one state difference");
                    var root = ReadUntil(() => observer.View.Read(guestRole)?.Version == 2);
                    Require(root.Change?.Packets?.Fields.Keys.SequenceEqual(["root"]) == true &&
                        observer.View.Read(hostRole)?.Version == 1, "position update is an authoritative root-only change");

                    guestEditor.ManualActorAnimationFrame.ActionTimelineId = 42;
                    Require(guestEditor.ApplyManualActorAnimation() && guestEditor.ApplyManualActorAnimation(), "two native dispatch calls");
                    Require(Advance(guestFeed) is { Sequence: 2, DeliverySequence: 2 }, "motion frame stays unchanged");
                    var first = ReadPacket("cue");
                    var second = ReadPacket("cue");
                    Require(first.Sequence == 3 && second.Sequence == 4, "AAA feed assigns separate action dispatches");
                    Tick();
                    Require(game.Roots[guestNative].X == 34 && game.ActionCues.Count(item => item.Actor == guestNative && item.Action == 42) == 2,
                        "two same-ID starts and the root difference reach AAA output");

                    guestFeed.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    ReadUntil(() => observer.View.Read(guestRole) == null);
                    Tick();
                    Require(observerEditor.ActorWorkspaceEntries.Single().Binding.GameObjectId == hostNative &&
                        game.Deletions.Contains(guestNative) && publisherConnection.View.Read(hostRole) != null,
                        "stopping one source removes its target while the room and other feed continue");

                    var republished = new AaaMirrorActorFeed(guestPublisher, new(guestEditor, guestActor, _ => null),
                        guestRole.Actor, rig, [], clock: clock);
                    try
                    {
                        Require(Advance(republished) is { Accepted: true, Sequence: 6, DeliverySequence: 6 },
                            "same room can start sharing the same source again with a fresh, ordered baseline");
                        ReadUntil(() => observer.View.Read(guestRole)?.Version == 6);
                        Tick();
                        Require(observerEditor.ActorWorkspaceEntries.Count == 2 && game.Roots[hostNative].X == 2,
                            "republishing does not duplicate or rewrite the other actor");
                    }
                    finally { republished.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                }
                finally
                {
                    guestFeed.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    hostFeed.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                MirrorWriteResult Advance(AaaMirrorActorFeed feed)
                {
                    ct.ThrowIfCancellationRequested();
                    var before = feed.LastWrite;
                    clock.Step();
                    while (!feed.Advance(layout, poseMode: false))
                    {
                        if (feed.Fault is { } error) throw new InvalidOperationException("The AAA feed failed.", error);
                        Task.Delay(1, ct).GetAwaiter().GetResult();
                    }
                    while (ReferenceEquals(feed.LastWrite, before))
                    {
                        if (feed.Fault is { } error) throw new InvalidOperationException("The AAA feed failed.", error);
                        Task.Delay(1, ct).GetAwaiter().GetResult();
                    }
                    Require(feed.Fault == null && feed.LastWrite!.Accepted, "publish acknowledged by the host");
                    return feed.LastWrite!;
                }

                RoomPacket ReadUntil(Func<bool> ready)
                {
                    RoomPacket packet;
                    do { packet = observer.ReadAsync(ct).GetAwaiter().GetResult(); }
                    while (!ready());
                    return packet;
                }

                RoomPacket ReadPacket(string type)
                {
                    RoomPacket packet;
                    do { packet = observer.ReadAsync(ct).GetAwaiter().GetResult(); }
                    while (packet.Type != type);
                    return packet;
                }

                void Tick() => playback.Advance(observer.View, layout, DateTimeOffset.UtcNow);
            }
            finally
            {
                guestPublisher.DisposeAsync().AsTask().GetAwaiter().GetResult();
                hostPublisher.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Console.WriteLine("PASS AAA production actor feed through host-star: host/guest publication, root-only delta, real repeated actions, isolated stop and republish");
    }

    private static bool ValidateAnimation(MirrorActorCue cue) => cue.Kind switch
    {
        MirrorActorCueKind.AnimationStart => AaaMirrorPayloads.ReadAnimationCue(cue).ActionTimelineId > 0,
        MirrorActorCueKind.AnimationStop => AaaMirrorPayloads.ReadAnimationCue(cue).ActionTimelineId == 0,
        _ => false
    };

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private sealed class FeedClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Step() => Interlocked.Add(ref ticks, 100);
    }
}
