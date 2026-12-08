using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Timeline;

namespace AaaP2p;

internal static class ResumeProbe
{
    internal static void Verify(Uri signal)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var host = new StarHost(signal, null, cue => AaaMirrorPayloads.ReadAnimationCue(cue).ActionTimelineId == 42);
        try
        {
            host.OpenAsync(ct).GetAwaiter().GetResult();
            using var guest = StarGuest.JoinAsync(signal, null, host.Code, new(), ct).GetAwaiter().GetResult();
            using var observer = StarGuest.JoinAsync(signal, null, host.Code, new(), ct).GetAwaiter().GetResult();
            Require(guest.ResumeCode != null && guest.ResumeCode != host.Code, "resumption is independent of the public invitation");
            using (var noIdentity = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                noIdentity.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    using var surprise = StarGuest.JoinAsync(signal, null, guest.ResumeCode!, new(), noIdentity.Token).GetAwaiter().GetResult();
                    throw new InvalidOperationException("The resume-only locator must not admit a new room member.");
                }
                catch (Exception error) when (error is IOException or System.Threading.Channels.ChannelClosedException or OperationCanceledException) { }
            }
            Require(host.ReadMembers().Length == 2, "the private resume locator does not create membership");
            StarGuest latest = guest;
            int resumes = 0, dropNextAck = 0, reconnectDelay = 0;
            var publisher = new AaaStarActorPublisher(guest, Resume, Read);
            var game = new TestGame { ModelsReady = true };
            using var editor = game.CreateEditor();
            var local = editor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Resumed actor" });
            using var source = new AaaMirrorActorSource(editor, local, _ => null);
            var role = Guid.NewGuid();
            var origin = new Origin(guest.Room, guest.Member, role);
            Require(source.TryCaptureProfile(role, "resume.lvb", "rig", [], out var profile), "source profile");
            try
            {
                DropAck();
                var declared = Publish();
                Require(declared is { Accepted: true, Sequence: 1, DeliverySequence: 1 },
                    "an accepted initial profile is recovered from a matching authoritative snapshot");
                Require(Next("delta").Version == 1, "initial publication was delivered once");

                game.SourceX = 22;
                Require(Publish() is { Accepted: true, Sequence: 2, DeliverySequence: 2 } &&
                    Next("delta").Version == 2, "next delta starts from the acknowledged snapshot");

                DropAck();
                Require(Cue("uncertain", 3000) is { Accepted: true, Sequence: 3 }, "uncertain cue receipt resumes the same command");
                Require(Next("cue").Sequence == 3, "a cue accepted before connection loss arrives once");
                Require(Cue("after", 3000) is { Accepted: true, Sequence: 4 } && Next("cue").Sequence == 4,
                    "no duplicate cue precedes the next event");

                Volatile.Write(ref reconnectDelay, 400);
                Volatile.Read(ref latest).Dispose();
                while (!publisher.Reconnecting) Task.Delay(5, ct).GetAwaiter().GetResult();
                Require(Cue("expired", 100) is { Accepted: true, Sequence: 5 }, "expired queued cue acknowledges a skipped sequence");
                Require(Cue("visible", 3000) is { Accepted: true, Sequence: 6 } && Next("cue").Sequence == 6,
                    "old cue was skipped without leaving a sequence gap");
                Volatile.Write(ref reconnectDelay, 0);

                DropAck();
                Require(publisher.RemoveActorAsync(role, ct).GetAwaiter().GetResult() is { Accepted: true, Sequence: 7 } &&
                    Next("remove").Source == origin && host.Read(origin) == null,
                    "withdrawing before an ACK is lost remains safely withdrawn after resume");
                Require(Volatile.Read(ref resumes) == 4 && Volatile.Read(ref latest).Member == guest.Member &&
                    host.ReadMembers().Any(member => member.Id == guest.Member && member.Connected),
                    "automatic resumes keep authenticated membership after each loss");
            }
            finally { publisher.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Console.WriteLine("PASS AAA automatic resume receipts: initial frame, exactly-once cue, expired cue skip and withdrawal across four connection losses");

            void DropAck() => Interlocked.Exchange(ref dropNextAck, 1);

            MirrorWriteResult Publish()
            {
                Require(source.TryCaptureFrame(profile!, false, out var frame), "source frame");
                return publisher.PublishAsync(profile!, frame!, ct).GetAwaiter().GetResult();
            }

            MirrorWriteResult Cue(string instance, int lifetime) =>
                publisher.PublishCueAsync(role, revision => AaaMirrorPayloads.AnimationCue(role, revision, instance,
                    new ActorAnimationKeyframe { ActionTimelineId = 42, Speed = 1 }, true), lifetime, ct).GetAwaiter().GetResult();

            RoomPacket Next(string type)
            {
                RoomPacket packet;
                do { packet = observer.ReadAsync(ct).GetAwaiter().GetResult(); } while (packet.Type != type);
                return packet;
            }

            async Task<StarGuest> Resume(StarGuest prior, CancellationToken token)
            {
                await Task.Delay(Volatile.Read(ref reconnectDelay), token);
                var renewed = await StarGuest.JoinAsync(signal, null, prior.ResumeCode!, prior.View, token,
                    prior.Member, prior.Resume, prior.Room, prior.HostKey);
                Volatile.Write(ref latest, renewed);
                Interlocked.Increment(ref resumes);
                return renewed;
            }

            async Task<RoomPacket> Read(StarGuest connection, CancellationToken token)
            {
                var packet = await connection.ReadAsync(token);
                if (packet.Type == "ack" && Interlocked.Exchange(ref dropNextAck, 0) != 0)
                    throw new IOException("Fixture: connection removed after the host committed, before the publisher read the ACK.");
                return packet;
            }
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
