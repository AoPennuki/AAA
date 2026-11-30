using System.Net.WebSockets;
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

    public MirrorReplicaView View { get; private set; }
    public Guid? RoomId => replica.RoomId;
    public Exception? Fault => Volatile.Read(ref fault);
    public Task Completion => pump;
    public event Action<Guid>? ActorRemoving;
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
        return OpenAsync((replica, ct) => MirrorSubscriber.ConnectRoomAsync(member, replica, selected, ct), createTarget,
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

    private IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> AdvanceCore(DateTimeOffset relayTime,
        bool requireLayout, string? loadedLayout)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        for (int i = 0; i < 256 && updates.Reader.TryRead(out var update); i++)
        {
            View = update.View;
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
                    actors.Add(role, playback = new(new DeferredTarget(role, createTarget), role));
                    if (isTargetEnabled?.Invoke(role) == false) playback.ReplaceOutput(enabled: false);
                }
                playback.Accept(update, relayTime);
            }
        }
        if (pump.IsCompleted && !updates.Reader.TryPeek(out _)) ReleaseActors();
        return actors.ToDictionary(item => item.Key, item => requireLayout
            ? item.Value.Advance(relayTime, loadedLayout) : item.Value.Advance(relayTime));
    }

    private async Task PumpAsync(MirrorSubscriber connection, Func<CancellationToken, Task<MirrorSubscriber>> open)
    {
        try
        {
            int reconnects = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    while (await connection.ReadNextAsync(stop.Token).ConfigureAwait(false) is { } update)
                    {
                        await updates.Writer.WriteAsync(update, stop.Token).ConfigureAwait(false);
                        reconnects = 0;
                    }
                    break;
                }
                catch (Exception error) when (!stop.IsCancellationRequested && IsConnectionError(error) && reconnects < 3)
                {
                    reconnects++;
                    await connection.DisposeAsync().ConfigureAwait(false);
                    connection = await ReconnectAsync(open, stop.Token).ConfigureAwait(false);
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
        public bool TryApplyCue(MirrorActorCue cue, long revision) => target?.TryApplyCue(cue, revision) == true;
        public void Advance() => target?.Advance();
        public void Release()
        {
            target?.Release();
            target = null;
        }
    }
}
