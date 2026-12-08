#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TimelineRecorder.Mirror.V3;

namespace AaaP2p;

// All actor feeds for a room share one publisher and one guest connection reader.
internal sealed class AaaStarActorPublisher : IMirrorActorPublisher, IAsyncDisposable
{
    private sealed record Publication(long Input, long Version, long ProfileRevision, ActorPacketState? State);
    private sealed class Pending(StarGuest connection, Guid role, long sequence)
    {
        internal StarGuest Connection { get; } = connection;
        internal Guid Role { get; } = role;
        internal long Sequence { get; } = sequence;
        internal TaskCompletionSource<RoomPacket> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly Publication Empty = new(0, 0, 0, null);
    private readonly Dictionary<Guid, Publication> confirmed = new();
    private readonly SemaphoreSlim serial = new(1);
    private readonly CancellationTokenSource stop = new();
    private readonly StarHost? host;
    private readonly object connectionGate = new();
    private readonly StarGuest? initialGuest;
    private readonly Func<StarGuest, CancellationToken, Task<StarGuest>>? resume;
    private readonly Func<StarGuest, CancellationToken, Task<RoomPacket>> readPacket = static (guest, token) => guest.ReadAsync(token);
    private readonly Task? reader;
    private StarGuest? activeGuest;
    private TaskCompletionSource<StarGuest>? ready;
    private Pending? pending;
    private TaskCompletionSource<bool>? departure;
    private Exception? fault;
    private int leaving;
    private int disposed;

    internal AaaStarActorPublisher(StarHost host) => this.host = host;

    internal AaaStarActorPublisher(StarGuest guest, Func<StarGuest, CancellationToken, Task<StarGuest>>? resume = null,
        Func<StarGuest, CancellationToken, Task<RoomPacket>>? readPacket = null)
    {
        initialGuest = activeGuest = guest;
        this.resume = resume;
        if (readPacket != null) this.readPacket = readPacket;
        reader = MaintainGuestAsync(guest, stop.Token);
    }

    public Exception? Fault => Volatile.Read(ref fault);
    internal bool Reconnecting
    {
        get { lock (connectionGate) return resume != null && activeGuest == null && Fault == null; }
    }

    public Task<MirrorWriteResult> PublishAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        CancellationToken cancellation = default) => RunAsync(async () =>
    {
        Guid role = profile.RoleId;
        var current = Read(role);
        var next = ActorPacketPort.Encode(profile, frame);
        var patch = ActorPacketPort.Difference(current.State, next);
        if (patch == null) return Result(true, current);

        var accepted = await SubmitAsync(new("change") { Actor = role, Sequence = current.Input + 1, Change = new(Packets: patch) });
        if (accepted.Type != "ack") return Result(false, current);
        var snapshot = accepted.Duplicate ? ReadResumedState(role, accepted.Version) : null;
        long revision = snapshot?.ProfileRevision ??
            (accepted.Change?.Packets?.Profile != null ? accepted.Version : current.ProfileRevision);
        if (revision <= 0 || accepted.Version < revision)
            throw new InvalidDataException("The host did not confirm the actor profile.");
        var canonical = snapshot?.Packets ?? (accepted.Change?.Packets is { } confirmedPatch
            ? ActorPacketPort.Apply(role, current.State, confirmedPatch) : current.State);
        if (canonical == null) throw new InvalidDataException("The host did not confirm the first actor frame.");
        var committed = new Publication(accepted.Sequence, accepted.Version, revision, canonical);
        confirmed[role] = committed;
        return Result(true, committed);
    }, cancellation);

    public Task<MirrorWriteResult> PublishCueAsync(Guid role, Func<long, MirrorActorCue> createCue, int lifetimeMs,
        CancellationToken cancellation = default) => RunAsync(async () =>
    {
        var current = Read(role);
        if (current.State == null) throw new InvalidOperationException("Publish the actor profile before sending a cue.");
        var cue = createCue(current.ProfileRevision);
        var accepted = await SubmitAsync(new("cue") { Actor = role, Sequence = current.Input + 1,
            Cue = new(MirrorActorPackets.Cue(cue), lifetimeMs) });
        if (accepted.Type != "ack") return Result(false, current);
        var committed = current with { Input = accepted.Sequence };
        confirmed[role] = committed;
        return Result(true, committed);
    }, cancellation);

    public Task<MirrorWriteResult> RemoveActorAsync(Guid role, CancellationToken cancellation = default) => RunAsync(async () =>
    {
        var current = Read(role);
        if (current.State == null) return Result(true, current);
        var accepted = await SubmitAsync(new("unpublish") { Actor = role, Sequence = current.Input + 1 });
        if (accepted.Type != "ack" || !accepted.ActorRemoved) return Result(false, current);
        var removed = Empty with { Input = accepted.Sequence };
        confirmed[role] = removed;
        return Result(true, removed);
    }, cancellation);

    private Publication Read(Guid role) => confirmed.GetValueOrDefault(role) ?? Empty;

    private ActorState ReadResumedState(Guid role, long version)
    {
        var guest = initialGuest ?? throw new InvalidOperationException("Only remote publications can be resumed.");
        return guest.View.Read(new(guest.Room, guest.Member, role)) is { Packets: not null } state && state.Version == version
            ? state : throw new InvalidDataException("The resumed actor snapshot did not match the acknowledged version.");
    }

    private static MirrorWriteResult Result(bool accepted, Publication state) =>
        new(accepted, state.Input, state.ProfileRevision, accepted ? null : "The room host rejected the actor publication.")
        { DeliverySequence = state.Version };

    private async Task<MirrorWriteResult> RunAsync(Func<Task<MirrorWriteResult>> command, CancellationToken cancellation)
    {
        await serial.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Fault is { } error) throw new IOException("The room publisher has stopped.", error);
            return await command().ConfigureAwait(false);
        }
        finally { serial.Release(); }
    }

    private async Task<RoomPacket> SubmitAsync(RoomPacket command)
    {
        if (host != null) return host.Commit(command);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            var connection = await WaitForConnectionAsync().ConfigureAwait(false);
            var request = new Pending(connection, command.Actor, command.Sequence);
            lock (connectionGate)
            {
                if (connection != activeGuest) continue;
                pending = request;
            }
            try
            {
                connection.SendPublication(AtRetryTime(command, started));
                return await request.Receipt.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsConnectionFailure(error) && !stop.IsCancellationRequested)
            {
                Disconnect(connection, error);
                if (resume == null)
                {
                    SetFault(error);
                    throw;
                }
            }
            finally
            {
                lock (connectionGate)
                    if (pending == request) pending = null;
            }
        }
    }

    private static RoomPacket AtRetryTime(RoomPacket command, long started)
    {
        if (command.Cue is not { } cue) return command;
        double remaining = cue.LifetimeMilliseconds - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return remaining < 50
            ? command with { Type = "skipcue", Cue = null }
            : command with { Cue = cue with { LifetimeMilliseconds = (int)Math.Ceiling(remaining) } };
    }

    private Task<StarGuest> WaitForConnectionAsync()
    {
        lock (connectionGate)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (Fault is { } error) return Task.FromException<StarGuest>(error);
            return activeGuest is { } active ? Task.FromResult(active) :
                (ready ??= NewConnectionSignal()).Task.WaitAsync(stop.Token);
        }
    }

    private static TaskCompletionSource<StarGuest> NewConnectionSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Disconnect(StarGuest connection, Exception error)
    {
        lock (connectionGate)
        {
            if (activeGuest != connection) return;
            activeGuest = null;
            ready ??= NewConnectionSignal();
            pending?.Receipt.TrySetException(error);
            departure?.TrySetException(error);
        }
        connection.Dispose();
    }

    private void SetFault(Exception error)
    {
        Interlocked.CompareExchange(ref fault, error, null);
        lock (connectionGate) ready?.TrySetException(error);
    }

    private async Task MaintainGuestAsync(StarGuest connection, CancellationToken token)
    {
        try
        {
            while (true)
            {
                try { await ReadGuestAsync(connection, token).ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
                {
                    Disconnect(connection, error);
                    if (resume == null || Volatile.Read(ref leaving) != 0) throw;
                    connection = await ResumeGuestAsync(connection, token).ConfigureAwait(false);
                    lock (connectionGate)
                    {
                        activeGuest = connection;
                        ready?.TrySetResult(connection);
                        ready = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Disconnect(connection, error);
            if (!token.IsCancellationRequested) SetFault(error);
        }
        finally { connection.Dispose(); }
    }

    private async Task ReadGuestAsync(StarGuest connection, CancellationToken token)
    {
        while (true)
        {
            var packet = await readPacket(connection, token).ConfigureAwait(false);
            lock (connectionGate)
            {
                if (packet.Type == "left") { departure?.TrySetResult(true); continue; }
                if (pending is not { } request || request.Connection != connection || packet.Source is not { } source ||
                    source.Room != connection.Room || source.Member != connection.Member || source.Actor != request.Role) continue;
                if (packet.Type == "reject" || packet.Type == "ack" && packet.Sequence == request.Sequence)
                    request.Receipt.TrySetResult(packet);
            }
        }
    }

    private async Task<StarGuest> ResumeGuestAsync(StarGuest prior, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(23));
        int delay = 150;
        Exception? last = null;
        try
        {
            while (true)
            {
                await Task.Delay(delay, budget.Token).ConfigureAwait(false);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                try { return await resume!(prior, attempt.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is not RoomResumeDeniedException &&
                    (IsConnectionFailure(error) || error is OperationCanceledException) && !token.IsCancellationRequested)
                {
                    last = error;
                    delay = Math.Min(1000, delay * 2);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The room connection could not be resumed.", last);
        }
    }

    private static bool IsConnectionFailure(Exception error) =>
        error is IOException or SocketException or WebSocketException or TimeoutException or ChannelClosedException;

    internal Task LeaveAsync() => RunAsync(async () =>
    {
        if (initialGuest != null)
        {
            Interlocked.Exchange(ref leaving, 1);
            StarGuest? connection;
            var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (connectionGate)
            {
                connection = activeGuest;
                departure = confirmation;
            }
            try
            {
                if (connection != null)
                {
                    connection.Send(new("leave"));
                    await confirmation.Task.WaitAsync(TimeSpan.FromSeconds(2), stop.Token).ConfigureAwait(false);
                }
            }
            finally { lock (connectionGate) departure = null; }
        }
        return Result(true, Empty);
    }, CancellationToken.None);

    internal void BeginClosing()
    {
        Interlocked.Exchange(ref leaving, 1);
        if (Reconnecting) stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        if (reader != null) await reader.ConfigureAwait(false);
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            stop.Dispose();
        }
        finally { serial.Release(); }
    }
}
