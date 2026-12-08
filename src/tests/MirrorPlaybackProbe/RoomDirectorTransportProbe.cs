using System.Security.Cryptography;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;

internal static class RoomDirectorTransportProbe
{
    private const string Layout = "director-probe.lvb";

    internal static async Task RunAsync(Uri relay)
    {
        CheckClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        string digest = Convert.ToHexString(SHA256.HashData("same saved project"u8));
        string different = Convert.ToHexString(SHA256.HashData("different project"u8));
        using var hostEditor = new TestGame().CreateEditor();
        using var guestEditor = new TestGame().CreateEditor();
        using var proxy = new NetworkDropProxy(relay);
        await using var host = await AaaMirrorRoomSession.OpenHostAsync(hostEditor, relay, cancellation: token);
        var invite = await host.Member.OpenNetworkRoomAsync(token);
        var member = new MirrorRoomMember(proxy.Endpoint, invite.RoomCode, "Director guest");
        Require(await member.EnterNetworkRoomAsync(invite, token), "guest joins over independently interruptible sockets");
        await using var guest = await AaaMirrorRoomSession.OpenMemberAsync(guestEditor, member, cancellation: token);

        await host.Member.ReadRosterAsync(token);
        Require(host.Member.TryReadRelayTime(out _), "the authenticated roster establishes the host relay clock");
        var play = new RoomDirectorCommand(RoomDirectorOperation.Play, digest, Layout, 2f, true);
        var published = await host.PublishDirectorTransportAsync(play, 0, token);
        Require(published is { Accepted: true, ProjectRevision: > 0 }, "host publishes a revisioned play command");
        long version = published.ProjectRevision!.Value;
        await Until(() => Guest().Revision == version);
        Require(Guest().Status == AaaDirectorTransportStatus.WaitingForClock,
            "a verified project and loaded layout still wait for a relay clock sample");
        Require(guest.ReadDirectorTransport(different).Status == AaaDirectorTransportStatus.ProjectMismatch,
            "a different project digest cannot produce a playable cursor");
        guest.Advance(default, null);
        Require(Guest().Status == AaaDirectorTransportStatus.LayoutMismatch,
            "an unloaded or different layout cannot produce a playable cursor");

        await member.ReadRosterAsync(token);
        await host.Member.ReadRosterAsync(token);
        await Until(() => Guest().Status == AaaDirectorTransportStatus.Scheduled);
        Require(Guest().DelayMs is > 0 and <= RoomDirectorSchedule.LeadMilliseconds + 100,
            "receipt schedules the play command in the future on the relay clock");
        await Until(() => Guest() is { Status: AaaDirectorTransportStatus.Current, Playing: true, PositionSeconds: >= 2f } &&
            host.ReadDirectorTransport(digest).Status == AaaDirectorTransportStatus.Current);
        var guestTime = Guest().PositionSeconds!.Value;
        var hostTime = host.ReadDirectorTransport(digest).PositionSeconds;
        Console.WriteLine($"METRICS hostPlayhead={hostTime:F3} guestPlayhead={guestTime:F3}");
        Require(hostTime.HasValue && Math.Abs(hostTime.Value - guestTime) < .080f,
            "both clients calculate the same running playhead without streaming animation frames");
        await Task.Delay(60, token);
        Require(Guest().PositionSeconds > guestTime, "sampling the playhead continues independently of incoming messages");

        var intruder = new MirrorRoomMember(relay, invite.RoomCode, "Director permissions probe");
        Require(await intruder.EnterNetworkRoomAsync(invite, token), "second member joins to exercise permissions");
        using (var memberPublisher = await MirrorPublisher.ConnectMemberAsync(intruder, token))
            Require((await memberPublisher.PublishDirectorTransportAsync(play, version, token)) is { Accepted: false },
                "relay rejects a member publisher's director transport command");
        using (var writer = await host.OpenProjectEditorAsync(token))
            Require((await writer.UpsertAsync(RoomDirectorSchedule.Key, version, TransportSocket.PayloadElement(play), token)) is { Accepted: false } &&
                (await writer.RemoveAsync(RoomDirectorSchedule.Key, version, token)) is { Accepted: false },
                "generic editor writes and deletes cannot bypass the director authority");
        Require((await host.PublishDirectorTransportAsync(play, 0, token)) is { Accepted: false, ProjectRevision: > 0 } &&
            Guest().Revision == version, "a stale host write cannot replace the current version");

        await Publish(RoomDirectorOperation.Pause, 2.5f, false);
        await Until(() => Guest() is { Status: AaaDirectorTransportStatus.Current, Playing: false, PositionSeconds: 2.5f } v && v.Revision == version);
        Require(Guest().Operation == RoomDirectorOperation.Pause, "pause holds the confirmed playhead");
        await Publish(RoomDirectorOperation.Seek, 7f, false);
        await Until(() => Guest() is { Status: AaaDirectorTransportStatus.Current, PositionSeconds: 7f } v && v.Revision == version);
        Require(Guest().Operation == RoomDirectorOperation.Seek && !Guest().Playing, "seek advances the paused playhead once");

        proxy.Disconnect();
        await Publish(RoomDirectorOperation.Stop, 0f, false);
        await Until(() => Guest() is { Status: AaaDirectorTransportStatus.Current, PositionSeconds: 0f } v && v.Revision == version);
        Require(Guest().Operation == RoomDirectorOperation.Stop && !Guest().Playing,
            "the latest stop survives a TCP interruption and replaces the previous seek");

        using var laterEditor = new TestGame().CreateEditor();
        var fresh = new MirrorRoomMember(relay, invite.RoomCode, "Late director viewer");
        Require(await fresh.EnterNetworkRoomAsync(invite, token), "late member joins the same project session");
        await using var later = await AaaMirrorRoomSession.OpenMemberAsync(laterEditor, fresh, cancellation: token);
        await fresh.ReadRosterAsync(token);
        await Until(() =>
        {
            later.Advance(DateTimeOffset.UtcNow, Layout);
            return later.ReadDirectorTransport(digest) is { Operation: RoomDirectorOperation.Stop, PositionSeconds: 0f } row &&
                row.Revision == version;
        });
        Require(later.ReadDirectorTransport(digest).Revision == version, "late join reads the authoritative in-room stop checkpoint");

        AaaDirectorTransportSample Guest() => guest.ReadDirectorTransport(digest);

        async Task Publish(RoomDirectorOperation operation, float seconds, bool playing)
        {
            var ack = await host.PublishDirectorTransportAsync(play with
            {
                Operation = operation, PositionSeconds = seconds, Playing = playing
            }, version, token);
            if (!ack.Accepted || ack.ProjectRevision is not { } next || next <= version)
                throw new InvalidOperationException($"Rejected {operation}: {ack.Reason}");
            version = next;
        }

        async Task Until(Func<bool> predicate)
        {
            do
            {
                host.Advance(DateTimeOffset.UtcNow, Layout);
                guest.Advance(DateTimeOffset.UtcNow, Layout);
                if (predicate()) return;
                if (guest.Fault is { } failure) throw new IOException("Director guest faulted.", failure);
                await Task.Delay(5, token);
            } while (true);
        }
    }

    private static void CheckClock()
    {
        var clock = new RoomDirectorClock();
        Require(!clock.TryEstimate(0, out _), "clock is unavailable without a relay response");
        clock.Observe(1000, 1040, 4020);
        clock.Observe(1100, 1250, 4625);
        Require(clock.TryEstimate(1300, out var estimate) && estimate == 4300,
            "the lightest recent round trip rejects an asymmetric timing outlier");
        clock.Observe(1400, 1410, 4305);
        Require(clock.TryEstimate(1410, out var corrected) && corrected == 4399 &&
            clock.TryEstimate(1510, out var next) && next == 4489,
            "a better low-latency offset corrects gradually without reversing the relay playhead");
        Require(!clock.TryEstimate(6500, out _), "clock estimates expire when the connection no longer updates them");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
