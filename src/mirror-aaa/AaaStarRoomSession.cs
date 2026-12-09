#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AaaP2p;
using TimelineRecorder.Entities;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;

namespace TimelineRecorder.Mirror.Aaa;

internal sealed class AaaStarRoomSession : IAsyncDisposable
{
    private readonly TimelineController editor;
    private readonly StarHost? host;
    private readonly AaaStarActorPublisher publisher;
    private readonly PhantomView view;
    private readonly AaaRoomPlayback playback;
    private readonly CancellationTokenSource maintenanceStop = new();
    private readonly Task? maintenance;
    private TimelineActorEntity? sourceActor;
    private AaaMirrorActorFeed? feed;
    private Task? withdrawal;
    private string? sourceRig;
    private long nextRigCheck;
    private bool networkPaused;
    internal bool SourceRemoved { get; private set; }
    private bool disposed;
    internal int? DirectPort { get; private set; }
    internal string[] DirectAddresses { get; private set; } = [];

    private AaaStarRoomSession(TimelineController editor, StarHost? host, StarGuest? guest, Func<ushort, bool>? hasAnimation,
        Func<StarGuest, CancellationToken, Task<StarGuest>>? resume = null)
    {
        this.editor = editor;
        this.host = host;
        publisher = host != null ? new(host) : new(guest!, resume);
        view = host?.View ?? guest!.View;
        playback = new(editor, actor => editor.ReadMirrorRigIdentity(actor) ?? string.Empty, hasAnimation);
        maintenance = host?.MaintainAsync(maintenanceStop.Token);
    }

    internal static async Task<AaaStarRoomSession> OpenAsync(TimelineController editor, Uri? signal, string? stun,
        CancellationToken stop, Func<ushort, bool>? hasAnimation = null, int? directPort = null,
        Action<PeerAdmission>? onAdmitted = null)
    {
        var host = new StarHost(signal, stun, ValidateCue, onAdmitted);
        try
        {
            await host.OpenAsync(stop).ConfigureAwait(false);
            if (directPort is { } port) BindDirect(host, port);
            var room = new AaaStarRoomSession(editor, host, null, hasAnimation);
            if (directPort is { } bound) room.SetDirectAddresses(bound);
            return room;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<AaaStarRoomSession> JoinAsync(TimelineController editor, Uri signal, string? stun, string code,
        CancellationToken stop, Func<ushort, bool>? hasAnimation = null, Action<PeerAdmission>? onAdmitted = null)
    {
        var guest = await StarGuest.JoinAsync(signal, stun, code, new(), stop, onAdmitted: onAdmitted).ConfigureAwait(false);
        return new(editor, null, guest, hasAnimation, (previous, token) =>
            StarGuest.JoinAsync(signal, stun,
                previous.ResumeCode ?? throw new RoomResumeDeniedException(),
                previous.View, token, previous.Member, previous.Resume, previous.Room, previous.HostKey, onAdmitted: onAdmitted));
    }

    internal static async Task<AaaStarRoomSession> JoinDirectAsync(TimelineController editor, string address, string? stun, string code,
        CancellationToken stop, Func<ushort, bool>? hasAnimation = null, Action<DirectJoinPhase>? onPhase = null,
        Action<PeerAdmission>? onAdmitted = null)
    {
        var guest = await StarGuest.JoinDirectAsync(address, stun, code, new(), stop,
            onPhase: onPhase, onAdmitted: onAdmitted).ConfigureAwait(false);
        return new(editor, null, guest, hasAnimation, (previous, token) =>
            StarGuest.JoinDirectAsync(address, stun,
                previous.ResumeCode ?? throw new RoomResumeDeniedException(),
                previous.View, token, previous.Member, previous.Resume, previous.Room, previous.HostKey, onAdmitted: onAdmitted));
    }

    internal void EnableDirect(int port)
    {
        if (host == null || DirectPort.HasValue || disposed) return;
        BindDirect(host, port);
        SetDirectAddresses(port);
    }

    private static void BindDirect(StarHost host, int port) =>
        host.EnableDirect(new(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, port));

    private void SetDirectAddresses(int port)
    {
        DirectPort = port;
        try
        {
            DirectAddresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address)
                .Where(address => !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal &&
                    (address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                .Distinct()
                .OrderBy(address => address.AddressFamily)
                .Select(address => new IPEndPoint(address, port).ToString())
                .ToArray();
        }
        catch (NetworkInformationException) { DirectAddresses = []; }
    }

    internal bool Hosting => host != null;
    internal string? RoomCode => host?.ActiveCode;
    internal bool Sharing => feed != null;
    internal bool SharingConfirmed => feed?.LastWrite?.Accepted == true;
    internal MirrorSourceProgress SourceProgress => feed?.Progress ?? MirrorSourceProgress.Layout;
    internal MirrorActorReadStatus SourceRead => feed?.ReadStatus ?? MirrorActorReadStatus.NotRead;
    internal bool SourceInWorkspace => sourceActor != null && editor.ActorWorkspaceEntries.Contains(sourceActor);
    internal bool SourceHasBinding => feed?.HasBinding == true;
    internal bool SourceBindingCurrent => feed?.BindingIsCurrent == true;
    internal MirrorWriteResult? SourceReceipt => feed?.LastWrite;
    internal MirrorOwnPlaybackProgress OwnProgress => playback.OwnProgress;
    internal void LogOwnRoot(Dalamud.Plugin.Services.IPluginLog log)
    {
        if (feed is { } sharing) playback.LogOwnRoot(view, sharing.RoleId, sharing.LastNativeRoot, sharing.LastWireRoot, log);
    }
    internal (int States, int Own, int VisibleOwn) ReadPlaybackCounts() => view.ReadPlaybackCounts();
    internal Exception? NetworkFault => publisher.Fault;
    internal bool Reconnecting => publisher.Reconnecting;
    internal Exception? SourceFault => feed?.Fault;
    internal RoomMember[] Members => host?.ReadMembers() ?? [];
    internal bool ShowOwnPhantom { set => view.ShowOwnPhantom = value; }

    internal Task<bool> RevokeAsync(Guid member, CancellationToken stop) =>
        host?.KickAsync(member, stop) ?? Task.FromResult(false);

    internal Task RenewCodeAsync(CancellationToken stop) => host?.RefreshCodeAsync(stop) ?? Task.CompletedTask;

    internal bool TryShare(TimelineActorEntity actor)
    {
        if (disposed || feed != null || withdrawal is { IsCompleted: false } ||
            !editor.TryReserveMirrorSource(actor)) return false;
        SourceRemoved = false;
        AaaMirrorActorSource? source = null;
        try
        {
            source = new(editor, actor, ResolveRole) { ResolveRoomGazeTarget = ResolveRole };
            feed = new(publisher, source, Guid.NewGuid(), "without-pose", []);
            sourceActor = actor;
            sourceRig = null;
            nextRigCheck = 0;
            return true;
        }
        catch
        {
            try { source?.Dispose(); }
            finally { editor.ReleaseMirrorSource(actor); }
            throw;
        }
    }

    internal Task StopSharingAsync()
    {
        if (feed is not { } sharing || sourceActor is not { } actor) return withdrawal ?? Task.CompletedTask;
        feed = null;
        sourceActor = null;
        try { return withdrawal = sharing.DisposeAsync().AsTask(); }
        finally { editor.ReleaseMirrorSource(actor); }
    }

    internal MirrorActorPlaybackStatus Advance(string? layout, Func<TimelineActorEntity, bool> poseMode,
        MirrorRootDisplay? ownDisplay = null)
    {
        bool paused = publisher.Reconnecting;
        if (paused && !networkPaused) playback.PauseNetwork();
        networkPaused = paused;
        if (sourceActor is { } actor && feed is { } sharing && editor.ActorWorkspaceEntries.Contains(actor))
        {
            bool activePose = layout != null && poseMode(actor);
            if (activePose && editor.HasAuthoredPoseEdits(actor)) RefreshRig(actor, sharing);
            sharing.Advance(layout, activePose);
        }
        else if (feed != null)
        {
            SourceRemoved = true;
            _ = StopSharingAsync();
        }
        return paused ? MirrorActorPlaybackStatus.WaitingForFrame : playback.Advance(view, layout, DateTimeOffset.UtcNow, ownDisplay);
    }

    private void RefreshRig(TimelineActorEntity actor, AaaMirrorActorFeed sharing)
    {
        long now = Environment.TickCount64;
        if (now < nextRigCheck) return;
        nextRigCheck = now + 1000;
        if (editor.ReadMirrorRig(actor) is { } rig && rig.Id != sourceRig)
        {
            sharing.SetRig(rig.Id, rig.Bones);
            sourceRig = rig.Id;
        }
    }

    private Guid? ResolveRole(ulong nativeId) =>
        sourceActor is { } source && editor.MatchesMirrorActorTarget(source.Binding, nativeId)
            ? feed?.RoleId : playback.ResolveNativeRole(nativeId);

    private static bool ValidateCue(MirrorActorCue cue)
    {
        if (cue.Kind is MirrorActorCueKind.AnimationStart or MirrorActorCueKind.AnimationStop)
        {
            var filled = AaaMirrorPayloads.ReadAnimationCue(cue);
            return cue.Kind == MirrorActorCueKind.AnimationStop || filled.ActionTimelineId != 0;
        }
        _ = AaaMirrorPayloads.ReadVfxCue(cue);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        publisher.BeginClosing();
        Task stopping = StopSharingAsync();
        try
        {
            playback.Dispose();
            await stopping.ConfigureAwait(false);
        }
        finally
        {
            maintenanceStop.Cancel();
            try
            {
                if (!Hosting && publisher.Fault == null) await publisher.LeaveAsync().ConfigureAwait(false);
            }
            finally
            {
                await publisher.DisposeAsync().ConfigureAwait(false);
                if (host != null) await host.DisposeAsync().ConfigureAwait(false);
                if (maintenance != null)
                {
                    try { await maintenance.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (maintenanceStop.IsCancellationRequested) { }
                }
                maintenanceStop.Dispose();
            }
        }
    }
}
