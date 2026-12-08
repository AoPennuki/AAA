using System.Net.WebSockets;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace TimelineRecorder.Mirror.V3;

// Network reads are independent of the host. Advance and DisposeAsync must be entered on the target-owning thread.
public sealed class MirrorActorSubscriberSession : IAsyncDisposable
{
    private readonly MirrorReplica replica;
    private readonly MirrorRoomMember? member;
    private readonly Func<Guid, IMirrorActorTarget?> createTarget;
    private readonly Func<Guid, bool>? isTargetEnabled;
    private readonly Dictionary<Guid, MirrorActorPlayback> actors = new();
    private readonly Channel<MirrorUpdate> updates = Channel.CreateBounded<MirrorUpdate>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly CancellationTokenSource stop = new();
    private readonly object cueGate = new();
    private readonly Dictionary<long, (bool Applied, DateTimeOffset Expires)> completedCues = [];
    private readonly HashSet<long> pendingCueReceipts = [];
    private readonly Channel<bool> cueReady = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task pump;
    private Exception? fault;
    private bool disposed;

    private MirrorActorSubscriberSession(MirrorReplica replica, MirrorSubscriber opened,
        Func<CancellationToken, Task<MirrorSubscriber>> open, Func<Guid, IMirrorActorTarget?> createTarget, Func<Guid, bool>? isTargetEnabled,
        MirrorRoomMember? member)
    {
        this.replica = replica;
        this.member = member;
        this.createTarget = createTarget;
        this.isTargetEnabled = isTargetEnabled;
        View = replica.Current;
        pump = PumpAsync(opened, open);
    }

    internal readonly record struct PlaybackMetrics(Guid Role, MirrorMotionBuffer.Diagnostics Motion, int PendingCues,
        MirrorActorPlayback.ReceivedFrame? Received, MirrorActorPlayback.AppliedFrame? Applied);
    internal MirrorMotionBuffer.Sample? ReadBufferedActorSample(Guid role) =>
        actors.TryGetValue(role, out var playback) ? playback.ReadBufferedSample() : null;

    internal WireTrafficSnapshot ReadTraffic() => replica.Traffic.Read();
    internal int QueueDepth => updates.Reader.Count;
    internal int QueueBeforeDrain { get; private set; }
    internal int QueuePeak { get; private set; }
    internal long BlockedEnqueues => Interlocked.Read(ref blockedEnqueues);
    internal double ApplyMilliseconds { get; private set; }
    private long blockedEnqueues;

    internal PlaybackMetrics[] ReadPlaybackMetrics()
    {
        double now = MirrorMotionBuffer.MonotonicMilliseconds();
        return actors.Select(pair => new PlaybackMetrics(pair.Key, pair.Value.MotionDiagnostics(now), pair.Value.PendingCues,
            pair.Value.LastReceived, pair.Value.LastApplied)).ToArray();
    }

    public MirrorReplicaView View { get; private set; }
    public Guid? RoomId => replica.RoomId;
    public Exception? Fault => Volatile.Read(ref fault);
    public Task Completion => pump;
    public event Action<Guid>? ActorRemoving;
    internal event Action<Guid, Guid>? ActorDeleted;
    public event Action<Guid>? ActorRemoved;

    public static Task<MirrorActorSubscriberSession> OpenAsync(Uri relay, string pairCode,
        Func<Guid, IMirrorActorTarget?> createTarget, IEnumerable<Guid>? roles = null, CancellationToken cancellation = default,
        Func<Guid, bool>? isTargetEnabled = null)
    {
        var selected = roles?.Distinct().ToArray();
        return OpenAsync((replica, ct) => selected == null
            ? MirrorSubscriber.ConnectAsync(relay, pairCode, replica, ct)
            : MirrorSubscriber.ConnectRolesAsync(relay, pairCode, replica, selected, ct), createTarget, cancellation,
            isTargetEnabled);
    }

    public static Task<MirrorActorSubscriberSession> OpenRoomAsync(MirrorRoomMember member,
        Func<Guid, IMirrorActorTarget?> createTarget, IEnumerable<Guid> roles, CancellationToken cancellation = default,
        Func<Guid, bool>? isTargetEnabled = null)
    {
        var selected = roles.Distinct().ToArray();
        return OpenAsync((replica, ct) => MirrorSubscriber.ConnectRoomWithCueAcksAsync(member, replica, selected, ct), createTarget,
            cancellation, isTargetEnabled, member);
    }

    private static async Task<MirrorActorSubscriberSession> OpenAsync(
        Func<MirrorReplica, CancellationToken, Task<MirrorSubscriber>> connect,
        Func<Guid, IMirrorActorTarget?> createTarget, CancellationToken cancellation, Func<Guid, bool>? isTargetEnabled,
        MirrorRoomMember? member = null)
    {
        var replica = new MirrorReplica();
        Task<MirrorSubscriber> Connect(CancellationToken ct) => connect(replica, ct);
        var opened = await Connect(cancellation).ConfigureAwait(false);
        return new(replica, opened, Connect, createTarget, isTargetEnabled, member);
    }

    public Task<bool> FollowRolesAsync(IEnumerable<Guid> roles, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (member is null) throw new InvalidOperationException("Following roles requires a room subscription.");
        return member.FollowRolesAsync(replica, roles, cancellation);
    }

    public Task<IReadOnlyDictionary<Guid, long>?> FollowApprovedRolesAsync(IReadOnlyDictionary<Guid, long>? previous = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (member is null) throw new InvalidOperationException("Following roles requires a room subscription.");
        return member.FollowApprovedRolesAsync(replica, previous, cancellation);
    }

    public void RefreshTarget(Guid role)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (actors.TryGetValue(role, out var playback))
            playback.ReplaceOutput(isTargetEnabled?.Invoke(role) != false, replica.Current.Revision.GetValueOrDefault());
    }

    public IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime) =>
        AdvanceCore(relayTime, requireLayout: false, null);

    // Pass null when the loaded layout has not been identified or is being unloaded.
    public IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime, string? loadedLayout) =>
        AdvanceCore(relayTime, requireLayout: true, loadedLayout);

    internal readonly record struct ScenePresentation(Guid? ClockRole, MirrorMotionBuffer.Playback? Sample,
        double PreparationMs);

    internal ScenePresentation PrepareScene(DateTimeOffset relayTime, Func<MirrorReplicaView, Guid?> findClockRole,
        double minimumDelayMs)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long start = Stopwatch.GetTimestamp();
        DrainUpdates(relayTime);
        var role = findClockRole(View);
        var sample = role is { } id && actors.TryGetValue(id, out var playback)
            ? playback.ReadPresentationClock(MirrorMotionBuffer.MonotonicMilliseconds(), minimumDelayMs) : null;
        return new(role, sample, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    internal bool HasStateAt(Guid role, double at) =>
        actors.TryGetValue(role, out var playback) && playback.HasStateAt(at);

    internal IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime,
        string? loadedLayout, Func<Guid, string?> selectLayout, ScenePresentation? prepared = null,
        Func<Guid, bool>? followsScene = null) =>
        AdvanceCore(relayTime, requireLayout: true, loadedLayout, selectLayout, prepared, followsScene);

    private IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> AdvanceCore(DateTimeOffset relayTime,
        bool requireLayout, string? loadedLayout, Func<Guid, string?>? selectLayout = null,
        ScenePresentation? prepared = null, Func<Guid, bool>? followsScene = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long started = Stopwatch.GetTimestamp();
        if (prepared == null) DrainUpdates(relayTime);
        var results = actors.ToDictionary(item => item.Key, item =>
        {
            if (!requireLayout) return item.Value.Advance(relayTime);
            string? layout = selectLayout == null ? loadedLayout : selectLayout(item.Key);
            return prepared is { } frame && followsScene?.Invoke(item.Key) == true
                ? item.Value.AdvanceAt(relayTime, layout, frame.Sample, clockSource: item.Key == frame.ClockRole)
                : item.Value.Advance(relayTime, layout);
        });
        ApplyMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds + (prepared?.PreparationMs ?? 0);
        return results;
    }

    private void DrainUpdates(DateTimeOffset relayTime)
    {
        QueueBeforeDrain = QueueDepth;
        QueuePeak = Math.Max(QueuePeak, QueueBeforeDrain);
        for (int i = 0; i < 256 && updates.Reader.TryRead(out var update); i++)
        {
            // A replay may have entered the receive queue just before the game thread applied it.
            update = SuppressCompletedCues(update);
            View = update.View;
            foreach (var (role, owner) in update.DeletedActors) ActorDeleted?.Invoke(role, owner);
            foreach (var role in actors.Keys.Where(role => !View.Actors.ContainsKey(role)).ToArray())
            {
                ActorRemoving?.Invoke(role);
                actors[role].Reset();
                actors.Remove(role);
                ActorRemoved?.Invoke(role);
            }
            foreach (var role in View.Actors.Keys)
            {
                if (!actors.TryGetValue(role, out var playback))
                {
                    actors.Add(role, playback = new(new DeferredTarget(role, createTarget), role) { RetireEvent = CompleteCue });
                    if (isTargetEnabled?.Invoke(role) == false) playback.ReplaceOutput(enabled: false);
                }
                playback.Accept(update, relayTime);
            }
        }
        if (pump.IsCompleted && !updates.Reader.TryPeek(out _)) ReleaseActors();
    }

    private async Task PumpAsync(MirrorSubscriber connection, Func<CancellationToken, Task<MirrorSubscriber>> open)
    {
        try
        {
            int reconnects = 0;
            bool resumedConnection = false;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var connectionStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    Task receive = ReadConnectionAsync();
                    Task receipts = WriteCueReceiptsAsync(connection, connectionStop.Token);
                    try
                    {
                        await await Task.WhenAny(receive, receipts).ConfigureAwait(false);
                    }
                    finally
                    {
                        connectionStop.Cancel();
                        await ObserveConnectionEndAsync(receive).ConfigureAwait(false);
                        await ObserveConnectionEndAsync(receipts).ConfigureAwait(false);
                    }

                    async Task ReadConnectionAsync()
                    {
                        while (await connection.ReadNextAsync(connectionStop.Token).ConfigureAwait(false) is { } update)
                        {
                            update = SuppressCompletedCues(update);
                            if (resumedConnection)
                            {
                                update = update with { ResumedConnection = true };
                                resumedConnection = false;
                            }
                            if (!updates.Writer.TryWrite(update))
                            {
                                Interlocked.Increment(ref blockedEnqueues);
                                await updates.Writer.WriteAsync(update, connectionStop.Token).ConfigureAwait(false);
                            }
                            reconnects = 0;
                        }
                    }
                    break;
                }
                catch (Exception error) when (!stop.IsCancellationRequested && IsConnectionError(error) && reconnects < 3)
                {
                    reconnects++;
                    await connection.DisposeAsync().ConfigureAwait(false);
                    connection = await ReconnectAsync(open, stop.Token).ConfigureAwait(false);
                    resumedConnection = true;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (IsConnectionError(error) || error is JsonException or InvalidOperationException)
        {
            Volatile.Write(ref fault, error);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            updates.Writer.TryComplete();
        }
    }

    private void CompleteCue(MirrorEvent cue, bool applied)
    {
        lock (cueGate)
        {
            PruneCueReceipts();
            if (cue.ExpiresAt <= DateTimeOffset.UtcNow) return;
            completedCues.TryAdd(cue.Revision, (applied, cue.ExpiresAt));
            pendingCueReceipts.Add(cue.Revision);
        }
        cueReady.Writer.TryWrite(true);
    }

    private MirrorUpdate SuppressCompletedCues(MirrorUpdate update)
    {
        if (!update.Events.Any(item => item.RequiresApplicationAck)) return update;
        List<MirrorEvent> fresh = [];
        bool acknowledge = false;
        lock (cueGate)
        {
            PruneCueReceipts();
            foreach (var item in update.Events)
            {
                if (item.RequiresApplicationAck && completedCues.ContainsKey(item.Revision))
                {
                    pendingCueReceipts.Add(item.Revision);
                    acknowledge = true;
                }
                else fresh.Add(item);
            }
        }
        if (acknowledge) cueReady.Writer.TryWrite(true);
        return update with { Events = fresh };
    }

    private void PruneCueReceipts()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in completedCues.Where(entry => entry.Value.Expires <= now).ToArray())
        {
            completedCues.Remove(entry.Key);
            pendingCueReceipts.Remove(entry.Key);
        }
    }

    private async Task WriteCueReceiptsAsync(MirrorSubscriber connection, CancellationToken cancellation)
    {
        if (!connection.AppliedCueAcks)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            return;
        }
        while (await cueReady.Reader.WaitToReadAsync(cancellation).ConfigureAwait(false))
        {
            cueReady.Reader.TryRead(out _);
            (long Revision, bool Applied)[] ready;
            lock (cueGate)
            {
                PruneCueReceipts();
                ready = pendingCueReceipts.Select(id => (id, completedCues[id].Applied)).ToArray();
                pendingCueReceipts.Clear();
            }
            foreach (var (revision, applied) in ready)
                await connection.AcknowledgeCueAsync(revision, applied, cancellation).ConfigureAwait(false);
        }
    }

    private static async Task ObserveConnectionEndAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (IsConnectionError(error) || error is JsonException or InvalidOperationException) { }
    }

    private static async Task<MirrorSubscriber> ReconnectAsync(Func<CancellationToken, Task<MirrorSubscriber>> open,
        CancellationToken cancellation)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        window.CancelAfter(TimeSpan.FromSeconds(25));
        for (int attempt = 0; ; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, 250 * (attempt + 1))), window.Token).ConfigureAwait(false);
            try { return await open(window.Token).ConfigureAwait(false); }
            catch (Exception error) when (IsConnectionError(error) && !window.IsCancellationRequested) { }
        }
    }

    private static bool IsConnectionError(Exception error) => error is IOException or WebSocketException or OperationCanceledException;

    private void ReleaseActors()
    {
        foreach (var (role, playback) in actors)
        {
            ActorRemoving?.Invoke(role);
            playback.Reset();
        }
        actors.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        try { ReleaseActors(); }
        finally
        {
            try { await pump.ConfigureAwait(false); }
            finally { stop.Dispose(); }
        }
    }

    private sealed class DeferredTarget(Guid role, Func<Guid, IMirrorActorTarget?> create) : IMirrorActorTarget
    {
        private IMirrorActorTarget? target;

        public bool TryBeginProfile(MirrorActorProfile profile, long revision)
        {
            target ??= create(role);
            return target?.TryBeginProfile(profile, revision) == true;
        }

        public bool IsModelReady(long revision) => target?.IsModelReady(revision) == true;
        public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => target?.TryApplyFrame(frame, sequence) == true;
        public bool TryApplyBufferedFrame(MirrorActorFrame before, MirrorActorFrame? after, float amount, long sequence) =>
            target?.TryApplyBufferedFrame(before, after, amount, sequence) == true;
        public void OfferSkippedAnimationFrames(long previousAt, IReadOnlyList<MirrorActorFrame> skipped, MirrorActorFrame resumed) =>
            target?.OfferSkippedAnimationFrames(previousAt, skipped, resumed);
        public void ResetTransientRecovery(long? completedThrough) => target?.ResetTransientRecovery(completedThrough);
        public bool TryApplyCue(MirrorActorCue cue, long revision) => target?.TryApplyCue(cue, revision) == true;
        public void Advance() => target?.Advance();
        public void Release()
        {
            target?.Release();
            target = null;
        }
    }
}
