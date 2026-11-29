using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static AaaP2p.NativeRtc;

namespace AaaP2p;

internal sealed class PeerLink : IDisposable
{
    private const int Limit = RoomPacketWire.DataChannelBytes;
    private static readonly TimeSpan OptionalStunDeadline = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CompleteIceDeadline = TimeSpan.FromSeconds(10);

    private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<RoomPacket> packets = Channel.CreateBounded<RoomPacket>(128);
    private readonly StateCallback onState;
    private readonly StateCallback onGather;
    private readonly StateCallback onChannel;
    private readonly TransitionCallback onOpen;
    private readonly TransitionCallback onClose;
    private readonly MessageCallback onMessage;
    private readonly object nativeGate = new();
    private readonly object receiveGate = new();
    private readonly RoomPacketWire.Reader messages;
    private readonly int outgoingLimit;
    private readonly int peer;
    private int channel = -1;
    private int ended;
    private bool disposed;

    internal PeerLink(string? stun, bool host = false)
    {
        messages = new(host ? RoomPacketWire.GuestPacketBytes : RoomPacketWire.RoomSnapshotBytes);
        outgoingLimit = host ? RoomPacketWire.RoomSnapshotBytes : RoomPacketWire.GuestPacketBytes;
        onState = (_, state, _) => { if (state is 4 or 5) End(); };
        onGather = (_, state, _) => { if (state == 2) gathered.TrySetResult(); };
        onOpen = (_, _) => ready.TrySetResult();
        onClose = (_, _) => End();
        onMessage = OnMessage;
        onChannel = (_, received, _) => OnChannel(received);

        nint server = 0, servers = 0;
        try
        {
            if (stun != null)
            {
                server = Marshal.StringToCoTaskMemUTF8(stun);
                servers = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(servers, server);
            }
            peer = Check(rtcCreatePeerConnection(new Configuration
            {
                Servers = servers, ServerCount = server == 0 ? 0 : 1, DisableAutoNegotiation = 1,
                MaximumMessageSize = Limit,
            }), "create peer");
        }
        finally
        {
            Marshal.FreeCoTaskMem(server);
            Marshal.FreeHGlobal(servers);
        }

        try
        {
            Check(rtcSetStateChangeCallback(peer, onState), "state callback");
            Check(rtcSetGatheringStateChangeCallback(peer, onGather), "ICE callback");
            Check(rtcSetDataChannelCallback(peer, onChannel), "channel callback");
        }
        catch { Dispose(); throw; }
    }

    internal ChannelReader<RoomPacket> Incoming => packets.Reader;
    internal string SelectedPath
    {
        get
        {
            var local = new byte[2048];
            var remote = new byte[2048];
            lock (nativeGate)
            {
                if (disposed || rtcGetSelectedCandidatePair(peer, local, local.Length, remote, remote.Length) < 0)
                    return "unknown";
            }
            return $"{CandidateType(ReadUtf8(local))}/{CandidateType(ReadUtf8(remote))}";
        }
    }

    internal Task<string> OfferAsync(CancellationToken stop, bool optionalStun = false)
    {
        Attach(Check(rtcCreateDataChannel(peer, RoomPacketWire.ChannelLabel), "create channel"));
        return LocalDescriptionAsync("offer", stop, optionalStun);
    }

    internal Task<string> AnswerAsync(string offer, CancellationToken stop, bool optionalStun = false)
    {
        Check(rtcSetRemoteDescription(peer, offer, "offer"), "remote offer");
        return LocalDescriptionAsync("answer", stop, optionalStun);
    }

    internal void AcceptAnswer(string answer) => Check(rtcSetRemoteDescription(peer, answer, "answer"), "remote answer");
    internal Task WaitUntilOpenAsync(CancellationToken stop) => ready.Task.WaitAsync(stop);

    private async Task<string> LocalDescriptionAsync(string type, CancellationToken stop, bool optionalStun)
    {
        Check(rtcSetLocalDescription(peer, type), "local SDP");
        bool gatheringComplete = true;
        try
        {
            await gathered.Task.WaitAsync(optionalStun ? OptionalStunDeadline : CompleteIceDeadline, stop);
        }
        catch (TimeoutException) when (optionalStun && !stop.IsCancellationRequested)
        {
            // The native agent may still be resolving STUN. Use the local candidates already collected.
            gatheringComplete = false;
        }
        var bytes = new byte[Limit];
        Check(rtcGetLocalDescription(peer, bytes, bytes.Length), "read local SDP");
        string description = ReadUtf8(bytes);
        if (!gatheringComplete && !description.Contains("\na=candidate:", StringComparison.Ordinal))
            throw new IOException("No local ICE candidate could be gathered.");
        return description;
    }

    internal bool Send(RoomPacket packet)
    {
        lock (nativeGate)
        {
            int active = Volatile.Read(ref channel);
            if (disposed || Volatile.Read(ref ended) != 0 || active < 0 || !rtcIsOpen(active)) return false;
            return RoomPacketWire.TrySend(packet, rtcGetBufferedAmount(active), outgoingLimit,
                chunk => rtcSendMessage(active, chunk, chunk.Length) >= 0);
        }
    }

    private void OnChannel(int incoming)
    {
        var name = new byte[64];
        if (rtcGetDataChannelLabel(incoming, name, name.Length) < 0 || ReadUtf8(name) != RoomPacketWire.ChannelLabel ||
            Volatile.Read(ref ended) != 0 || Volatile.Read(ref channel) >= 0)
        {
            rtcClose(incoming);
            return;
        }
        try { Attach(incoming); }
        catch (IOException) { End(); }
    }

    private void Attach(int id)
    {
        if (Interlocked.CompareExchange(ref channel, id, -1) != -1) throw new IOException("Duplicate channel.");
        Check(rtcSetMessageCallback(id, onMessage), "message callback");
        Check(rtcSetClosedCallback(id, onClose), "closed callback");
        Check(rtcSetOpenCallback(id, onOpen), "open callback");
        if (rtcIsOpen(id)) ready.TrySetResult();
    }

    private void OnMessage(int id, nint pointer, int length, nint context)
    {
        if (Volatile.Read(ref ended) != 0) return;
        if (length is <= 0 or > Limit || pointer == 0) { End(); return; }
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        try
        {
            lock (receiveGate)
                if (messages.Add(bytes) is { } packet && !packets.Writer.TryWrite(packet)) End();
        }
        catch (JsonException) { End(); }
    }

    private void End()
    {
        if (Interlocked.Exchange(ref ended, 1) != 0) return;
        packets.Writer.TryComplete();
        ready.TrySetException(new IOException("Native DataChannel closed."));
        gathered.TrySetException(new IOException("Native ICE gathering closed."));
    }

    public void Dispose()
    {
        lock (nativeGate)
        {
            if (disposed) return;
            disposed = true;
        }
        End();
        int active = Volatile.Read(ref channel);
        if (active >= 0) rtcDeleteDataChannel(active);
        rtcDeletePeerConnection(peer);
        GC.KeepAlive(this);
    }

    private static int Check(int result, string operation) => result >= 0 ? result :
        throw new IOException($"libdatachannel {operation} returned {result}.");

    private static string CandidateType(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(word => word != "typ").Skip(1).FirstOrDefault() switch
        {
            "host" => "host",
            "srflx" => "srflx",
            "prflx" => "prflx",
            "relay" => "relay",
            _ => "unknown"
        };

    private static string ReadUtf8(byte[] buffer) => Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
}
