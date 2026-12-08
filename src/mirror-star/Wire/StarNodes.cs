using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using TimelineRecorder.Mirror.V3;

namespace AaaP2p;

internal enum RoomSignalingRoute { DirectTcp, Rendezvous }

internal readonly record struct PeerAdmission(RoomSignalingRoute Signaling, bool Hosting, bool Resumed, string IcePath);

internal sealed class StarHost(Uri? service, string? stun, Func<MirrorActorCue, bool>? validateCue = null,
    Action<PeerAdmission>? onAdmitted = null) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly StarRoom room = new(validateCue);
    private readonly HostIdentity identity = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim control = new(1);
    private readonly SemaphoreSlim pending = new(7);
    private readonly ConcurrentDictionary<PeerLink, byte> links = new();
    private const int CodeLifetimeMilliseconds = 15 * 60 * 1000;
    private Advertisement? advertisement;
    private Advertisement? resumeAdvertisement;
    private TcpListener? direct;
    private Task? directLoop;
    internal string Code => advertisement?.Code.Text ?? throw new InvalidOperationException("Room is closed.");
    internal string? ActiveCode => advertisement is { } current && !current.Token.IsCancellationRequested &&
        current.ExpiresAt > Environment.TickCount64 && current.Completion is not { IsCompleted: true } ? current.Code.Text : null;
    internal PhantomView View => room.HostView;

    internal async Task OpenAsync(CancellationToken stop)
    {
        await EnsureResumeAdvertisementAsync(stop);
        await RotateAsync(stop);
    }
    internal Task RefreshCodeAsync(CancellationToken stop) => RotateAsync(stop);

    internal RoomMember[] ReadMembers()
    {
        lock (gate) return room.ReadMembers();
    }

    internal async Task<bool> KickAsync(Guid member, CancellationToken stop)
    {
        lock (gate)
        {
            if (!room.Kick(member)) return false;
            // A removed user must not be able to choose a new identity using the old shared code.
            advertisement?.Stop.Cancel();
        }
        await RotateAsync(stop);
        return true;
    }

    internal void Publish(Guid actor, long sequence, ActorChange change)
        => Commit(new("change") { Actor = actor, Sequence = sequence, Change = change });

    internal RoomPacket Commit(RoomPacket packet)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
            return room.CommitHost(packet);
        }
    }

    internal ActorState? Read(Origin source)
    {
        lock (gate) return room.Read(source);
    }

    private async Task RotateAsync(CancellationToken stop)
    {
        await control.WaitAsync(stop);
        try
        {
            var next = await RegisterAsync(null, resumeOnly: false, stop);
            lock (gate)
            {
                advertisement?.Stop.Cancel();
                advertisement = next;
            }
            if (next.Socket is { } socket) next.Completion = AcceptOffersAsync(next, socket);
        }
        finally { control.Release(); }
    }

    private async Task EnsureResumeAdvertisementAsync(CancellationToken stop)
    {
        await control.WaitAsync(stop);
        try
        {
            var prior = resumeAdvertisement;
            if (prior != null && !prior.Token.IsCancellationRequested &&
                (service == null || prior.Completion is { IsCompleted: false })) return;
            if (prior?.Completion is { } finished) await finished.WaitAsync(stop);
            var next = await RegisterAsync(prior, resumeOnly: true, stop);
            lock (gate) resumeAdvertisement = next;
            if (next.Socket is { } socket) next.Completion = AcceptOffersAsync(next, socket);
        }
        finally { control.Release(); }
    }

    private async Task RestorePublicAdvertisementAsync(CancellationToken stop)
    {
        if (service == null) return;
        await control.WaitAsync(stop);
        try
        {
            var prior = advertisement;
            if (prior is not { Completion.IsCompleted: true } ||
                prior.Token.IsCancellationRequested || prior.ExpiresAt <= Environment.TickCount64) return;
            var next = await RegisterAsync(prior, resumeOnly: false, stop);
            lock (gate)
            {
                // Revocation may cancel the invitation while the network registration is in flight.
                if (advertisement != prior || prior.Token.IsCancellationRequested || next.ExpiresAt <= Environment.TickCount64)
                {
                    next.Stop.Cancel();
                    next.Socket?.Dispose();
                    next.Stop.Dispose();
                    return;
                }
                advertisement = next;
                next.Completion = AcceptOffersAsync(next, next.Socket!);
            }
            Console.WriteLine("SIGNAL_PUBLIC_RESTORED");
        }
        finally { control.Release(); }
    }

    private async Task<Advertisement> RegisterAsync(Advertisement? prior, bool resumeOnly, CancellationToken stop)
    {
        using var registration = CancellationTokenSource.CreateLinkedTokenSource(stop, lifetime.Token);
        byte[] salt;
        MatchCode code;
        if (prior == null) code = identity.NewCode(out salt);
        else { code = prior.Code; salt = prior.Salt; }
        long expiresAt = resumeOnly && service == null ? long.MaxValue :
            prior != null && !resumeOnly ? prior.ExpiresAt : Environment.TickCount64 + CodeLifetimeMilliseconds;
        ClientWebSocket? socket = null;
        if (service != null)
        {
            socket = SignalClient.Open(service);
            try
            {
                await socket.ConnectAsync(code.Endpoint(service, "host"), registration.Token);
                registration.Token.ThrowIfCancellationRequested();
            }
            catch { socket.Dispose(); throw; }
        }
        var next = new Advertisement(code, salt, socket, resumeOnly, expiresAt, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        if (expiresAt != long.MaxValue)
            next.Stop.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, expiresAt - Environment.TickCount64)));
        return next;
    }

    private async Task AcceptOffersAsync(Advertisement current, ClientWebSocket socket)
    {
        try
        {
            while (await SignalWire.ReceiveAsync(socket, current.Token) is { } offer)
            {
                if (!pending.Wait(0)) continue;
                _ = Task.Run(() => NegotiateAsync(current, offer, RoomSignalingRoute.Rendezvous, stun, async (answer, token) =>
                {
                    await current.Sends.WaitAsync(token);
                    try { await SignalWire.SendAsync(socket, answer, token); }
                    finally { current.Sends.Release(); }
                }));
            }
        }
        catch (Exception error) when (Expected(error))
        {
            if (!current.Token.IsCancellationRequested) Console.WriteLine("SIGNAL_CLOSED");
        }
        finally { socket.Dispose(); }
    }

    internal IPEndPoint EnableDirect(IPEndPoint address)
    {
        ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
        if (direct != null) throw new InvalidOperationException("Direct listener already open.");
        var listener = new TcpListener(address);
        try
        {
            listener.ExclusiveAddressUse = true;
            if (address.Address.Equals(IPAddress.IPv6Any)) listener.Server.DualMode = true;
            listener.Start(7);
        }
        catch { listener.Stop(); throw; }
        direct = listener;
        directLoop = AcceptDirectAsync(listener);
        return (IPEndPoint)listener.LocalEndpoint;
    }

    private async Task AcceptDirectAsync(TcpListener listener)
    {
        long window = Environment.TickCount64;
        int attempts = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(lifetime.Token);
                long now = Environment.TickCount64;
                if (now - window >= 10_000) { window = now; attempts = 0; }
                if (++attempts > 32 || !pending.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(() => HandleDirectAsync(client));
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task HandleDirectAsync(TcpClient client)
    {
        using (client)
        {
            DirectSignal.Offer offer;
            Advertisement? current;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                offer = await DirectSignal.ReadOfferAsync(client.GetStream(), deadline.Token);
                lock (gate)
                    current = advertisement?.Code.Locator == offer.Locator ? advertisement :
                        resumeAdvertisement?.Code.Locator == offer.Locator ? resumeAdvertisement : null;
            }
            catch (Exception error) when (Expected(error))
            {
                pending.Release();
                return;
            }
            if (current == null || current.Token.IsCancellationRequested ||
                current.ExpiresAt <= Environment.TickCount64)
            {
                pending.Release();
                return;
            }
            string? directStun = DirectSignal.IsPublicPeer(client) ? stun : null;
            await NegotiateAsync(current, offer.Message, RoomSignalingRoute.DirectTcp, directStun, async (answer, token) =>
            {
                await DirectSignal.WriteAsync(client.GetStream(), answer, token);
                client.Dispose();
            });
        }
    }

    private async Task NegotiateAsync(Advertisement current, SignalMessage offer, RoomSignalingRoute signaling, string? iceServer,
        Func<SignalMessage, CancellationToken, ValueTask> sendAnswer)
    {
        PeerLink? link = null;
        Guid member = Guid.Empty;
        bool resumed = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(24));
            string sdp = MatchCode.RequireFingerprint(current.Code.Open(offer, "offer"));
            link = new(iceServer, host: true);
            links.TryAdd(link, 0);
            var answerSdp = await link.AnswerAsync(sdp, timeout.Token,
                optionalStun: iceServer != null && signaling == RoomSignalingRoute.DirectTcp);
            var answer = current.Code.Seal(offer.Peer, "answer", identity.Sign(current.Salt, offer.Peer, answerSdp));
            await sendAnswer(answer, timeout.Token);
            await link.WaitUntilOpenAsync(timeout.Token);
            var hello = await link.Incoming.ReadAsync(timeout.Token);
            resumed = hello.Member != Guid.Empty;
            lock (gate)
            {
                var published = current.ResumeOnly ? resumeAdvertisement : advertisement;
                if (published == current && !current.Token.IsCancellationRequested && current.ExpiresAt > Environment.TickCount64)
                    member = room.Attach(link, hello, resumeAdvertisement?.Code.Text, current.ResumeOnly);
            }
            if (member == Guid.Empty && hello.Member != Guid.Empty && link.Send(new("resume-denied")))
            {
                using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                confirmation.CancelAfter(TimeSpan.FromMilliseconds(500));
                try { await link.Incoming.WaitToReadAsync(confirmation.Token); }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception error) when (Expected(error) || error is CryptographicException ||
            error is System.Threading.Channels.ChannelClosedException) { }
        finally { pending.Release(); }

        if (link == null) return;
        try
        {
            if (member == Guid.Empty) return;
            string path = link.SelectedPath;
            if (onAdmitted == null) Console.WriteLine($"CONNECTED member={member:N} ICE={path} TURN=off");
            else onAdmitted(new(signaling, Hosting: true, resumed, path));
            await foreach (var message in link.Incoming.ReadAllAsync(lifetime.Token))
                lock (gate) room.Accept(member, link, message);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lock (gate) room.Detach(member, link);
            link.Dispose();
            links.TryRemove(link, out _);
        }
    }

    internal async Task MaintainAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        int ticks = 0;
        while (await timer.WaitForNextTickAsync(stop))
        {
            lock (gate)
            {
                room.Sweep();
                if (++ticks % 15 == 0) room.PublishSnapshots();
            }
            await RecoverAsync(EnsureResumeAdvertisementAsync);
            await RecoverAsync(RestorePublicAdvertisementAsync);
        }

        async Task RecoverAsync(Func<CancellationToken, Task> reopen)
        {
            using var refresh = CancellationTokenSource.CreateLinkedTokenSource(stop);
            refresh.CancelAfter(TimeSpan.FromSeconds(3));
            try { await reopen(refresh.Token); }
            catch (Exception error) when (Expected(error) && !stop.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        direct?.Stop();
        if (directLoop != null) await directLoop;
        foreach (var link in links.Keys) link.Dispose();
        if (advertisement?.Completion != null) await advertisement.Completion;
        if (resumeAdvertisement?.Completion != null) await resumeAdvertisement.Completion;
        identity.Dispose();
    }

    private static bool Expected(Exception error) => error is OperationCanceledException or WebSocketException or
        IOException or SocketException or TimeoutException or ObjectDisposedException or System.Text.Json.JsonException or InvalidOperationException or FormatException;

    private sealed record Advertisement(MatchCode Code, byte[] Salt, ClientWebSocket? Socket, bool ResumeOnly,
        long ExpiresAt, CancellationTokenSource Stop)
    {
        internal CancellationToken Token { get; } = Stop.Token;
        internal SemaphoreSlim Sends { get; } = new(1);
        internal Task? Completion { get; set; }
    }
}

internal sealed class RoomResumeDeniedException : IOException
{
    internal RoomResumeDeniedException() : base("The room no longer authorizes this member.") { }
}

internal sealed class StarGuest : IDisposable
{
    private readonly PeerLink link;
    internal PhantomView View { get; }
    internal Guid Room { get; }
    internal Guid Member { get; }
    internal string Resume { get; }
    internal string? ResumeCode { get; }
    internal string HostKey { get; }
    internal string SelectedPath => link.SelectedPath;

    private StarGuest(PeerLink link, RoomPacket admitted, PhantomView view, string hostKey)
    {
        this.link = link;
        View = view;
        Room = admitted.Room;
        Member = admitted.Member;
        Resume = admitted.Resume!;
        ResumeCode = admitted.ResumeCode;
        HostKey = hostKey;
        view.Accept(admitted);
    }

    internal static async Task<StarGuest> JoinAsync(Uri service, string? stun, string text, PhantomView view,
        CancellationToken stop, Guid member = default, string? resume = null, Guid priorRoom = default, string? priorHost = null,
        Action<PeerAdmission>? onAdmitted = null) =>
        await JoinCoreAsync(stun, MatchCode.Parse(text), view, stop, member, resume, priorRoom, priorHost,
            RoomSignalingRoute.Rendezvous, async (code, offer) =>
        {
            using var socket = SignalClient.Open(service);
            await socket.ConnectAsync(code.Endpoint(service, "join"), stop);
            await SignalWire.SendAsync(socket, offer, stop);
            var answer = await SignalWire.ReceiveAsync(socket, stop) ?? throw new IOException("No matching response from the host.");
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Signaling complete", stop);
            return answer;
        }, onAdmitted: onAdmitted);

    internal static async Task<StarGuest> JoinDirectAsync(string address, string? stun, string text, PhantomView view,
        CancellationToken stop, Guid member = default, string? resume = null, Guid priorRoom = default, string? priorHost = null,
        Action<DirectJoinPhase>? onPhase = null, Action<PeerAdmission>? onAdmitted = null)
    {
        var code = MatchCode.Parse(text);
        onPhase?.Invoke(DirectJoinPhase.TcpConnect);
        using var client = await DirectSignal.ConnectAsync(address, stop);
        string? directStun = DirectSignal.IsPublicPeer(client) ? stun : null;
        onPhase?.Invoke(DirectJoinPhase.LocalIce);
        return await JoinCoreAsync(directStun, code, view, stop, member, resume, priorRoom, priorHost,
            RoomSignalingRoute.DirectTcp, (invitation, offer) =>
            {
                onPhase?.Invoke(DirectJoinPhase.SignalReply);
                return DirectSignal.ExchangeAsync(client, invitation.Locator, offer, stop);
            }, onPhase, onAdmitted);
    }

    private static async Task<StarGuest> JoinCoreAsync(string? stun, MatchCode code, PhantomView view,
        CancellationToken stop, Guid member, string? resume, Guid priorRoom, string? priorHost,
        RoomSignalingRoute signaling, Func<MatchCode, SignalMessage, Task<SignalMessage>> exchange,
        Action<DirectJoinPhase>? onPhase = null, Action<PeerAdmission>? onAdmitted = null)
    {
        var link = new PeerLink(stun);
        try
        {
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var offer = await link.OfferAsync(stop, optionalStun: stun != null && signaling == RoomSignalingRoute.DirectTcp);
            var response = await exchange(code, code.Seal(id, "offer", offer));
            onPhase?.Invoke(DirectJoinPhase.HostProof);
            if (response.Peer != id) throw new IOException("No matching response from the host.");
            var proof = HostIdentity.Verify(code, id, code.Open(response, "answer"), priorHost);
            link.AcceptAnswer(proof.Sdp);
            onPhase?.Invoke(DirectJoinPhase.UdpChannel);
            await link.WaitUntilOpenAsync(stop);
            onPhase?.Invoke(DirectJoinPhase.Membership);
            if (!link.Send(new("hello") { Member = member, Resume = resume })) throw new IOException("Host connection is closed.");
            var welcome = await link.Incoming.ReadAsync(stop);
            if (welcome.Type == "resume-denied" && member != Guid.Empty) throw new RoomResumeDeniedException();
            if (welcome.Type != "welcome" || welcome.Member == Guid.Empty || welcome.Room == Guid.Empty ||
                welcome.Resume is not { Length: 64 } ||
                member != Guid.Empty && (welcome.Member != member || welcome.Room != priorRoom))
                throw new InvalidDataException("Host did not confirm the requested membership.");
            var guest = new StarGuest(link, welcome, view, proof.HostKey);
            onAdmitted?.Invoke(new(signaling, Hosting: false, member != Guid.Empty, link.SelectedPath));
            return guest;
        }
        catch { link.Dispose(); throw; }
    }

    internal void Send(RoomPacket packet)
    {
        if (!link.Send(packet)) throw new IOException("Direct connection is closed or busy.");
    }

    internal void Publish(Guid actor, long sequence, ActorChange change)
    {
        SendPublication(new("change") { Actor = actor, Sequence = sequence, Change = change });
    }

    internal void SendPublication(RoomPacket packet)
    {
        if (packet.Type == "change") View.Own(packet.Actor);
        Send(packet);
    }

    internal void PublishCue(Guid actor, long sequence, MirrorActorCue cue, int lifetimeMilliseconds) =>
        Send(new("cue") { Actor = actor, Sequence = sequence, Cue = new(MirrorActorPackets.Cue(cue), lifetimeMilliseconds) });

    internal async Task<RoomPacket> ReadAsync(CancellationToken stop)
    {
        var message = await link.Incoming.ReadAsync(stop);
        View.Accept(message);
        return message;
    }

    public void Dispose() => link.Dispose();
}
