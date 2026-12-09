using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

// The host captures on its controller thread and submits complete actor snapshots to this connection.
public sealed class MirrorActorPublisherSession : IMirrorActorPublisher, IAsyncDisposable
{
    private const int UnchangedFrameIntervalMs = 400;
    // One room publisher owns all of this client's actors. Reserve relay capacity for
    // the existing state, profile and editor streams even when many actors emit cues.
    private const int LiveCueIntervalMs = 16;
    private const int LiveCueBurst = 12;
    private long liveCueWindow;
    private sealed record LiveSnapshot(JsonElement Data, long SentAt, bool Repeated);
    private readonly MirrorPublisher publisher;
    internal WireTrafficSnapshot ReadTraffic() => publisher.Traffic.Read();
    internal int InFlight => publisher.LiveInFlight;
    internal bool SupportsTrackDeltas(string key) => publisher.SupportsTrackDeltas(key);
    internal bool SupportsSceneAssemblies => publisher.SupportsSceneAssemblies;
    internal bool SupportsSceneSkyModes => publisher.SupportsSceneSkyModes;
    internal bool SupportsSceneObjectTracks => publisher.SupportsSceneObjectTracks;
    private readonly Dictionary<Guid, (JsonElement Data, long Revision, long Epoch)> profiles = new();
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
    internal Task<MirrorWriteResult> PublishDirectorTransportAsync(RoomDirectorCommand command, long expectedRevision,
        CancellationToken cancellation) =>
        RunAsync(() => SendAsync(() => publisher.PublishDirectorTransportAsync(command, expectedRevision)), cancellation);

    public long ReadActorControlEpoch(Guid role) => publisher.ActorControlEpoch(role);
    public bool MayPublishActor(Guid role) => publisher.MayPublishActor(role);

    internal static bool IsAuthorityRejection(MirrorWriteResult receipt) => !receipt.Accepted &&
        (receipt.Reason is ActorAuthority.EpochChanged or ActorAuthority.NoPermission);

    private static MirrorWriteResult Superseded() => new(false, 0, 0, ActorAuthority.EpochChanged);

    public static async Task<MirrorActorPublisherSession> OpenAsync(Uri relay, CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectResumableAsync(relay, cancellation).ConfigureAwait(false));

    public static async Task<MirrorActorPublisherSession> OpenRoomAsync(Uri relay, CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectRoomAsync(relay, cancellation).ConfigureAwait(false));

    public static async Task<MirrorActorPublisherSession> OpenMemberAsync(MirrorRoomMember member,
        CancellationToken cancellation = default) =>
        new(await MirrorPublisher.ConnectMemberAsync(member, cancellation).ConfigureAwait(false));

    // Once admitted, finish the operation so an uncertain ACK is reconciled against this same command.
    public Task<MirrorWriteResult> PublishAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        CancellationToken cancellation = default) =>
        PublishCapturedAsync(profile, frame, ReadActorControlEpoch(profile.RoleId), cancellation);

    internal Task<MirrorWriteResult> PublishCapturedAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        long epoch, CancellationToken cancellation = default)
    {
        var profileData = MirrorActorPackets.Profile(profile);
        var stateData = MirrorActorPackets.Frame(frame, profile);
        return RunAsync(async () =>
        {
            if (!IsCurrentAuthority(profile.RoleId, epoch)) return Superseded();
            liveSnapshots.Remove(profile.RoleId);
            if (!profiles.TryGetValue(profile.RoleId, out var current) || current.Epoch != epoch ||
                !JsonElement.DeepEquals(current.Data, profileData))
            {
                var declared = await SendAsync(() => publisher.PublishActorProfileAsync(profile.RoleId, profileData, capturedEpoch: epoch)).ConfigureAwait(false);
                if (!declared.Accepted) return declared;
                current = (profileData, declared.Revision, epoch);
                profiles[profile.RoleId] = current;
            }
            return await SendAsync(() => publisher.PublishActorStateAsync(profile.RoleId, stateData, current.Revision, capturedEpoch: epoch))
                .ConfigureAwait(false);
        }, cancellation);
    }

    public Task<bool> PublishLiveAsync(MirrorActorProfile profile, MirrorActorFrame frame, Action<MirrorWriteResult> completed) =>
        PublishCapturedLiveAsync(profile, frame, completed, ReadActorControlEpoch(profile.RoleId));

    internal async Task<bool> PublishCapturedLiveAsync(MirrorActorProfile profile, MirrorActorFrame frame,
        Action<MirrorWriteResult> completed, long epoch, bool forceSnapshot = false)
    {
        var profileData = MirrorActorPackets.Profile(profile);
        var frameData = MirrorActorPackets.Frame(frame, profile);
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref closing) != 0) return false;
            if (Fault is { } error) throw new InvalidOperationException("The publisher session ended.", error);
            if (!IsCurrentAuthority(profile.RoleId, epoch)) return false;
            if (!profiles.TryGetValue(profile.RoleId, out var current) || current.Epoch != epoch ||
                !JsonElement.DeepEquals(current.Data, profileData))
            {
                var declared = await SendAsync(() => publisher.PublishActorProfileAsync(profile.RoleId, profileData, capturedEpoch: epoch)).ConfigureAwait(false);
                if (IsAuthorityRejection(declared)) return false;
                if (!declared.Accepted) throw new InvalidOperationException(declared.Reason);
                profiles[profile.RoleId] = current = (profileData, declared.Revision, epoch);
                liveSnapshots.Remove(profile.RoleId);
            }
            long now = Environment.TickCount64;
            var prior = liveSnapshots.GetValueOrDefault(profile.RoleId);
            bool unchanged = prior != null && MirrorActorPackets.SameLiveFrame(prior.Data, frameData);
            // The first repeated sample anchors a stop with zero velocity. Keep subsequent idle
            // snapshots periodic so the replica retains a fresh sample and can retry a rejected write.
            if (!forceSnapshot && unchanged && prior!.Repeated && now - prior.SentAt < UnchangedFrameIntervalMs)
                return false;
            try
            {
                if (!await publisher.SendLiveStateAsync(profile.RoleId, frameData, current.Revision, completed, epoch).ConfigureAwait(false))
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

    internal bool TryReserveLiveCue()
    {
        long now = Environment.TickCount64;
        long earliest = now - (LiveCueBurst - 1) * LiveCueIntervalMs;
        while (true)
        {
            long previous = Volatile.Read(ref liveCueWindow);
            long available = Math.Max(previous, earliest);
            if (available > now) return false;
            if (Interlocked.CompareExchange(ref liveCueWindow, available + LiveCueIntervalMs, previous) == previous)
                return true;
        }
    }

    public Task<MirrorWriteResult> PublishCueAsync(Guid role, Func<long, MirrorActorCue> createCue, int lifetimeMs,
        CancellationToken cancellation = default) =>
        PublishCapturedCueAsync(role, createCue, lifetimeMs, ReadActorControlEpoch(role), cancellation);

    internal Task<MirrorWriteResult> PublishCapturedCueAsync(Guid role, Func<long, MirrorActorCue> createCue,
        int lifetimeMs, long epoch, CancellationToken cancellation = default, JsonElement? expectedProfile = null) => RunAsync(() =>
    {
        if (!IsCurrentAuthority(role, epoch)) return Task.FromResult(Superseded());
        if (!profiles.TryGetValue(role, out var current))
            throw new InvalidOperationException("Publish the actor profile before sending its cues.");
        if (current.Epoch != epoch) return Task.FromResult(Superseded());
        if (expectedProfile is { } expected && !JsonElement.DeepEquals(current.Data, expected))
            return Task.FromResult(new MirrorWriteResult(false, 0, current.Revision, "Captured cue profile changed."));
        var cue = createCue(current.Revision);
        if (cue.RoleId != role || cue.ProfileRevision != current.Revision)
            throw new ArgumentException("Cue does not match the current actor profile.", nameof(createCue));
        var data = MirrorActorPackets.Cue(cue);
        return SendAsync(() => publisher.PublishActorCueAsync(data, lifetimeMs, epoch));
    }, cancellation);

    private bool IsCurrentAuthority(Guid role, long epoch) => MayPublishActor(role) && ReadActorControlEpoch(role) == epoch;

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
        RemoveActorAsync(role, deleted: false, cancellation);

    internal Task<MirrorWriteResult> RemoveActorAsync(Guid role, bool deleted, CancellationToken cancellation = default) =>
        RunAsync(async () =>
        {
            if (deleted && profiles.TryGetValue(role, out var prior))
            {
                var profile = MirrorActorPackets.ReadProfile(prior.Data) with { Deleted = true };
                var marker = MirrorActorPackets.Profile(profile);
                var acknowledged = await SendAsync(() => publisher.PublishActorProfileAsync(role, marker,
                    capturedEpoch: ReadActorControlEpoch(role))).ConfigureAwait(false);
                if (!acknowledged.Accepted) return acknowledged;
            }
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

    internal Task<MirrorWriteResult> PublishActorTrackUpdateAsync(string key, long expectedRevision, JsonElement full,
        JsonElement delta, CancellationToken cancellation) =>
        RunAsync(() => SendAsync(() => publisher.SupportsTrackDeltas(key)
            ? publisher.PatchActorTrackAsync(key, expectedRevision, delta)
            : publisher.UpsertActorTrackAsync(key, expectedRevision, full)), cancellation);

    public Task<MirrorWriteResult> RemoveActorTrackAsync(string key, long expectedRevision, CancellationToken cancellation = default) =>
        RunAsync(() => SendAsync(() => publisher.RemoveActorTrackAsync(key, expectedRevision)), cancellation);

    public Task<MirrorWriteResult> PatchActorAsync(Guid role, long profile, long property, JsonElement data,
        CancellationToken cancellation) => PatchActorAsync(role, profile, property, data, ReadActorControlEpoch(role), cancellation);

    internal Task<MirrorWriteResult> PatchActorAsync(Guid role, long profile, long property, JsonElement data,
        long epoch, CancellationToken cancellation) =>
        RunAsync(() => SendAsync(() => publisher.PatchActorAsync(role, profile, property, data, epoch)), cancellation);

    public Task<MirrorWriteResult> UpdateRoomObjectAsync(string key, long revision, JsonElement? value,
        CancellationToken cancellation) => RunAsync(() => SendAsync(() => value is { } payload
            ? publisher.UpsertAsync(key, revision, payload)
            : publisher.RemoveAsync(key, revision)), cancellation);

    internal Task<MirrorWriteResult> DeletePlacementAsync(string key, long revision, CancellationToken cancellation) =>
        RunAsync(() => SendAsync(() => publisher.DeletePlacementAsync(key, revision)), cancellation);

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
