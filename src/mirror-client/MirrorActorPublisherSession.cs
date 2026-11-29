using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

// The host captures on its controller thread and submits complete actor snapshots to this connection.
public sealed class MirrorActorPublisherSession : IMirrorActorPublisher, IAsyncDisposable
{
    private const int UnchangedFrameIntervalMs = 400;
    private sealed record LiveSnapshot(JsonElement Data, long SentAt, bool Repeated);
    private readonly MirrorPublisher publisher;
    private readonly Dictionary<Guid, (JsonElement Data, long Revision)> profiles = new();
    private readonly Dictionary<Guid, LiveSnapshot> liveSnapshots = new();
    private readonly SemaphoreSlim commands = new(1);
    private readonly CancellationTokenSource stop = new();
    private readonly Task heartbeat;
    private Exception? fault;
    private int closing;

    private MirrorActorPublisherSession(MirrorPublisher publisher)
    {
        this.publisher = publisher;
        heartbeat = KeepAliveAsync();
    }

    public string PairCode => publisher.PairCode;
    public MirrorRoomHost? RoomAccess => publisher.RoomAccess;
    public Exception? Fault => Volatile.Read(ref fault);

    public static async Task<MirrorActorPublisherSession> OpenAsync(Uri relay, CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectResumableAsync(relay, cancellation).ConfigureAwait(false));

    public static async Task<MirrorActorPublisherSession> OpenRoomAsync(Uri relay, CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectRoomAsync(relay, cancellation).ConfigureAwait(false));

    public static async Task<MirrorActorPublisherSession> OpenMemberAsync(MirrorRoomMember member,
        CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectMemberAsync(member, cancellation).ConfigureAwait(false));

    // Once admitted, finish the operation so an uncertain ACK is reconciled against this same command.
    public Task<MirrorWriteResult> PublishAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        CancellationToken cancellation = default)
    {
        var profileData = MirrorActorPackets.Profile(profile);
        var stateData = MirrorActorPackets.Frame(frame, profile);
        return RunAsync(async () =>
        {
            liveSnapshots.Remove(profile.RoleId);
            if (!profiles.TryGetValue(profile.RoleId, out var current) || !JsonElement.DeepEquals(current.Data, profileData))
            {
                var declared = await SendAsync(() => publisher.PublishActorProfileAsync(profile.RoleId, profileData)).ConfigureAwait(false);
                if (!declared.Accepted) return declared;
                current = (profileData, declared.Revision);
                profiles[profile.RoleId] = current;
            }
            return await SendAsync(() => publisher.PublishActorStateAsync(profile.RoleId, stateData, current.Revision))
                .ConfigureAwait(false);
        }, cancellation);
    }

    public async Task<bool> PublishLiveAsync(MirrorActorProfile profile, MirrorActorFrame frame, Action<MirrorWriteResult> completed)
    {
        var profileData = MirrorActorPackets.Profile(profile);
        var frameData = MirrorActorPackets.Frame(frame, profile);
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref closing) != 0) return false;
            if (Fault is { } error) throw new InvalidOperationException("The publisher session ended.", error);
            if (!profiles.TryGetValue(profile.RoleId, out var current) || !JsonElement.DeepEquals(current.Data, profileData))
            {
                var declared = await SendAsync(() => publisher.PublishActorProfileAsync(profile.RoleId, profileData)).ConfigureAwait(false);
                if (!declared.Accepted) throw new InvalidOperationException(declared.Reason);
                profiles[profile.RoleId] = current = (profileData, declared.Revision);
                liveSnapshots.Remove(profile.RoleId);
            }
            long now = Environment.TickCount64;
            var prior = liveSnapshots.GetValueOrDefault(profile.RoleId);
            bool unchanged = prior != null && MirrorActorPackets.SameLiveFrame(prior.Data, frameData);
            // The first repeated sample anchors a stop with zero velocity. Keep subsequent idle
            // snapshots periodic so the replica retains a fresh sample and can retry a rejected write.
            if (unchanged && prior!.Repeated && now - prior.SentAt < UnchangedFrameIntervalMs)
                return false;
            try
            {
                if (!await publisher.SendLiveStateAsync(profile.RoleId, frameData, current.Revision, completed).ConfigureAwait(false))
                    return false;
                liveSnapshots[profile.RoleId] = new(frameData, now, unchanged);
                return true;
            }
            catch (Exception failure) when (IsTransportError(failure))
            {
                liveSnapshots.Clear();
                try { await publisher.ReconnectAsync(stop.Token).ConfigureAwait(false); return false; }
                catch (Exception reconnectFailure) when (IsTransportError(reconnectFailure) || reconnectFailure is InvalidOperationException)
                {
                    Volatile.Write(ref fault, reconnectFailure);
                    throw;
                }
            }
        }
        finally { commands.Release(); }
    }

    public Task<MirrorWriteResult> PublishCueAsync(Guid role, Func<long, MirrorActorCue> createCue, int lifetimeMs,
        CancellationToken cancellation = default) => RunAsync(() =>
    {
        if (!profiles.TryGetValue(role, out var current))
            throw new InvalidOperationException("Publish the actor profile before sending its cues.");
        var cue = createCue(current.Revision);
        if (cue.RoleId != role || cue.ProfileRevision != current.Revision)
            throw new ArgumentException("Cue does not match the current actor profile.", nameof(createCue));
        var data = MirrorActorPackets.Cue(cue);
        return SendAsync(() => publisher.PublishEventAsync(MirrorActorPlayback.CueKey, data, lifetimeMs));
    }, cancellation);

    public async Task ForgetProfileAsync(Guid role)
    {
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            profiles.Remove(role);
            liveSnapshots.Remove(role);
        }
        finally { commands.Release(); }
    }

    public Task<MirrorWriteResult> RemoveActorAsync(Guid role, CancellationToken cancellation = default) =>
        RunAsync(async () =>
        {
            var result = await SendAsync(() => publisher.RemoveActorAsync(role)).ConfigureAwait(false);
            if (result.Accepted)
            {
                profiles.Remove(role);
                liveSnapshots.Remove(role);
            }
            return result;
        }, cancellation);

    public Task<MirrorWriteResult> UpsertActorTrackAsync(string key, long expectedRevision, JsonElement data,
        CancellationToken cancellation = default) =>
        RunAsync(() => SendAsync(() => publisher.UpsertActorTrackAsync(key, expectedRevision, data)), cancellation);

    public Task<MirrorWriteResult> RemoveActorTrackAsync(string key, long expectedRevision, CancellationToken cancellation = default) =>
        RunAsync(() => SendAsync(() => publisher.RemoveActorTrackAsync(key, expectedRevision)), cancellation);

    public Task<MirrorWriteResult> PatchActorAsync(Guid role, long profile, long property, JsonElement data,
        CancellationToken cancellation) => RunAsync(() => SendAsync(() => publisher.PatchActorAsync(role, profile, property, data)), cancellation);

    public Task<MirrorWriteResult> UpdateRoomObjectAsync(string key, long revision, JsonElement? value,
        CancellationToken cancellation) => RunAsync(() => SendAsync(() => value is { } payload
            ? publisher.UpsertAsync(key, revision, payload)
            : publisher.RemoveAsync(key, revision)), cancellation);

    private async Task<MirrorWriteResult> RunAsync(Func<Task<MirrorWriteResult>> command, CancellationToken cancellation)
    {
        await commands.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            if (Fault is { } error) throw new InvalidOperationException("The publisher session ended.", error);
            return await command().ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    private async Task<MirrorWriteResult> SendAsync(Func<Task<MirrorWriteResult>> write)
    {
        try { return await write().ConfigureAwait(false); }
        catch (Exception error) when (IsTransportError(error))
        {
            liveSnapshots.Clear();
            try
            {
                var receipt = await publisher.ReconnectAsync(stop.Token).ConfigureAwait(false);
                return receipt ?? await write().ConfigureAwait(false);
            }
            catch (Exception reconnectError) when (IsTransportError(reconnectError) || reconnectError is InvalidOperationException)
            {
                Volatile.Write(ref fault, reconnectError);
                throw;
            }
        }
    }

    private async Task KeepAliveAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                await RunAsync(() => SendAsync(() => publisher.HeartbeatAsync()), stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref closing) != 0) { }
        catch (Exception) when (Fault != null) { }
    }

    private static bool IsTransportError(Exception error) =>
        error is IOException or WebSocketException or JsonException or OperationCanceledException;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        stop.Cancel();
        try
        {
            await heartbeat.ConfigureAwait(false);
            await commands.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Fault == null) await publisher.EndAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (IsTransportError(error) || error is InvalidOperationException) { }
            finally { commands.Release(); }
        }
        finally
        {
            publisher.Dispose();
            stop.Dispose();
        }
    }
}
