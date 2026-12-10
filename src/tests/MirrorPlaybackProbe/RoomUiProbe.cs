using System.Collections.Concurrent;
using System.Numerics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Entities;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror;
using TimelineRecorder.Recording;
using TimelineRecorder.Ui;

namespace AaaP2p;

internal static class RoomUiProbe
{
    internal static void Verify(Uri signaling, string pin)
    {
        SignalClient.PinLoopbackForTest(signaling, pin);
        const string layout = "verified-layout.lvb";
        string? guestLayout = "other-layout.lvb";
        var hostGame = new TestGame { ModelsReady = true, SourceX = 10 };
        var guestGame = new TestGame { SourceX = 20 };
        var observerGame = new TestGame { ModelsReady = true };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        using var observerEditor = observerGame.CreateEditor();
        var hostActor = AddActor(hostEditor, "Room host");
        var guestActor = AddActor(guestEditor, "Room guest");
        var admissionLog = new ConcurrentQueue<PeerAdmission>();
        var host = Create(hostEditor);
        var guest = Create(guestEditor);
        var observer = Create(observerEditor);
        var unconfigured = new AaaStarRoomRuntime(hostEditor, TestGame.CreateLog(), null, null);

        try
        {
            Require(!unconfigured.Snapshot.Available, "without a project signal, player is not prompted for a server URL");
            unconfigured.Create(hostActor);
            unconfigured.Advance(layout, _ => false);
            Require(!unconfigured.Snapshot.Busy && !unconfigured.Snapshot.InRoom, "an unconfigured client cannot open a room");

            ClickRoomPanel(hostEditor, host, hostActor, null);
            WaitFor(() => host.Snapshot is { Hosting: true, RoomCode: not null }, "host creates a reusable room code");
            string code = host.Snapshot.RoomCode!;
            guest.Join("invalid", guestActor);
            Advance();
            Require(!guest.Snapshot.InRoom && guest.Snapshot.Status == "房间码格式无效", "incorrect code is reported before joining");

            ClickRoomPanel(guestEditor, guest, guestActor, code);
            int directPort = ReserveDirectPort();
            host.EnableDirect(directPort);
            host.Advance(layout, _ => false);
            Require(host.Snapshot.DirectPort == directPort, "an automatic room can also listen for manual connections");
            observer.JoinDirect($"127.0.0.1:{directPort}", code, null);
            WaitFor(() => guest.Snapshot.InRoom && observer.Snapshot.InRoom && host.Snapshot.Members.Length == 2,
                "two guests join with exactly the same room code");
            WaitFor(() => HasAdmission(admissionLog, RoomSignalingRoute.Rendezvous) &&
                HasAdmission(admissionLog, RoomSignalingRoute.DirectTcp), "each admitted peer reports the negotiated path on both sides");
            WaitFor(() => guest.Snapshot.Status == "等待双方进入同一场景", "different layout waits for the same scene");
            Require(Mirrors(guestEditor).Length == 0, "guest does not mount a different layout");
            guestLayout = layout;
            WaitFor(() => guest.Snapshot.Status == "等待镜像演员模型就绪", "model initialization is visible");
            guestGame.ModelsReady = true;
            WaitFor(() => guest.Snapshot.Status == "镜像正在同步" && observer.Snapshot.Status == "镜像正在同步" &&
                Mirrors(observerEditor).Length == 2 && Mirrors(hostEditor).Length == 1 &&
                Mirrors(guestEditor).Length == 1, "selected actors sync through the room with own mirrors hidden");
            AssertRoot(hostEditor, hostGame, "Room guest", 20);
            AssertRoot(guestEditor, guestGame, "Room host", 10);
            AssertRoot(observerEditor, observerGame, "Room guest", 20);

            guest.SetShowOwnPhantom(true);
            WaitFor(() => guest.Snapshot.ShowOwnPhantom && Mirrors(guestEditor).Length == 2 &&
                MirrorPosition(guestEditor, guestGame, "Room guest") == guestGame.SourcePosition, "guest own mirror matches the source position");
            AssertRoot(observerEditor, observerGame, "Room guest", 20);
            guest.SetShowOwnPhantom(false);
            guestGame.SourceX = 35;
            WaitFor(() => Mirrors(guestEditor).Length == 1 && MirrorX(observerEditor, observerGame, "Room guest") == 35,
                "hiding own mirror does not stop publication");

            guest.StopSharing();
            WaitFor(() => !guest.Snapshot.Sharing && Mirrors(observerEditor).Length == 1 && Mirrors(hostEditor).Length == 0,
                "stop sharing releases only the publishing actor");
            Require(guest.Snapshot.InRoom && Mirrors(guestEditor).Single().DisplayName == "Room host",
                "stop sharing keeps the room connection and the friend visible");
            guest.Share(guestActor);
            WaitFor(() => Mirrors(observerEditor).Length == 2 && Mirrors(hostEditor).Length == 1,
                "guest can share the selected actor again");

            var member = host.Snapshot.Members.Single(item => item.Name == "Room guest");
            host.Revoke(member.Id);
            WaitFor(() => !guest.Snapshot.InRoom && host.Snapshot.Members.Length == 1 &&
                host.Snapshot.RoomCode is { } changed && changed != code && Mirrors(observerEditor).Length == 1,
                "revocation rotates the room code and releases only the revoked member");
            Require(observer.Snapshot.InRoom && guestEditor.ActorWorkspaceEntries.SequenceEqual([guestActor]),
                "a revoked guest releases remote actors and keeps its local actor");
            Require(guest.Snapshot.Status == "房间已关闭或权限已撤销", "a revoked member cannot silently auto-rejoin");

            var retainedMirror = Mirrors(observerEditor).Single();
            Guid retainedMember = host.Snapshot.Members.Single().Id;
            var interrupted = CurrentConnection(observer);
            hostGame.SourceX = 12;
            interrupted.Dispose();
            WaitFor(() => observer.Snapshot.InRoom && observer.Snapshot.Status == "正在重新连接房主",
                "losing the room data channel shows reconnection without closing the room");
            WaitFor(() => observer.Snapshot.Status == "镜像正在同步" &&
                MirrorX(observerEditor, observerGame, "Room host") == 12, "observer resumes and receives the latest host frame");
            Require(Mirrors(observerEditor).Single() == retainedMirror && CurrentConnection(observer).Member == retainedMember &&
                host.Snapshot.Members.Single().Id == retainedMember, "automatic resume retains the old actor and membership after a code rotation");

            observer.Leave();
            WaitFor(() => !observer.Snapshot.InRoom && !observer.Snapshot.Busy &&
                host.Snapshot.Members.Length == 0 && Mirrors(observerEditor).Length == 0,
                "leaving removes roster membership and local mirror without waiting for the detach lease");
            host.Leave();
            WaitFor(() => !host.Snapshot.InRoom && !host.Snapshot.Busy, "host can close the room");
            Require(hostEditor.ActorWorkspaceEntries.SequenceEqual([hostActor]), "closing leaves the local actor intact");
        }
        finally
        {
            unconfigured.ShutdownOnFramework();
            guest.ShutdownOnFramework();
            observer.ShutdownOnFramework();
            host.ShutdownOnFramework();
        }

        Console.WriteLine("PASS AAA actor mirror room commands: real ImGui create and join clicks, same-code guests, automatic resume after code rotation, same mirror, revoke and leave");

        AaaStarRoomRuntime Create(TimelineController editor) => new(editor, ObserveAdmissions(admissionLog), signaling, null, id => id == 42);

        void Advance()
        {
            host.Advance(layout, _ => false);
            guest.Advance(guestLayout, _ => false);
            observer.Advance(layout, _ => false);
        }

        void WaitFor(Func<bool> success, string label)
        {
            long until = Environment.TickCount64 + 8000;
            do
            {
                Advance();
                if (success()) return;
                Thread.Sleep(5);
            }
            while (Environment.TickCount64 < until);
            throw new InvalidOperationException($"{label}. Status: {host.Snapshot.Status} / {guest.Snapshot.Status} / {observer.Snapshot.Status}");
        }
    }

    internal static unsafe void VerifyRecorderRoomIndependence()
    {
        using var editor = new TestGame().CreateEditor();
        var window = new PluginWindow(editor, null!) { RelayMirror = new(editor, TestGame.CreateLog()) };
        var console = (DirectorConsolePanel)typeof(PluginWindow).GetField("directorConsolePanel",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var recorder = (DirectorMiniWindow)typeof(PluginWindow).GetField("directorMiniWindow",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(900, 650);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();

            window.ShowMiniWindow();
            Require(console.ToggleMultiplayerWindow(new(670, 24)), "the recorder opens the room window");
            recorder.Visible = false; // ImGui writes this value when the recorder's close button is pressed.
            ImGui.NewFrame();
            window.Draw();
            ImGui.Render();
            Require(!recorder.Visible && console.MultiplayerWindowOpen, "closing the recorder keeps the room window open");
            window.SetInterfaceVisible(false);
            Require(!console.MultiplayerWindowOpen, "the global /AAA off action still hides the room window");
        }
        finally { ImGui.DestroyContext(context); }
        Console.WriteLine("PASS the recorder and room windows close independently");
    }

    internal static void VerifyDefaultRoomCode(string expectedCode)
    {
        using var editor = new TestGame().CreateEditor();
        var room = new AaaMirrorRuntime(editor, TestGame.CreateLog());
        const string otherCode = "K7M4-9Q2D-X5TR";
        Require(room.DefaultRoomCode == (expectedCode == "-" ? null : expectedCode), "the configured room hint matches this build");
        Require(AaaMirrorRuntime.EffectiveRoomCode("  ", room.DefaultRoomCode) == (room.DefaultRoomCode ?? ""),
            "blank input uses the optional QA default");
        Require(AaaMirrorRuntime.IsRoomCode(otherCode) &&
            AaaMirrorRuntime.EffectiveRoomCode(" " + otherCode + " ", room.DefaultRoomCode) == otherCode,
            "an explicit room code takes precedence");
        Require(!AaaMirrorRuntime.IsRoomCode(AaaMirrorRuntime.EffectiveRoomCode("invalid", room.DefaultRoomCode)),
            "invalid explicit input cannot use the default room");
        Console.WriteLine("PASS room-code precedence and build-scoped default");
    }

    internal static void VerifyInvitations()
    {
        const string code = "0123-4567-89AB-CDEF";
        Require(AaaDirectInvitation.TryCreate("[2001:4860::1]:42690", code, out var original) &&
            AaaDirectInvitation.TryParse(original.ToString(), out var parsed) && parsed == original,
            "a full public IPv6 invitation round trips with brackets and the room code");
        Require(AaaDirectInvitation.TryCreate("example.net:42690", code, out var dns) &&
            AaaDirectInvitation.TryParse(dns.ToString(), out _), "a room can invite using a forwarded hostname");
        Require(AaaDirectInvitation.PublicCandidate(["192.168.1.5:42690", "[fe80::2]:42690", "[2001:db8::2]:42690",
            "[2001:4860::1]:42690"]) == "[2001:4860::1]:42690" &&
            AaaDirectInvitation.PublicCandidate(["192.168.1.5:42690", "100.85.3.8:42690", "127.0.0.1:42690"]) == null,
            "private and documentation addresses are not copied as default internet invitations");
        foreach (string invalid in new[] { code, $"AAA1 x:0 {code}", $"AAA1 user@x:9 {code}",
            $"AAA1 https://x:9 {code}", "AAA1 x:9 bad", $"AAA1 x:9 {code} trailing" })
            Require(!AaaDirectInvitation.TryParse(invalid, out _), "reject malformed direct invitation");
        string[] privateOnly = ["127.0.0.1:42690", "100.85.3.8:42690", "[fe80::2]:42690", "192.168.1.5:42690"];
        Require(AaaDirectInvitation.PublicCandidate(privateOnly) == null &&
            AaaDirectInvitation.LanCandidate(privateOnly) is { } lan &&
            AaaDirectInvitation.TryCreate(lan, code, out var lanInvite) &&
            AaaDirectInvitation.TryParse(lanInvite.ToString(), out var parsedLan) && parsedLan.Code == code,
            "private-only host can copy a distinct LAN invitation carrying the same room code");
        Console.WriteLine("PASS one-piece invitation codec: IPv6, DNS, private candidates, invalid inputs");
    }

    internal static void VerifyDirect()
    {
        const string layout = "direct-room-layout.lvb";
        var hostGame = new TestGame { ModelsReady = true, SourceX = 10 };
        var guestGame = new TestGame { ModelsReady = true, SourceX = 20 };
        var observerGame = new TestGame { ModelsReady = true };
        using var hostEditor = hostGame.CreateEditor();
        using var guestEditor = guestGame.CreateEditor();
        using var observerEditor = observerGame.CreateEditor();
        using var lanStunObserver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string stun = $"stun:127.0.0.1:{((IPEndPoint)lanStunObserver.Client.LocalEndPoint!).Port}";
        var hostActor = AddActor(hostEditor, "Direct host");
        var guestActor = AddActor(guestEditor, "Direct guest");
        var admissionLog = new ConcurrentQueue<PeerAdmission>();
        var log = ObserveAdmissions(admissionLog);
        var host = new AaaStarRoomRuntime(hostEditor, log, null, stun, id => id == 42);
        var guest = new AaaStarRoomRuntime(guestEditor, log, null, stun, id => id == 42);
        var observer = new AaaStarRoomRuntime(observerEditor, log, null, stun, id => id == 42);
        try
        {
            Require(!host.Snapshot.Available && !guest.Snapshot.Available, "fixture has no matchmaking service");
            using (var occupied = new TcpListener(IPAddress.IPv6Any, 0))
            {
                occupied.Server.DualMode = true;
                occupied.Server.ExclusiveAddressUse = true;
                occupied.Start();
                host.CreateDirect(((IPEndPoint)occupied.LocalEndpoint).Port, hostActor);
                WaitFor(() => !host.Snapshot.Busy && host.Snapshot.Status.Contains("端口已被占用"), "port collision is visible");
                Require(!host.Snapshot.InRoom, "failed listener leaves no active host room");
            }

            int port = ReserveDirectPort();
            ClickRoomPanel(hostEditor, host, hostActor, null, directPort: port);
            WaitFor(() => host.Snapshot is { Hosting: true, RoomCode: not null } && host.Snapshot.DirectPort == port,
                "advanced ImGui creates the host room with no WSS");
            string code = host.Snapshot.RoomCode!;
            ClickRoomPanel(hostEditor, host, hostActor, code, verifyRoomCode: true);
            foreach (var invalid in new[] { "127.0.0.1", "user@localhost:80", "example.invalid:12/path", "::1:90",
                "127.0.0.1:0", "127.0.0.1:65536", "127.0.0.1:80?x=1" })
                Require(!DirectSignal.TryParseAddress(invalid, out _), $"reject invalid address {invalid}");
            Require(DirectSignal.TryParseAddress($"localhost:{port}", out _), "DNS names are accepted");
            guest.JoinDirect("localhost", code, guestActor);
            Advance();
            Require(guest.Snapshot.Status.Contains("地址格式无效"), "invalid address is visible");

            string address = $"127.0.0.1:{port}";
            string wrongCode = code == "0000-0000-0000-0000" ? "1111-1111-1111-1111" : "0000-0000-0000-0000";
            string closedAddress = $"127.0.0.1:{ReserveDirectPort()}";
            guest.JoinDirect(closedAddress, code, guestActor);
            WaitFor(() => !guest.Snapshot.Busy && guest.Snapshot.Status.StartsWith("房主 TCP 地址不可达"),
                "unreachable TCP is distinct from a code error");
            guest.JoinDirect(address, wrongCode, guestActor);
            WaitFor(() => !guest.Snapshot.Busy && guest.Snapshot.Status.StartsWith("房主 TCP 已连通，未收到有效房间响应"),
                "wrong code is rejected after TCP connects");
            Require(!guest.Snapshot.InRoom && host.Snapshot.Members.Length == 0 && admissionLog.IsEmpty,
                "wrong code cannot claim membership or produce successful path evidence");

            ClickRoomPanel(guestEditor, guest, guestActor, code, directAddress: address);
            observer.JoinDirect($"[::1]:{port}", code, null);
            WaitFor(() => host.Snapshot.Members.Length == 2 && MirrorX(guestEditor, guestGame, "Direct host") == 10 &&
                MirrorX(hostEditor, hostGame, "Direct guest") == 20 &&
                MirrorX(observerEditor, observerGame, "Direct guest") == 20, "IPv4 and IPv6 guests receive actor root via the same direct room");
            Require(Mirrors(guestEditor).Length == 1, "guest retains the default local own-mirror hiding");
            WaitFor(() => HasAdmission(admissionLog, RoomSignalingRoute.DirectTcp),
                "direct host and guest report their negotiated path after membership");

            var retainedMirror = Mirrors(observerEditor).Single(item => item.DisplayName == "Direct host");
            var retainedMember = CurrentConnection(observer).Member;
            host.Revoke(host.Snapshot.Members.Single(item => item.Name == "Direct guest").Id);
            WaitFor(() => !guest.Snapshot.InRoom && host.Snapshot.RoomCode is { } updated && updated != code &&
                host.Snapshot.Members.Length == 1, "revocation rotates the join code");
            CurrentConnection(observer).Dispose();
            hostGame.SourceX = 15;
            WaitFor(() => MirrorX(observerEditor, observerGame, "Direct host") == 15 &&
                CurrentConnection(observer).Member == retainedMember, "direct resume after code rotation restores latest state");
            Require(Mirrors(observerEditor).Single() == retainedMirror, "direct resume reuses the existing virtual actor");
            WaitFor(() => HasAdmission(admissionLog, RoomSignalingRoute.DirectTcp, resumed: true),
                "resumed direct membership reports the new negotiated path on both sides");

            host.Leave();
            WaitFor(() => !host.Snapshot.InRoom && !host.Snapshot.Busy, "direct host closes");
            using var connection = new TcpClient();
            try
            {
                connection.Connect(IPAddress.Loopback, port);
                throw new InvalidOperationException("Host kept accepting connections after closing.");
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { }

            int reversePort = ReserveDirectPort();
            ClickRoomPanel(guestEditor, guest, guestActor, null, directPort: reversePort);
            WaitFor(() => guest.Snapshot is { Hosting: true, RoomCode: not null }, "former guest hosts through the same main button");
            ClickRoomPanel(hostEditor, host, hostActor, guest.Snapshot.RoomCode, directAddress: $"127.0.0.1:{reversePort}");
            WaitFor(() => host.Snapshot.InRoom && MirrorX(hostEditor, hostGame, "Direct guest") == 20,
                "former host joins through the same main button and receives the actor");
            Require(lanStunObserver.Available == 0, "private IPv4/IPv6 direct room and resume do not contact configured STUN");
        }
        finally
        {
            observer.ShutdownOnFramework();
            guest.ShutdownOnFramework();
            host.ShutdownOnFramework();
        }
        Console.WriteLine("PASS AAA offline direct room: main ImGui create and join, no WSS, loopback IPv4/IPv6, actor root, swapped host and guest, code rejection and rotation, resume, sanitized ICE evidence, listener teardown");

        void Advance()
        {
            host.Advance(layout, _ => false);
            guest.Advance(layout, _ => false);
            observer.Advance(layout, _ => false);
        }

        void WaitFor(Func<bool> predicate, string label)
        {
            long until = Environment.TickCount64 + 9500;
            do
            {
                Advance();
                if (predicate()) return;
                Thread.Sleep(5);
            } while (Environment.TickCount64 < until);
            throw new InvalidOperationException($"{label}. Status: {host.Snapshot.Status} / {guest.Snapshot.Status} / {observer.Snapshot.Status}");
        }
    }

    internal static async Task VerifyOptionalStun()
    {
        string[] localAddresses = ["127.0.0.1", "::1", "::ffff:192.168.2.4", "172.19.0.2", "10.0.0.1", "100.64.0.1", "fc00::1", "fe80::1"];
        Require(localAddresses.All(address => !DirectSignal.IsPublicAddress(IPAddress.Parse(address))) &&
            DirectSignal.IsPublicAddress(IPAddress.Parse("8.8.8.8")) &&
            DirectSignal.IsPublicAddress(IPAddress.Parse("2001:4860:4860::8888")),
            "only globally routed direct peers enable optional candidate collection");
        using var noReplyStun = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string endpoint = $"stun:127.0.0.1:{((IPEndPoint)noReplyStun.Client.LocalEndPoint!).Port}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        using var guest = new PeerLink(endpoint);
        using var host = new PeerLink(endpoint, host: true);
        long started = Environment.TickCount64;
        var offer = await guest.OfferAsync(deadline.Token, optionalStun: true);
        var answer = await host.AnswerAsync(offer, deadline.Token, optionalStun: true);
        Require(offer.Contains("typ host", StringComparison.Ordinal) && answer.Contains("typ host", StringComparison.Ordinal) &&
            noReplyStun.Available > 0 && Environment.TickCount64 - started < 6500,
            "native ICE waited for bounded STUN and preserved host candidates when the server did not answer");
        guest.AcceptAnswer(answer);
        await Task.WhenAll(guest.WaitUntilOpenAsync(deadline.Token), host.WaitUntilOpenAsync(deadline.Token));
        Require(guest.Send(new("hello")) && (await host.Incoming.ReadAsync(deadline.Token)).Type == "hello",
            "the existing DTLS data channel carries packets after a STUN timeout");
        Console.WriteLine("PASS direct ICE: public/private address decision, UDP STUN requests without a reply, bounded candidate fallback and DTLS packet");
    }

    private static Dalamud.Plugin.Services.IPluginLog ObserveAdmissions(ConcurrentQueue<PeerAdmission> observations) =>
        TestGame.CreateLog((template, values) =>
        {
            if (template.StartsWith("AAA mirror peer admitted.", StringComparison.Ordinal) &&
                values is [bool hosting, RoomSignalingRoute route, bool resumed, string ice])
                observations.Enqueue(new(route, hosting, resumed, ice));
        });

    private static bool HasAdmission(IEnumerable<PeerAdmission> observations, RoomSignalingRoute route, bool resumed = false)
    {
        var matching = observations.Where(item => item.Signaling == route && item.Resumed == resumed && item.IcePath == "host/host");
        return matching.Any(item => item.Hosting) && matching.Any(item => !item.Hosting);
    }

    internal static void VerifyLocalPreview()
    {
        var game = new TestGame { SourcePosition = new(-8.244f, 7.88f, 17.659f), SourceYaw = -2.26f,
            SourceAppearanceReady = false, SourceStateReady = false };
        using var editor = game.CreateEditor();
        var actor = AddActor(editor, "Local source");
        var runtime = new AaaStarRoomRuntime(editor, TestGame.CreateLog(), null, null, id => id == 42);
        bool ready = false;
        try
        {
            ClickRoomPanel(editor, runtime, actor, null, localPreview: true);
            WaitFor(() => runtime.Snapshot.LocalPreview && runtime.Snapshot.Status == "等待当前场景加载或识别");
            Require(!runtime.Snapshot.InRoom && runtime.Snapshot.RoomCode == null && runtime.Snapshot.DirectPort == null &&
                game.Spawns == 0, "local preview has no network listener and waits through loading");
            ready = true;
            WaitFor(() => runtime.Snapshot.Status == "等待读取分享演员的外观");
            game.SourceAppearanceReady = true;
            WaitFor(() => runtime.Snapshot.Status == "等待读取分享演员的根位移");
            game.SourceStateReady = true;
            WaitFor(() => runtime.Snapshot.Status == "等待镜像演员模型就绪");
            game.ModelsReady = true;
            WaitFor(() => runtime.Snapshot.Status == "本地镜像已显示" && MirrorPosition(editor, game, "Local source") == game.SourcePosition);
            var mirror = Mirrors(editor).Single();
            Require(game.AppliedActions[mirror.Binding.GameObjectId] == 42 &&
                game.AppliedModel[mirror.Binding.GameObjectId] == 17, "local preview applies appearance and actions");
            Require(game.Rotations[mirror.Binding.GameObjectId] == game.SourceYaw, "local mirror matches source yaw");
            game.SourcePosition = new(-8.1f, 8.6f, 17.91f);
            game.SourceYaw = -.81f;
            WaitFor(() => MirrorPosition(editor, game, "Local source") == game.SourcePosition &&
                game.Rotations[mirror.Binding.GameObjectId] == game.SourceYaw);
            runtime.Leave();
            WaitFor(() => !runtime.Snapshot.LocalPreview && !runtime.Snapshot.Busy && Mirrors(editor).Length == 0);
            Require(editor.ActorWorkspaceEntries.SequenceEqual([actor]) && game.Deletions.SequenceEqual([mirror.Binding.GameObjectId]),
                "stopping local preview removes only its virtual actor");
        }
        finally { runtime.ShutdownOnFramework(); }

        Console.WriteLine("PASS local mirror UI: no WSS, no native RTC, no listener, sample diagnostics, exact source position, clean stop");

        void WaitFor(Func<bool> predicate)
        {
            long end = Environment.TickCount64 + 6000;
            do
            {
                runtime.Advance(null, _ => false, sceneReady: ready);
                if (predicate()) return;
                Thread.Sleep(5);
            } while (Environment.TickCount64 < end);
            throw new InvalidOperationException($"Local preview fixture did not reach expected state: {runtime.Snapshot.Status}");
        }
    }

    internal static void VerifySoloHost()
    {
        var game = new TestGame
        {
            SourceX = 10,
            SourceAppearanceReady = false,
            SourceStateReady = false,
            SourceAnimationReady = false,
            MirrorSpawnReady = false
        };
        using var editor = game.CreateEditor();
        var source = AddActor(editor, "Private fixture source");
        var traces = new List<object?[]>();
        var log = TestGame.CreateLog((template, values) =>
        {
            if (template.StartsWith("AAA mirror actor Host=", StringComparison.Ordinal)) traces.Add(values);
        });
        var runtime = new AaaStarRoomRuntime(editor, log, null, null, id => id == 42);
        var loadedWithoutLvb = VerifyActiveLayoutFallback();
        var layout = new MirrorLayoutSample(null, MirrorLayoutReadiness.MissingResource);
        try
        {
            ClickRoomPanel(editor, runtime, null, null, directPort: ReserveDirectPort());
            WaitFor(() => runtime.Snapshot.Hosting && runtime.Snapshot.Status.Contains("尚未分享演员"), "room with no selected actor");
            runtime.Share(new TimelineActorEntity("Stale actor"));
            WaitFor(() => runtime.Snapshot.Status.Contains("不在工作区") && !runtime.Snapshot.Sharing,
                "invalid source does not become a publication");
            runtime.Share(source);
            ClickRoomPanel(editor, runtime, source, null, toggleOwn: true);
            WaitFor(() => runtime.Snapshot is { Hosting: true, ShowOwnPhantom: true, Sharing: true } &&
                runtime.Snapshot.Status.Contains("布局资源不可用"), "checkbox and unavailable real layout");
            Require(runtime.Snapshot.Members.Length == 0 && game.Spawns == 0, "no guest, no synthetic layout in a real room");

            layout = loadedWithoutLvb;
            WaitFor(() => runtime.Snapshot.Status == "等待读取分享演员的外观", "appearance read failure");
            game.SourceAppearanceReady = true;
            WaitFor(() => runtime.Snapshot.Status == "等待读取分享演员的根位移", "root read failure");
            game.SourceStateReady = true;
            WaitFor(() => runtime.Snapshot.Status == "等待读取分享演员的动画", "animation read failure");
            game.SourceAnimationReady = true;
            WaitFor(() => runtime.Snapshot.Status == "正在生成自身镜像演员" &&
                traces.Any(trace => trace[9] is true && trace[13] is long version && version > 0 &&
                    trace[16] is 1 && trace[17] is 1), "accepted host receipt and visible own state without any guest");
            Require(traces.All(trace => !trace.Contains(source.DisplayName) && !trace.Contains(layout.Identity) &&
                !trace.Contains(runtime.Snapshot.RoomCode)), "phase trace omits actor, layout identity and room code");
            game.MirrorSpawnReady = true;
            WaitFor(() => runtime.Snapshot.Status == "等待镜像演员模型就绪" && Mirrors(editor).Length == 1,
                "separate actor attached before model readiness");
            game.ModelsReady = true;
            WaitFor(() => runtime.Snapshot.Status == "自身镜像已显示" && MirrorPosition(editor, game, source.DisplayName) == game.SourcePosition,
                "solo host applies frame to its distinct local mirror");
            var clone = Mirrors(editor).Single();
            Require(clone.Binding.GameObjectId != source.Binding.GameObjectId && game.AppliedActions[clone.Binding.GameObjectId] == 42 &&
                game.AppliedModel[clone.Binding.GameObjectId] == 17 && editor.SelectedActorWorkspaceEntry == source,
                "mirrored appearance/action and source selection preserved");

            ClickRoomPanel(editor, runtime, source, null, toggleOwn: true);
            WaitFor(() => !runtime.Snapshot.ShowOwnPhantom && runtime.Snapshot.Sharing &&
                runtime.Snapshot.Status.Contains("自身镜像已隐藏") && Mirrors(editor).Length == 0, "hide only the local output");
            game.SourceX = 15;
            ClickRoomPanel(editor, runtime, source, null, toggleOwn: true);
            WaitFor(() => Mirrors(editor).Length == 1 && MirrorPosition(editor, game, source.DisplayName) == game.SourcePosition,
                "show restores the latest source state without duplicates");
            Require(game.Deletions.SequenceEqual([clone.Binding.GameObjectId]) && runtime.Snapshot.Members.Length == 0,
                "only first local clone removed and no guest required");
            editor.RemoveSelectedActorWorkspaceEntry();
            WaitFor(() => !runtime.Snapshot.Sharing && runtime.Snapshot.Status.Contains("已移出工作区") &&
                Mirrors(editor).Length == 0, "removed source withdraws its own state and virtual actor");
        }
        finally { runtime.ShutdownOnFramework(); }

        Console.WriteLine("PASS solo direct host: real ImGui Create and Show Own, zero guests, publication receipt, fault stages, hide/show and withdrawal");

        void WaitFor(Func<bool> predicate, string stage)
        {
            long end = Environment.TickCount64 + 6000;
            do
            {
                runtime.AdvanceWithLayout(layout, _ => false, sceneReady: true);
                if (predicate()) return;
                Thread.Sleep(5);
            } while (Environment.TickCount64 < end);
            throw new InvalidOperationException($"Solo host did not reach {stage}: {runtime.Snapshot.Status}");
        }
    }

    internal static unsafe MirrorLayoutSample VerifyActiveLayoutFallback()
    {
        var reader = new MirrorLoadedLayout();
        FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutWorld world = default;
        FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutManager active = default;
        var tree = &world.LoadedLayouts.WithOps.Tree;
        // Library-owned native map shape, with an explicit local sentinel and no game process.
        var head = NewLayoutMapNode(tree->Head);
        var member = NewLayoutMapNode(tree->Head);
        tree->Head = &head;
        tree->LongCount = 1;
        head._Left = head._Parent = head._Right = &member;
        head._Isnil = true;
        member._Left = member._Parent = member._Right = &head;
        member._Myval.Item1 = 0xAB12CD3400000101;
        member._Myval.Item2 = &active;
        world.ActiveLayout = &active;
        active.InitState = 7;
        active.Type = 2;
        active.TerritoryTypeId = 0x101;
        var loaded = reader.ReadActive(&world);
        Require(active.LvbResourceHandle == null && loaded is { Identity: not null, Readiness: MirrorLayoutReadiness.ReadyFromLayoutTable },
            "loaded layout key identifies an active layout with no LVB handle");
        var nextReader = new MirrorLoadedLayout();
        Require(nextReader.ReadActive(&world) == loaded, "layout identity independent of runtime reader");
        FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ResourceHandle handle = default;
        var file = "bg/a.lvb"u8;
        ulong fileKey = ((ulong)LoadedMapLayers.PathCrc32(file) << 32) | active.TerritoryTypeId;
        member._Myval.Item1 = fileKey;
        var fromTable = reader.ReadActive(&world);
        handle.FileName.Length = (ulong)file.Length;
        handle.FileName.Capacity = 15;
        file.CopyTo(new Span<byte>(&handle.FileName, file.Length));
        world.LoadedLayouts.WithOps.Tree.LongCount = 0;
        active.LvbResourceHandle = &handle;
        Require(reader.ReadActive(&world) is { Readiness: MirrorLayoutReadiness.Ready } fromHandle &&
            fromHandle.Identity == fromTable.Identity, "the same LVB has the same wire identity through the table and handle");
        active.LvbResourceHandle = null;
        world.LoadedLayouts.WithOps.Tree.LongCount = 1;
        member._Myval.Item1 = 0xAB12CD3400000101;
        active.LayerFilterKey = 12;
        Require(reader.ReadActive(&world).Identity != loaded.Identity, "stage filter is part of identity");
        active.LayerFilterKey = 0;
        member._Myval.Item1 = 0xAB12CD3500000101;
        Require(reader.ReadActive(&world).Identity != loaded.Identity, "actual LVB CRC distinguishes layouts in the same territory");
        member._Myval.Item1 = 0xAB12CD3400000102;
        Require(reader.ReadActive(&world).Readiness == MirrorLayoutReadiness.MissingResource, "mismatched loaded table row is rejected");
        member._Myval.Item1 = 0xAB12CD3400000101;
        world.PrefetchLayout = &active;
        Require(reader.ReadActive(&world).Readiness == MirrorLayoutReadiness.Prefetch, "prefetch never identifies current scene");
        world.PrefetchLayout = null;
        active.InitState = 6;
        Require(reader.ReadActive(&world) is { Identity: null, Readiness: MirrorLayoutReadiness.Initializing, InitState: 6 },
            "initializing layout never identifies current scene");
        return loaded;

        static T NewLayoutMapNode<T>(T* _) where T : unmanaged => default;
    }

    private static int ReserveDirectPort()
    {
        using var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static TimelineActorEntity AddActor(TimelineController editor, string name) =>
        editor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = name });

    private static StarGuest CurrentConnection(AaaStarRoomRuntime runtime)
    {
        var session = PrivateField(runtime, "session");
        var publisher = PrivateField(session, "publisher");
        return (StarGuest)PrivateField(publisher, "activeGuest");

        static object PrivateField(object owner, string field) =>
            owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner) ??
            throw new InvalidOperationException($"Fixture connection was not available at {field}.");
    }

    private static unsafe void ClickRoomPanel(TimelineController editor, AaaStarRoomRuntime runtime,
        TimelineActorEntity? actor, string? code, int? directPort = null, string? directAddress = null,
        bool localPreview = false, bool toggleOwn = false, bool verifyRoomCode = false)
    {
        var state = new DirectorConsoleState();
        var panel = new DirectorPropertiesPanel(editor, new PluginWindow(editor, null!) { ActorMirror = runtime }, state);
        bool direct = directPort.HasValue || directAddress != null || localPreview || toggleOwn || verifyRoomCode;
        if (directPort.HasValue)
            typeof(DirectorPropertiesPanel).GetField("mirrorDirectPort", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(panel, directPort.Value);
        var draw = typeof(DirectorPropertiesPanel).GetMethod("DrawActorMirror", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var drawDirect = typeof(DirectorPropertiesPanel).GetMethod("DrawLegacyActorMirror", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var context = ImGui.CreateContext();
        var runtimeView = typeof(AaaStarRoomRuntime).GetField("view", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var realView = runtime.Snapshot;
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(900, 650);
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            if (verifyRoomCode)
            {
                runtimeView.SetValue(runtime, realView with { DirectAddresses = [] });
                io.SetClipboardTextFn = null;
                io.GetClipboardTextFn = null;
            }
            Vector2 origin = default;
            float bottom = 0;
            float spacing = 0;
            float height = 0;
            Frame();
            Frame();

            if (verifyRoomCode)
            {
                Click(1);
                var copied = typeof(DirectorPropertiesPanel).GetField("mirrorClipboardFallback",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel);
                Require(copied as string == code, "the room code button stays active without any address and exposes selectable text");
            }
            else if (toggleOwn) ClickAt(origin.Y + spacing * 3 + height * .5f - 2 * ImGui.GetStyle().FramePadding.Y);
            else if (localPreview) Click(0);
            else if (direct && code == null) Click(1);
            else if (direct)
            {
                Require(AaaDirectInvitation.TryCreate(directAddress!, code!, out var invite), "create the direct invite");
                Click(2);
                Frame(text: invite.ToString());
                Click(3);
            }
            else if (code == null) ClickFromBottom(2);
            else
            {
                ClickFromBottom(1);
                Frame(text: code);
                ClickFromBottom(0);
            }
            return;

            void Click(int row)
            {
                ClickAt(origin.Y + spacing * row + height * .5f);
            }

            void ClickFromBottom(int rowsFromLast)
            {
                ClickAt(bottom - spacing * (1 + rowsFromLast) + height * .5f);
            }

            void ClickAt(float y)
            {
                var position = new Vector2(origin.X + 10, y);
                Frame(position);
                Frame(position, true);
                Frame(position, false);
            }

            void Frame(Vector2 mouse = default, bool? held = null, string? text = null)
            {
                io.AddMousePosEvent(mouse.X, mouse.Y);
                if (held.HasValue) io.AddMouseButtonEvent(0, held.Value);
                if (text != null)
                    foreach (char character in text) io.AddInputCharacter(character);
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(32, 32), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new(650, 500), ImGuiCond.Always);
                ImGui.Begin($"Actor mirror fixture##{actor?.DisplayName}-{code == null}-{direct}", ImGuiWindowFlags.NoTitleBar);
                var header = UiText.T("角色镜像", "Actor Mirror", "キャラクターミラー");
                UiLayout.Current.Folds[ImGui.GetID(header).ToString("X8")] = true;
                if (!direct)
                {
                    ImGui.PushID("actor_mirror");
                    var advanced = UiText.T("高级网络诊断", "Advanced Network Diagnostics");
                    UiLayout.Current.Folds[ImGui.GetID(advanced).ToString("X8")] = true;
                    ImGui.PopID();
                }
                ImGui.SetNextItemOpen(true, ImGuiCond.Always);
                origin = ImGui.GetCursorScreenPos();
                spacing = ImGui.GetFrameHeightWithSpacing();
                height = ImGui.GetFrameHeight();
                if (localPreview)
                    typeof(DirectorPropertiesPanel).GetMethod("DrawLocalMirrorControls",
                        BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [runtime, runtime.Snapshot, actor, false]);
                else if (direct && !toggleOwn)
                    drawDirect.Invoke(panel, [actor]);
                else
                    draw.Invoke(panel, [actor]);
                bottom = ImGui.GetCursorScreenPos().Y;
                ImGui.End();
                ImGui.Render();
            }
        }
        finally
        {
            if (verifyRoomCode) runtimeView.SetValue(runtime, realView);
            ImGui.DestroyContext(context);
        }
    }

    private static TimelineActorEntity[] Mirrors(TimelineController editor) =>
        editor.ActorWorkspaceEntries.Where(editor.IsMirrorActorPinned).ToArray();

    private static float? MirrorX(TimelineController editor, TestGame game, string name) =>
        MirrorPosition(editor, game, name)?.X;

    private static Vector3? MirrorPosition(TimelineController editor, TestGame game, string name)
    {
        var actor = Mirrors(editor).SingleOrDefault(item => item.DisplayName == name);
        return actor != null && game.Roots.TryGetValue(actor.Binding.GameObjectId, out var root) ? root : null;
    }

    private static void AssertRoot(TimelineController editor, TestGame game, string name, float expected) =>
        Require(MirrorX(editor, game, name) == expected, "named mirror has the correct root position");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
