#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Mirror.Aaa;

public enum AaaMirrorMountStatus { Bound, PairCodeUnavailable, NotApproved, TargetUnavailable, RoomClosed }
public sealed record AaaMirrorMountResult(AaaMirrorMountStatus Status, Guid? RoleId = null);
public sealed record AaaMirrorPublication(MirrorWriteResult? LastWrite, Exception? Fault);

// The host owns the controller thread. Native operations start there, while the relay handles all approvals.
public sealed partial class AaaMirrorRoomSession : IAsyncDisposable
{
    private sealed record Published(TimelineActorEntity Actor, AaaMirrorActorFeed Feed);
    private sealed record Mount(TimelineActorEntity Actor, Func<string> ReadRig, Task<Guid?> Pairing,
        CancellationToken Cancellation)
    {
        internal TaskCompletionSource<AaaMirrorMountResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed record ApprovalCheck(Mount[] Mounts, MirrorRoomRoleAccess? Access);

    private readonly TimelineController editor;
    private readonly MirrorActorPublisherSession publisher;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopping = new();
    private readonly Dictionary<Guid, Published> publications = [];
    private readonly Dictionary<Guid, Task> withdrawals = [];
    private readonly Dictionary<TimelineActorEntity, Mount> mounts = [];
    private Task<ApprovalCheck>? approvalCheck;
    private long? lastApprovalCheck;
    private string? layout;
    internal IReadOnlyDictionary<TimelineActorEntity, AaaDirectorActor>? DirectorActors { private get; set; }
    internal Action<string?>? ApplyRemoteRootEditsBeforeCapture { private get; set; }
    private bool disposed;

    private AaaMirrorRoomSession(TimelineController editor, MirrorActorPublisherSession publisher, MirrorRoomMember member,
        AaaMirrorActorReceiver receiver, TimeProvider clock)
    {
        this.editor = editor;
        this.publisher = publisher;
        this.clock = clock;
        Member = member;
        Receiver = receiver;
    }

    public MirrorRoomHost? Host => publisher.RoomAccess;
    public MirrorRoomMember Member { get; }
    public AaaMirrorActorReceiver Receiver { get; }
    internal WireTrafficSnapshot ReadPublisherTraffic() => publisher.ReadTraffic();
    internal int PublisherInFlight => publisher.InFlight;

    internal (int Pending, long Coalesced, long CueLoss) ReadPublisherQueues()
    {
        int pending = 0;
        long coalesced = 0, cueLoss = 0;
        foreach (var publication in publications.Values)
        {
            var counts = publication.Feed.ReadQueueMetrics();
            pending += counts.Pending;
            coalesced += counts.Coalesced;
            cueLoss += counts.CueLoss;
        }
        return (pending, coalesced, cueLoss);
    }
    public Exception? Fault => publisher.Fault ?? Receiver.Fault;
    public Exception? LastControlFault { get; private set; }

    public Task<MirrorProjectEditor> OpenProjectEditorAsync(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return MirrorProjectEditor.ConnectRoomAsync(Member, cancellation);
    }

    public static async Task<AaaMirrorRoomSession> OpenHostAsync(TimelineController editor, Uri relay,
        Func<ushort, bool>? hasAnimation = null, TimeProvider? clock = null, CancellationToken cancellation = default)
    {
        var publisher = await MirrorActorPublisherSession.OpenRoomAsync(relay, cancellation).ConfigureAwait(false);
        return await OpenAsync(editor, publisher, publisher.RoomAccess!.Member, hasAnimation, clock, cancellation).ConfigureAwait(false);
    }

    public static async Task<AaaMirrorRoomSession> OpenMemberAsync(TimelineController editor, MirrorRoomMember approvedMember,
        Func<ushort, bool>? hasAnimation = null, TimeProvider? clock = null, CancellationToken cancellation = default)
    {
        var publisher = await MirrorActorPublisherSession.OpenMemberAsync(approvedMember, cancellation).ConfigureAwait(false);
        return await OpenAsync(editor, publisher, approvedMember, hasAnimation, clock, cancellation).ConfigureAwait(false);
    }

    private static async Task<AaaMirrorRoomSession> OpenAsync(TimelineController editor, MirrorActorPublisherSession publisher,
        MirrorRoomMember member, Func<ushort, bool>? hasAnimation, TimeProvider? clock, CancellationToken cancellation)
    {
        AaaMirrorRoomSession? session = null;
        try
        {
            var receiver = await AaaMirrorActorReceiver.OpenRoomAsync(editor, member, [],
                role => session?.ResolvePublishedActor(role), hasAnimation, clock, cancellation).ConfigureAwait(false);
            return session = new(editor, publisher, member, receiver, clock ?? TimeProvider.System);
        }
        catch
        {
            await publisher.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public bool TryPublishActor(Guid role, TimelineActorEntity actor, string rigId, IReadOnlyList<ActorBoneId> bones,
        int updatesPerSecond = 20, bool editableRoot = false, bool bufferedLive = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Receiver.Completion.IsCompleted || Fault is not null || publications.ContainsKey(role) ||
            withdrawals.TryGetValue(role, out var removal) && !removal.IsCompleted || !editor.TryReserveMirrorSource(actor))
            return false;
        AaaMirrorActorSource? source = null;
        try
        {
            source = new AaaMirrorActorSource(editor, actor, id => ResolveNativeRole(id),
                id => ResolveNativeRole(id, forGaze: true))
            {
                ResolveRoomGazeTarget = id => ResolveNativeRole(id, forGaze: true),
            };
            var feed = new AaaMirrorActorFeed(publisher, source, role, rigId, bones, updatesPerSecond, clock)
            {
                EditableRoot = editableRoot,
                RootEditAcks = editableRoot && ApplyRemoteRootEditsBeforeCapture != null,
                LivePublisher = bufferedLive ? publisher : null
            };
            publications.Add(role, new(actor, feed));
            return true;
        }
        catch
        {
            try { source?.Dispose(); }
            finally { editor.ReleaseMirrorSource(actor); }
            throw;
        }
    }

    internal (long Sent, long Accepted) ReadLiveCounts(Guid role) =>
        publications.TryGetValue(role, out var current) ? current.Feed.ReadLiveCounts() : default;

    internal AaaMirrorActorFeed.AcceptedSample? ReadAcceptedSample(Guid role) =>
        publications.TryGetValue(role, out var current) ? current.Feed.LastAcceptedSample : null;

    internal (MirrorSourceProgress Progress, MirrorActorReadStatus ReadStatus, MirrorWriteResult? Receipt, Exception? Fault)?
        ReadPublicationStatus(Guid role) => publications.TryGetValue(role, out var current)
            ? (current.Feed.Progress, current.Feed.ReadStatus, current.Feed.LastWrite, current.Feed.Fault) : null;

    internal Task<MirrorWriteResult> PatchRootAsync(Guid role, long profile, long property, JsonElement payload,
        long epoch, CancellationToken cancellation) => publisher.PatchActorAsync(role, profile, property, payload, epoch, cancellation);

    internal long ReadControlEpoch(Guid role) => publisher.ReadActorControlEpoch(role);
    internal bool CanCaptureActor(Guid role) => publications.ContainsKey(role) && publisher.MayPublishActor(role);
    internal void ConfirmRootEdit(Guid role, string channel, long version, long epoch)
    {
        if (publications.TryGetValue(role, out var selected))
            selected.Feed.ConfirmRootEdit(channel, version, epoch);
    }

    public AaaMirrorPublication? GetPublication(Guid role) => publications.TryGetValue(role, out var selected)
        ? new(selected.Feed.LastWrite, selected.Feed.Fault) : null;

    public bool SetPublishedRig(Guid role, string rigId, IReadOnlyList<ActorBoneId> bones)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!publications.TryGetValue(role, out var selected)) return false;
        selected.Feed.SetRig(rigId, bones);
        return true;
    }

    public Task StopPublishingAsync(Guid role)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return Withdraw(role);
    }

    internal Task YieldControl(Guid role) => Withdraw(role, false);
    internal Task DeletePublishedActor(Guid role) => Withdraw(role, deleted: true);

    private Task Withdraw(Guid role, bool remove = true, bool deleted = false)
    {
        if (!publications.Remove(role, out var selected))
            return withdrawals.GetValueOrDefault(role) ?? Task.CompletedTask;
        try { return withdrawals[role] = CloseFeedAsync(role, selected.Feed, remove, deleted); }
        finally { editor.ReleaseMirrorSource(selected.Actor); }
    }

    private async Task CloseFeedAsync(Guid role, AaaMirrorActorFeed feed, bool remove, bool deleted)
    {
        await feed.CloseAsync(remove, deleted).ConfigureAwait(false);
        if (!remove) await publisher.ForgetProfileAsync(role).ConfigureAwait(false);
    }

    // Completion reports the result after Advance receives the role and binds the explicitly selected virtual unit.
    public Task<AaaMirrorMountResult> RequestMountAsync(string roleCode, TimelineActorEntity target, Func<string> readRig,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(readRig);
        cancellation.ThrowIfCancellationRequested();
        if (Receiver.Completion.IsCompleted) return Task.FromResult(new AaaMirrorMountResult(AaaMirrorMountStatus.RoomClosed));
        if (!editor.CanSelectMirrorTarget(target)) return Task.FromResult(new AaaMirrorMountResult(AaaMirrorMountStatus.TargetUnavailable));
        if (mounts.ContainsKey(target)) throw new InvalidOperationException("This virtual actor already has a pending pairing.");
        var mount = new Mount(target, readRig, RequestPairAsync(roleCode, cancellation), cancellation);
        mounts.Add(target, mount);
        return mount.Result.Task;
    }

    private async Task<Guid?> RequestPairAsync(string code, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellation);
        return await Member.RequestRolePairAsync(code, stop.Token).ConfigureAwait(false);
    }

    public IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime, string? loadedLayout,
        Func<TimelineActorEntity, bool>? poseMode = null) =>
        Advance(relayTime, loadedLayout, loadedLayout, poseMode);

    internal IReadOnlyDictionary<Guid, MirrorActorPlaybackStatus> Advance(DateTimeOffset relayTime, string? loadedLayout,
        string? receiveLayout, Func<TimelineActorEntity, bool>? poseMode, string? projectionOutputLayout = null,
        (Guid Role, string Layout)? projectedSource = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        layout = loadedLayout;
        var status = Receiver.Advance(relayTime, receiveLayout, loadedLayout, projectionOutputLayout, preparedDutyScene);
        AdvanceMounts();
        AdvanceImport(receiveLayout);
        ApplyRemoteRootEditsBeforeCapture?.Invoke(loadedLayout);
        var local = editor.LocalMirrorPlayerSource;
        // Bound movement traffic by the relay's write rate, independently of its
        // actor capacity. Keep the primary player at the normal sampling rate.
        const int actorStateBudget = 280;
        const int defaultActorRate = 20;
        double? crowdedRate = publications.Count > actorStateBudget / defaultActorRate
            ? (actorStateBudget - defaultActorRate) / (double)(publications.Count - 1) : null;
        foreach (var (role, selected) in publications.ToArray())
        {
            if (Receiver.Completion.IsCompleted) _ = Withdraw(role);
            else if (loadedLayout != null && !editor.HasMirrorSource(selected.Actor)) _ = Withdraw(role);
            else selected.Feed.Advance(projectedSource is { } projection && projection.Role == role
                    ? projection.Layout : loadedLayout, poseMode?.Invoke(selected.Actor) == true,
                DirectorActors?.GetValueOrDefault(selected.Actor),
                Host != null && PublishedDutyEffects is { } world && world.Role == role ? world.Snapshot : null,
                ReferenceEquals(selected.Actor, local) ? null : crowdedRate);
        }
        foreach (var (role, withdrawal) in withdrawals.Where(entry => entry.Value.IsCompleted).ToArray())
        {
            if (withdrawal.Exception is { } error) LastControlFault = error.GetBaseException();
            withdrawals.Remove(role);
        }
        AdvanceSharedScene(receiveLayout);
        AdvanceSharedTimeline();
        return status;
    }

    private void AdvanceMounts()
    {
        if (approvalCheck is { IsCompleted: true } check)
        {
            approvalCheck = null;
            if (check.IsCompletedSuccessfully)
            {
                LastControlFault = null;
                foreach (var mount in check.Result.Mounts)
                {
                    if (mounts.GetValueOrDefault(mount.Actor) != mount) continue;
                    var role = mount.Pairing.Result!.Value;
                    if (check.Result.Access is { } access && !access.Approved.Contains(role) && !access.Pending.Contains(role))
                        Finish(mount, AaaMirrorMountStatus.NotApproved, role);
                }
            }
            else if (check.Exception is { } error) LastControlFault = error.GetBaseException();
        }

        var waiting = new List<Mount>();
        foreach (var mount in mounts.Values.ToArray())
        {
            if (!mount.Pairing.IsCompleted) continue;
            if (mount.Pairing.Exception is { } error)
            {
                mounts.Remove(mount.Actor);
                mount.Result.TrySetException(error.InnerExceptions);
            }
            else if (mount.Pairing.IsCanceled || mount.Cancellation.IsCancellationRequested)
            {
                mounts.Remove(mount.Actor);
                mount.Result.TrySetCanceled(mount.Cancellation);
            }
            else if (Receiver.Completion.IsCompleted) Finish(mount, AaaMirrorMountStatus.RoomClosed);
            else if (mount.Pairing.Result is not { } role) Finish(mount, AaaMirrorMountStatus.PairCodeUnavailable);
            else if (!editor.CanSelectMirrorTarget(mount.Actor)) Finish(mount, AaaMirrorMountStatus.TargetUnavailable, role);
            else if (Receiver.View.Actors.ContainsKey(role))
                Finish(mount, Receiver.TryBind(role, mount.Actor, mount.ReadRig)
                    ? AaaMirrorMountStatus.Bound : AaaMirrorMountStatus.TargetUnavailable, role);
            else waiting.Add(mount);
        }

        long now = clock.GetTimestamp();
        if (waiting.Count == 0 || approvalCheck is not null ||
            lastApprovalCheck is { } last && clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
        lastApprovalCheck = now;
        approvalCheck = CheckAndFollowAsync(waiting.ToArray(), stopping.Token);
    }

    private async Task<ApprovalCheck> CheckAndFollowAsync(Mount[] waiting, CancellationToken cancellation)
    {
        var access = await Member.GetRoleAccessAsync(cancellation).ConfigureAwait(false);
        if (access is not null)
        {
            var ready = waiting.Select(mount => mount.Pairing.Result!.Value).Distinct().Intersect(access.Approved).ToArray();
            if (ready.Length != 0) await Receiver.FollowRolesAsync(ready, cancellation).ConfigureAwait(false);
        }
        return new(waiting, access);
    }

    private void Finish(Mount mount, AaaMirrorMountStatus status, Guid? role = null)
    {
        mounts.Remove(mount.Actor);
        if (mount.Cancellation.IsCancellationRequested) mount.Result.TrySetCanceled(mount.Cancellation);
        else mount.Result.TrySetResult(new(status, role));
    }

    private ActorBinding? ResolvePublishedActor(Guid role) =>
        !string.IsNullOrWhiteSpace(layout) && publications.TryGetValue(role, out var selected) &&
        editor.HasMirrorSource(selected.Actor) ? selected.Actor.Binding : null;

    private Guid? ResolveNativeRole(ulong nativeId, bool forGaze = false)
    {
        var local = publications.Keys.Where(role => ResolvePublishedActor(role) is { } binding &&
            editor.MatchesMirrorActorTarget(binding, nativeId)).Select(Receiver.CanonicalDutyRole).Distinct().Take(2).ToArray();
        var remote = Receiver.ResolveBoundRole(nativeId, forGaze);
        return local.Length == 0 ? remote : local.Length == 1 && (remote == null || remote == local[0]) ? local[0] : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        stopping.Cancel();
        var controls = mounts.Values.Select(mount => ObserveControlAsync(mount.Pairing)).ToList();
        controls.Add(CloseProjectWriterAsync());
        DisableSharedTimeline();
        try { DetachSharedScene(); }
        catch (Exception error) { controls.Add(Task.FromException(error)); }
        if (approvalCheck is { } check) controls.Add(ObserveControlAsync(check));
        if (batchImport is { } batch)
        {
            if (batch.Check is { } importCheck) controls.Add(ObserveControlAsync(importCheck));
            FinishImport(batch, roomAvailable: false);
        }
        foreach (var mount in mounts.Values.ToArray()) Finish(mount, AaaMirrorMountStatus.RoomClosed);
        foreach (Guid role in publications.Keys.ToArray()) _ = Withdraw(role);
        var receiverCleanup = Receiver.DisposeAsync().AsTask();
        try { await Task.WhenAll(withdrawals.Values.Concat(controls).Append(receiverCleanup)).ConfigureAwait(false); }
        finally
        {
            stopping.Dispose();
            try { await publisher.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (Host is null) await ObserveControlAsync(Member.LeaveAsync()).ConfigureAwait(false);
            }
        }
    }

    private static async Task ObserveControlAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { /* Closing still releases the other room resources. */ }
    }
}
