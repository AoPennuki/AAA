#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AaaP2p;
using Dalamud.Plugin.Services;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;

namespace TimelineRecorder.Mirror;

internal sealed class AaaStarRoomRuntime
{
    internal sealed record View(bool Available, bool Busy, bool InRoom, bool Hosting, string? RoomCode,
        bool Sharing, bool ShowOwnPhantom, string Status, RoomMember[] Members, int? DirectPort, string[] DirectAddresses,
        bool LocalPreview, bool SharedFrameAccepted);
    internal readonly record struct ActorDiagnostics(MirrorLayoutReadiness Layout, int? InitState, bool Hosting,
        bool Selected, bool InWorkspace, bool HasBinding, bool BindingCurrent, MirrorSourceProgress Capture,
        MirrorActorReadStatus Read, bool? Accepted, string ReceiptReason, string? Fault, bool ShowOwn, bool SourceRemoved,
        MirrorOwnPlaybackProgress OwnPlayback);

    private const string LocalPreviewLayout = "aaa-local-preview";

    private readonly TimelineController editor;
    private readonly IPluginLog log;
    private readonly Uri? signaling;
    private readonly string? stun;
    private readonly Func<ushort, bool>? hasAnimation;
    private readonly ConcurrentQueue<Action> commands = new();
    private AaaStarRoomSession? session;
    private Task<AaaStarRoomSession>? opening;
    private Task? closing;
    internal Task ShutdownCompletion => closing ?? Task.CompletedTask;
    private Task? roomControl;
    private CancellationTokenSource? openingStop;
    private CancellationTokenSource? lifetime;
    private bool openingDirectHost;
    private bool openingDirectGuest;
    private int openingDirectPhase;
    private bool nativeVerified;
    private bool localPreview;
    private TimelineActorEntity? initialShare;
    private bool showOwn;
    private MirrorRootDisplay ownRootDisplay = MirrorRootDisplay.Default;
    private string idle = "未加入镜像房间";
    private string? actionStatus;
    private View view;
    private ActorDiagnostics? lastLoggedDiagnostics;
    private long nextDiagnostics;
    private long nextTransitionLog;
    private long nextRootTrace;
    internal bool TraceOwnRoot { get; set; }
    private int disposed;

    internal AaaStarRoomRuntime(TimelineController editor, IPluginLog log, string pluginDirectory)
        : this(editor, log, ReadSignal(), "stun:stun.l.google.com:19302")
    {
        NativeRtc.ConfigurePluginDirectory(pluginDirectory);
    }

    internal AaaStarRoomRuntime(TimelineController editor, IPluginLog log, Uri? signaling, string? stun,
        Func<ushort, bool>? hasAnimation = null)
    {
        this.editor = editor;
        this.log = log;
        this.signaling = signaling;
        this.stun = stun;
        this.hasAnimation = hasAnimation;
        view = new(signaling != null, false, false, false, null, false, false, idle, [], null, [], false, false);
    }

    internal View Snapshot => Volatile.Read(ref view);
    internal bool NeedsLayout => session != null || opening != null || !commands.IsEmpty;

    internal void Create(TimelineActorEntity? selected) => Post(() => BeginOpen(null, selected));

    internal void PreviewLocal(TimelineActorEntity selected) =>
        Post(() => BeginOpen(null, selected, preview: true));

    internal void CreateDirect(int port, TimelineActorEntity? selected) => Post(() =>
    {
        if (port is < 1 or > 65535) { idle = "监听端口必须在 1–65535 之间"; return; }
        BeginOpen(null, selected, listenPort: port);
    });

    internal void EnableDirect(int port) => Post(() =>
    {
        if (session is not { Hosting: true, DirectPort: null } room) return;
        if (port is < 1 or > 65535) { actionStatus = "监听端口必须在 1–65535 之间"; return; }
        try
        {
            room.EnableDirect(port);
            log.Information("AAA mirror direct listener opened on TCP {Port}.", port);
            actionStatus = null;
        }
        catch (SocketException error)
        {
            log.Debug(error, "AAA mirror direct listener could not open.");
            actionStatus = ListenFailure(error);
        }
    });

    internal void Join(string code, TimelineActorEntity? selected) => Post(() => BeginJoin(code, selected, null));

    internal void JoinDirect(string address, string code, TimelineActorEntity? selected) => Post(() =>
    {
        if (!DirectSignal.TryParseAddress(address, out _))
        {
            idle = "房主地址格式无效，请填写 IP:端口、[IPv6]:端口或域名:端口";
            return;
        }
        BeginJoin(code, selected, address.Trim());
    });

    private void BeginJoin(string code, TimelineActorEntity? selected, string? directAddress)
    {
        try { BeginOpen(MatchCode.Parse(code).Text, selected, directAddress: directAddress); }
        catch (FormatException) { idle = "房间码格式无效"; }
    }

    private void BeginOpen(string? code, TimelineActorEntity? selected, int? listenPort = null,
        string? directAddress = null, bool preview = false)
    {
        if (session != null || opening != null || closing is { IsCompleted: false }) return;
        openingDirectHost = listenPort.HasValue;
        openingDirectGuest = directAddress != null;
        if (!preview && !openingDirectHost && !openingDirectGuest && signaling == null)
        {
            idle = "自动配对需要项目配置房间信令";
            return;
        }
        if (!preview && !nativeVerified)
        {
            try
            {
                log.Information("AAA mirror native loader ready. {NativeDetails}", NativeRtc.VerifyAvailable());
                nativeVerified = true;
            }
            catch (Exception error) when (IsNativeLoadFailure(error))
            {
                idle = NativeLoadStatus(error);
                LogNativeFailure(error);
                return;
            }
        }
        localPreview = preview;
        lifetime = new();
        openingStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        openingStop.CancelAfter(TimeSpan.FromSeconds(20));
        initialShare = selected;
        idle = preview ? "正在准备本地镜像" : code == null ? "正在创建房间" : "正在与房主建立连接";
        if (code == null)
            opening = AaaStarRoomSession.OpenAsync(editor, preview || openingDirectHost ? null : signaling,
                preview ? null : stun, openingStop.Token, hasAnimation, listenPort, LogPeerAdmission);
        else if (directAddress != null)
        {
            Volatile.Write(ref openingDirectPhase, (int)DirectJoinPhase.LocalIce);
            opening = AaaStarRoomSession.JoinDirectAsync(editor, directAddress, stun, code, openingStop.Token, hasAnimation,
                phase => Volatile.Write(ref openingDirectPhase, (int)phase), LogPeerAdmission);
        }
        else
            opening = AaaStarRoomSession.JoinAsync(editor, signaling!, stun, code, openingStop.Token, hasAnimation, LogPeerAdmission);
    }

    internal void Share(TimelineActorEntity actor) => Post(() =>
    {
        if (session is not { } room || room.Sharing) return;
        actionStatus = room.TryShare(actor) ? null : "所选演员不在工作区或不能用作分享来源";
    });

    internal void StopSharing() => Post(() =>
    {
        if (session is { Sharing: true } room && roomControl == null)
        {
            roomControl = room.StopSharingAsync();
            actionStatus = null;
        }
    });

    internal void SetOwnRootDisplay(MirrorRootDisplay display) => Post(() => ownRootDisplay = display.Normalize());

    internal void SetShowOwnPhantom(bool show) => Post(() =>
    {
        showOwn = show;
        if (session is { } room) room.ShowOwnPhantom = localPreview || show;
    });

    internal void Revoke(Guid member) => Post(() =>
    {
        if (session is { Hosting: true } room && lifetime != null && roomControl == null)
            roomControl = room.RevokeAsync(member, lifetime.Token);
    });

    internal void RenewCode() => Post(() =>
    {
        if (session is { Hosting: true } room && lifetime != null && roomControl == null)
            roomControl = room.RenewCodeAsync(lifetime.Token);
    });

    internal void Leave() => Post(() => CloseOnFramework("已退出房间"));

    private void Post(Action action)
    {
        if (Volatile.Read(ref disposed) == 0) commands.Enqueue(action);
    }

    internal void Advance(string? layout, Func<TimelineActorEntity, bool> poseMode, bool sceneReady = true) =>
        AdvanceWithLayout(new(layout, layout != null ? MirrorLayoutReadiness.Ready : MirrorLayoutReadiness.NotRead),
            poseMode, sceneReady);

    internal void AdvanceWithLayout(MirrorLayoutSample layout, Func<TimelineActorEntity, bool> poseMode, bool sceneReady)
    {
        if (Volatile.Read(ref disposed) != 0 || !NeedsLayout && closing == null) return;
        while (commands.TryDequeue(out var action)) action();
        if (closing is { IsCompleted: true }) closing = null;
        if (roomControl is { IsCompleted: true } completed)
        {
            roomControl = null;
            if (completed.Exception is { } error)
            {
                log.Debug(error.GetBaseException(), "AAA mirror room operation failed.");
                actionStatus = "房间操作未确认";
            }
        }
        if (opening is { IsCompleted: true } opened)
        {
            opening = null;
            openingStop?.Dispose();
            openingStop = null;
            if (opened.IsCompletedSuccessfully)
            {
                session = opened.Result;
                if (session.DirectPort is { } port)
                    log.Information("AAA mirror direct room opened on TCP {Port}.", port);
                session.ShowOwnPhantom = localPreview || showOwn;
                if (initialShare is { } actor && !session.TryShare(actor))
                    actionStatus = "已连接，所选演员不在工作区或不能用作分享来源";
                initialShare = null;
            }
            else
            {
                var failure = opened.Exception?.GetBaseException();
                if (failure != null && IsNativeLoadFailure(failure)) LogNativeFailure(failure);
                else if (openingDirectGuest)
                    log.Warning("AAA mirror direct join failed at {Phase}. Error={Error}; SocketError={SocketError}",
                        (DirectJoinPhase)Volatile.Read(ref openingDirectPhase), failure?.GetType().Name ?? "Deadline",
                        failure is SocketException socketError ? socketError.SocketErrorCode.ToString() : "none");
                else if (failure != null) log.Debug(failure, "AAA mirror room could not open.");
                CloseOnFramework(failure switch
                {
                    { } native when IsNativeLoadFailure(native) => NativeLoadStatus(native),
                    SocketException socket when openingDirectHost => ListenFailure(socket),
                    _ when openingDirectGuest => DirectJoinStatus((DirectJoinPhase)Volatile.Read(ref openingDirectPhase), failed: true),
                    _ => "无法建立镜像连接，请核对房间码或网络"
                });
            }
        }
        if (session is { NetworkFault: { } networkFault })
        {
            log.Debug(networkFault, "AAA mirror connection ended.");
            CloseOnFramework(networkFault is RoomResumeDeniedException ? "房间已关闭或权限已撤销" : "镜像连接已断开");
        }
        var playback = MirrorActorPlaybackStatus.WaitingForProfile;
        if (session is { } active)
        {
            // This sentinel stays in the local-only room. Network rooms still require an actual layout identity.
            string? activeLayout = localPreview ? (sceneReady ? layout.Identity ?? LocalPreviewLayout : null) : layout.Identity;
            playback = active.Advance(activeLayout, poseMode, ownRootDisplay);
            var fault = active.SourceFault;
            var receipt = active.SourceReceipt;
            ObserveActorDiagnostics(active, layout, receipt, fault);
            if (TraceOwnRoot && (localPreview || showOwn) && Environment.TickCount64 >= nextRootTrace)
            {
                nextRootTrace = Environment.TickCount64 + 250;
                active.LogOwnRoot(log);
            }
            if (fault != null)
            {
                Forget(active.StopSharingAsync());
                actionStatus = receipt?.Accepted switch
                {
                    false => "房主拒绝了演员状态，已停止分享",
                    true => "首帧已确认，后续同步失败，已停止分享",
                    _ => "演员首帧提交失败，已停止分享"
                };
            }
        }
        var room = session;
        string status = room == null ? opening != null && openingDirectGuest
            ? DirectJoinStatus((DirectJoinPhase)Volatile.Read(ref openingDirectPhase), failed: false) : idle :
            room.Reconnecting ? "正在重新连接房主" : actionStatus ?? (room.SourceRemoved
            ? "分享的演员已移出工作区，已停止分享"
            : room.Sharing && !room.SharingConfirmed
                ? SourceStatus(room, layout.Readiness)
                : (localPreview || showOwn) && room.SharingConfirmed && room.OwnProgress != MirrorOwnPlaybackProgress.NoState
                    ? OwnPlaybackStatus(room.OwnProgress, localPreview)
                    : playback switch
        {
            MirrorActorPlaybackStatus.Current => localPreview ? "本地镜像已显示" : "镜像正在同步",
            MirrorActorPlaybackStatus.WaitingForLayout => "等待双方进入同一场景",
            MirrorActorPlaybackStatus.WaitingForModel or MirrorActorPlaybackStatus.WaitingForTarget => "等待镜像演员模型就绪",
            _ when localPreview => "请选择可读取的本地演员开始测试",
            _ when room.Hosting && showOwn && room.SharingConfirmed => "首帧已确认，等待房主视图收到自身角色状态",
            _ when room.Hosting && !room.Sharing => "房间已开启，尚未分享演员。请选择工作区演员后分享。",
            _ when room.Hosting => "首帧已确认，自身镜像已隐藏",
            _ => "已加入房间，等待共享演员"
        });
        Volatile.Write(ref view, new(signaling != null,
            opening != null || closing is { IsCompleted: false } || roomControl != null || room?.Reconnecting == true,
            room != null && !localPreview, room?.Hosting == true && !localPreview,
            localPreview ? null : room?.RoomCode, room?.Sharing == true, showOwn, status,
            room?.Members ?? [], room?.DirectPort, room?.DirectAddresses ?? [], localPreview && (room != null || opening != null),
            room?.SharingConfirmed == true));
    }

    private static string SourceStatus(AaaStarRoomSession room, MirrorLayoutReadiness layout)
    {
        if (room.SourceProgress == MirrorSourceProgress.Layout)
            return layout switch
            {
                MirrorLayoutReadiness.NativeAddressUnavailable => "当前客户端无法读取已加载布局",
                MirrorLayoutReadiness.MissingResource or MirrorLayoutReadiness.InvalidResourceName => "已加载场景的布局资源不可用",
                _ => "等待当前场景加载或识别"
            };
        return room.SourceRead switch
        {
            MirrorActorReadStatus.NoBinding or MirrorActorReadStatus.BindingChanged => "分享演员的游戏绑定未就绪",
            MirrorActorReadStatus.MirrorOutput => "镜像接收目标不能用作分享来源",
            MirrorActorReadStatus.Redrawing => "等待分享演员完成模型重绘",
            MirrorActorReadStatus.NoAppearanceDriver or MirrorActorReadStatus.AppearanceRead or
                MirrorActorReadStatus.InvalidAppearance => "等待读取分享演员的外观",
            MirrorActorReadStatus.RootRead or MirrorActorReadStatus.InvalidRoot => "等待读取分享演员的根位移",
            MirrorActorReadStatus.AnimationRead => "等待读取分享演员的动画",
            _ => "正在提交分享演员的首帧"
        };
    }

    private static string OwnPlaybackStatus(MirrorOwnPlaybackProgress progress, bool preview) => progress switch
    {
        MirrorOwnPlaybackProgress.Current => preview ? "本地镜像已显示" : "自身镜像已显示",
        MirrorOwnPlaybackProgress.WaitingForLayout => "等待自身镜像的布局与当前场景一致",
        MirrorOwnPlaybackProgress.InvalidPayload => "自身镜像首帧未通过本地回放校验",
        MirrorOwnPlaybackProgress.Attach => "正在生成自身镜像演员",
        MirrorOwnPlaybackProgress.Model => "等待镜像演员模型就绪",
        _ => "正在应用自身镜像的状态"
    };

    private void ObserveActorDiagnostics(AaaStarRoomSession room, MirrorLayoutSample layout, MirrorWriteResult? receipt,
        Exception? fault)
    {
        bool wantsOwn = localPreview || showOwn;
        if (!room.Sharing && !room.SourceRemoved && !wantsOwn && lastLoggedDiagnostics == null) return;

        // Log bounded state transitions and occasional stalled samples. Never include identities, addresses or payloads.
        var diagnostics = new ActorDiagnostics(layout.Readiness, layout.InitState, room.Hosting, room.Sharing,
            room.SourceInWorkspace, room.SourceHasBinding, room.SourceBindingCurrent, room.SourceProgress, room.SourceRead,
            receipt?.Accepted, receipt?.Accepted switch
            {
                true => "Accepted",
                false => "RoomRejected",
                _ => "NoReceipt"
            }, fault?.GetType().Name, wantsOwn, room.SourceRemoved, room.OwnProgress);
        long now = Environment.TickCount64;
        bool changed = lastLoggedDiagnostics != diagnostics;
        bool waiting = room.Sharing && (!room.SharingConfirmed || wantsOwn && room.OwnProgress != MirrorOwnPlaybackProgress.Current);
        if (fault == null && !(changed && now >= nextTransitionLog) && !(waiting && now >= nextDiagnostics)) return;
        lastLoggedDiagnostics = diagnostics;
        nextTransitionLog = now + 500;
        nextDiagnostics = now + 5000;
        var (states, own, visibleOwn) = room.ReadPlaybackCounts();
        log.Information(
            "AAA mirror actor Host={Host} Layout={Layout} InitState={InitState} Selected={Selected} Workspace={Workspace} " +
            "HasBinding={HasBinding} CurrentBinding={CurrentBinding} Capture={Capture} Read={Read} Accepted={Accepted} " +
            "ReceiptReason={ReceiptReason} Sequence={Sequence} Revision={Revision} Version={Version} Fault={Fault} " +
            "ViewStates={ViewStates} Own={Own} VisibleOwn={VisibleOwn} ShowOwn={ShowOwn} OwnPlayback={OwnPlayback} SourceRemoved={SourceRemoved}",
            diagnostics.Hosting, diagnostics.Layout, diagnostics.InitState, diagnostics.Selected, diagnostics.InWorkspace,
            diagnostics.HasBinding, diagnostics.BindingCurrent, diagnostics.Capture, diagnostics.Read, diagnostics.Accepted,
            diagnostics.ReceiptReason, receipt?.Sequence, receipt?.Revision, receipt?.DeliverySequence, diagnostics.Fault,
            states, own, visibleOwn, diagnostics.ShowOwn, diagnostics.OwnPlayback, diagnostics.SourceRemoved);
    }

    internal void ReleaseOnFramework() => CloseOnFramework("镜像更新失败，已释放本地控制");

    internal void ShutdownOnFramework()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        commands.Clear();
        CloseOnFramework("镜像已关闭");
    }

    private void CloseOnFramework(string status)
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        openingStop?.Dispose();
        openingStop = null;
        if (session is { } room) closing = room.DisposeAsync().AsTask();
        else if (opening is { } unclaimed) closing = CloseUnclaimedAsync(unclaimed);
        session = null;
        localPreview = false;
        opening = null;
        initialShare = null;
        Forget(closing);
        Forget(roomControl);
        roomControl = null;
        actionStatus = null;
        lastLoggedDiagnostics = null;
        nextDiagnostics = nextTransitionLog = 0;
        idle = status;
    }

    private static async Task CloseUnclaimedAsync(Task<AaaStarRoomSession> opening)
    {
        try { await (await opening.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private void Forget(Task? task)
    {
        if (task != null)
            _ = task.ContinueWith(failed => log.Debug(failed.Exception!.GetBaseException(), "AAA mirror room cleanup ended."),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void LogPeerAdmission(PeerAdmission admission) =>
        log.Information("AAA mirror peer admitted. Host={Host} Signaling={Signaling} Resumed={Resumed} Ice={Ice}",
            admission.Hosting, admission.Signaling, admission.Resumed, admission.IcePath);

    private static string ListenFailure(SocketException error) => error.SocketErrorCode switch
    {
        SocketError.AddressAlreadyInUse => "直连监听端口已被占用，请更换端口",
        SocketError.AccessDenied => "系统拒绝直连监听，请检查该端口和系统权限",
        _ => "无法启动直连监听，请核对端口和本机网络"
    };

    private static bool IsNativeLoadFailure(Exception error) =>
        error is NativeRtcLoadException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;

    private static string DirectJoinStatus(DirectJoinPhase phase, bool failed) => (phase, failed) switch
    {
        (DirectJoinPhase.TcpConnect, false) => "正在连接房主 TCP 地址",
        (DirectJoinPhase.TcpConnect, true) => "房主 TCP 地址不可达，请核对地址、端口和网络",
        (DirectJoinPhase.SignalReply, false) => "已连接房主 TCP，正在等待房间响应",
        (DirectJoinPhase.SignalReply, true) => "房主 TCP 已连通，未收到有效房间响应。请核对房间码和有效期",
        (DirectJoinPhase.HostProof, false) => "正在验证房主身份",
        (DirectJoinPhase.HostProof, true) => "房主身份或信令验证失败，请核对房主地址和房间码",
        (DirectJoinPhase.UdpChannel, false) => "房主已验证，正在建立 UDP 数据通道",
        (DirectJoinPhase.UdpChannel, true) => "TCP 信令已完成，UDP 数据通道未建立。请检查两端的 UDP 路径",
        (DirectJoinPhase.Membership, false) => "数据通道已连通，正在等待房主确认加入",
        (DirectJoinPhase.Membership, true) => "数据通道已连通，房主未确认加入。请检查房间状态",
        (_, false) => "正在准备本机 UDP 直连候选",
        _ => "本机 UDP 候选准备失败，详细阶段见 Dalamud 日志"
    };

    private void LogNativeFailure(Exception error) =>
        log.Warning("AAA mirror native loader failed. {ErrorType} HResult={HResult:X8} {NativeDetails}",
            error.GetType().Name, error.HResult, error.Message);

    private static string NativeLoadStatus(Exception error) => error switch
    {
        NativeRtcLoadException { Failure: NativeRtcFailure.MissingFile } => "缺少 datachannel.dll，请解压并加载完整的 AAA 安装包。",
        NativeRtcLoadException { Failure: NativeRtcFailure.Dependency } or DllNotFoundException =>
            "镜像原生依赖加载失败，请核对完整安装包及 Dalamud 日志。",
        NativeRtcLoadException { Failure: NativeRtcFailure.Architecture } or BadImageFormatException =>
            "镜像组件架构不匹配，请使用 Windows x64 安装包。",
        NativeRtcLoadException { Failure: NativeRtcFailure.Export } or EntryPointNotFoundException =>
            "镜像组件接口不匹配，请使用同一安装包内的文件。",
        NativeRtcLoadException { Failure: NativeRtcFailure.Unreadable } => "无法读取镜像组件，请检查安装目录。",
        _ => "Windows 无法加载镜像组件，详细错误见 Dalamud 日志。"
    };

    private static Uri? ReadSignal()
    {
        using var resource = typeof(AaaStarRoomRuntime).Assembly.GetManifestResourceStream("AAA.MirrorRoomSignalEndpoint");
        if (resource != null)
        {
            using var reader = new StreamReader(resource);
            return Parse(reader.ReadToEnd(), loopbackTest: false);
        }
        return Parse(Environment.GetEnvironmentVariable("AAA_MIRROR_STAR_LOOPBACK_TEST"), loopbackTest: true);

        static Uri? Parse(string? raw, bool loopbackTest) =>
            Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var address) &&
            (loopbackTest ? address.IsLoopback && address.Scheme is "ws" or "wss" : address.Scheme == "wss") &&
            address.AbsolutePath == "/" && address.UserInfo.Length == 0 && address.Query.Length == 0 &&
            address.Fragment.Length == 0 ? address : null;
    }
}
