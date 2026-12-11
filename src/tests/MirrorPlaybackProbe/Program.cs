using System.Net;
using System.Numerics;
using System.Reflection;
using AaaP2p;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using Brio.Game.Types;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using TimelineRecorder.Game;
using TimelineRecorder.Mirror.Aaa;
using TimelineRecorder.Mirror.V3;
using TimelineRecorder.Recording;
using TimelineRecorder.Timeline;

if (args is ["--room-camera-track", var cameraEndpoint])
{
    RoomCameraTrackProbe.Run(new Uri(cameraEndpoint));
    return;
}

if (args is ["--typed-animation-track-delta"])
{
    TypedAnimationTrackDeltaProbe.Verify();
    return;
}

if (args is ["--director-playback", var directorPlaybackEndpoint])
{
    RoomDirectorPlaybackProbe.Run(new Uri(directorPlaybackEndpoint));
    return;
}

if (args is ["--director-audio", var directorAudioEndpoint])
{
    RoomDirectorPlaybackProbe.RunWithAudio(new Uri(directorAudioEndpoint));
    return;
}

if (args is ["--director-actors", var directorActorsEndpoint])
{
    RoomDirectorPlaybackProbe.RunWithActors(new Uri(directorActorsEndpoint));
    return;
}

if (args is ["--director-transport", var directorEndpoint])
{
    await RoomDirectorTransportProbe.RunAsync(new Uri(directorEndpoint));
    return;
}

if (args is ["--network-diagnostics", var diagnosticsEndpoint])
{
    NetworkDiagnosticsProbe.Run(new Uri(diagnosticsEndpoint));
    return;
}

if (args is ["--network-diagnostics", var traceEndpoint, var traceDirectory])
{
    NetworkDiagnosticsProbe.Run(new Uri(traceEndpoint), traceDirectory);
    return;
}

if (args is ["--motion-boundaries"])
{
    MotionBoundaryProbe.VerifySamples();
    return;
}
if (args is ["--room-motion-boundaries", var boundaryRelay, var boundaryTrace])
{
    MotionBoundaryProbe.VerifyRoom(new Uri(boundaryRelay), boundaryTrace);
    return;
}

if (args is ["--native-render-gap-live", var renderGapRelay])
{
    NativeActionsProbe.VerifyRenderGapLoopback(new Uri(renderGapRelay));
    return;
}

if (args is ["--native-render-gap"])
{
    NativeActionsProbe.VerifyRenderGaps();
    return;
}

if (args is ["--native-coalescing", var blockedRelay])
{
    NativeActionsProbe.VerifyCoalescing(new Uri(blockedRelay));
    return;
}

if (args is ["--native-actions", var nativeEndpoint])
{
    NativeActionsProbe.Run(new Uri(nativeEndpoint));
    return;
}

if (args is ["--network-pose-interpolation"])
{
    PoseInterpolationProbe.Verify();
    return;
}

if (args is ["--relay-failure-test"])
{
    using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var endpoint = new Uri($"ws://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}");
    listener.Stop();
    using var ws = new System.Net.WebSockets.ClientWebSocket();
    try
    {
        await RelayConnection.ConnectWebSocketAsync(ws, endpoint, CancellationToken.None);
        throw new InvalidOperationException("Closed endpoint unexpectedly accepted a connection");
    }
    catch (MirrorRelayFailure error) when (error.Kind == MirrorRelayFailureKind.Unreachable)
    {
        Console.WriteLine("PASS a closed TCP endpoint is reported as unreachable rather than invalid room code");
    }
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    using var canceledWs = new System.Net.WebSockets.ClientWebSocket();
    try
    {
        await RelayConnection.ConnectWebSocketAsync(canceledWs, endpoint, canceled.Token);
        throw new InvalidOperationException("Caller cancellation was lost");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("PASS user cancellation remains distinct from relay timeout");
    }
    var tls = new System.Net.WebSockets.WebSocketException("Fixture TLS",
        new System.Security.Authentication.AuthenticationException("Fixture certificate"));
    var proxy = new System.Net.WebSockets.WebSocketException("Fixture proxy",
        new HttpRequestException(HttpRequestError.ProxyTunnelError, "Fixture proxy"));
    if (RelayConnection.ClassifyHandshake(tls) != MirrorRelayFailureKind.Tls ||
        RelayConnection.ClassifyHandshake(proxy) != MirrorRelayFailureKind.Proxy)
        throw new InvalidOperationException("Expected distinct TLS and proxy failures");
    Console.WriteLine("PASS TLS and proxy errors have distinct classifications");
    return;
}

if (args is ["--network-public"])
{
    using var endpoint = typeof(TimelineRecorder.Mirror.AaaMirrorRuntime).Assembly.GetManifestResourceStream("AAA.MirrorRelayEndpoint")
        ?? throw new InvalidOperationException("Missing built-in production endpoint");
    using var reader = new StreamReader(endpoint);
    Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", reader.ReadToEnd().Trim());
    NetworkRuntimeProbe.Run(interruptLink: false);
    return;
}

if (args is ["--network-embedded-tls-reject", var expectedQaRelay])
{
    EmbeddedRelayProbe.VerifyTlsRejection(new Uri(expectedQaRelay));
    return;
}

if (args is ["--network-room" or "--network-room-root-acks" or "--network-room-output-owner", var networkEndpoint])
{
    Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", networkEndpoint);
    NetworkRuntimeProbe.Run(expectRootEditAcks: args[0] != "--network-room",
        checkOutputOwner: args[0] == "--network-room-output-owner");
    return;
}

if (args is ["--network-cue-reconnect", var cueEndpoint])
{
    await CueReconnectProbe.RunAsync(new Uri(cueEndpoint));
    return;
}

if (args is ["--room-factions", var factionEndpoint])
{
    await RoomFactionProbe.RunAsync(new Uri(factionEndpoint));
    return;
}

if (args is ["--duty-actor-capacity", var capacityEndpoint])
{
    await DutyActorCapacityProbe.RunAsync(new Uri(capacityEndpoint));
    return;
}

if (args is ["--room-scene-retention", var retentionEndpoint])
{
    RoomSceneRetentionProbe.Run(new Uri(retentionEndpoint));
    return;
}

if (args is ["--room-construction-archive", var archiveEndpoint, var archiveDirectory])
{
    RoomSceneRetentionProbe.Run(new Uri(archiveEndpoint), Path.GetFullPath(archiveDirectory));
    return;
}

if (args is ["--room-sky-legacy", var legacySkyEndpoint])
{
    await RoomSkyAssemblyProbe.CheckWire(new Uri(legacySkyEndpoint), legacy: true);
    return;
}

if (args is ["--room-sky-assemblies", var skyEndpoint, var skyFixture, var skyDirectory])
{
    RoomSkyAssemblyProbe.Run(new Uri(skyEndpoint), Path.GetFullPath(skyFixture), Path.GetFullPath(skyDirectory));
    return;
}

if (args is ["--room-builder-disconnect" or "--room-builder-child", var builderFixture, var builderDirectory, var builderRelay])
{
    RoomConstructionDisconnectProbe.Run(Path.GetFullPath(builderFixture), Path.GetFullPath(builderDirectory),
        args[0] == "--room-builder-child", loopbackRelay: new Uri(builderRelay));
    return;
}

if (args is ["--room-builder-disconnect" or "--room-builder-child", var disconnectFixture, var disconnectDirectory])
{
    RoomConstructionDisconnectProbe.Run(Path.GetFullPath(disconnectFixture), Path.GetFullPath(disconnectDirectory), args[0] == "--room-builder-child");
    return;
}

if (args is ["--room-builder-cross-sdk", var peerFixture, var peerDirectory, var guestProbe])
{
    RoomConstructionDisconnectProbe.Run(Path.GetFullPath(peerFixture), Path.GetFullPath(peerDirectory), child: false,
        guestProbe: Path.GetFullPath(guestProbe));
    return;
}

if (args is ["--room-actor-drag", var dragRelay])
{
    RoomActorDragProbe.Run(dragRelay == "public" ? null : new Uri(dragRelay));
    return;
}

if (args is ["--room-default-duty" or "--room-current-area", var defaultDutyRelay])
{
    RoomNativeTargetProbe.RunDefaultDuty(new Uri(defaultDutyRelay), currentAreaOnly: args[0] == "--room-current-area");
    return;
}

if (args is ["--room-window-independence"])
{
    RoomUiProbe.VerifyRecorderRoomIndependence();
    return;
}

if (args is ["--qa-room-code", var expectedDefaultCode])
{
    RoomUiProbe.VerifyDefaultRoomCode(expectedDefaultCode);
    return;
}

if (args is ["--room-native-targets" or "--room-duty-scene" or "--room-environment-gaze", var targetRelay])
{
    RoomNativeTargetProbe.Run(targetRelay == "public" ? null : new Uri(targetRelay), dutyOnly: args[0] == "--room-duty-scene",
        environmentAndGazeOnly: args[0] == "--room-environment-gaze");
    return;
}

if (args is ["--room-native-receiver-routing", var receiverRelay])
{
    RoomNativeTargetProbe.Run(receiverRelay == "public" ? null : new Uri(receiverRelay), verifyNativeRouting: true);
    return;
}

if (args is ["--room-native-carrier-unavailable", var carrierRelay])
{
    RoomNativeTargetProbe.Run(carrierRelay == "public" ? null : new Uri(carrierRelay), requireNativeCarrier: true);
    return;
}

if (args is ["--recording-scope"])
{
    RecordingScopeProbe.Run();
    return;
}

if (args is ["--carpet-collision-sdk"])
{
    CarpetCollisionProbe.Run();
    return;
}

if (args is ["--room-native-sdk"])
{
    RoomNativeIdentityProbe.Run();
    return;
}

if (args is ["--room-native-mounts-sdk", var sdkMountSqpack])
{
    RoomNativeIdentityProbe.Run(sdkMountSqpack);
    return;
}

if (args is ["--room-native-lifecycle-loopback", var lifecycleRelay])
{
    RoomNativeIdentityProbe.Run(lifecycleRelay: new Uri(lifecycleRelay));
    return;
}

if (args is ["--room-native-automatic-loopback", var automaticRelay, var automaticSqpack])
{
    RoomNativeIdentityProbe.Run(automaticSqpack, new Uri(automaticRelay));
    return;
}

if (args is ["--room-frame-cost", var costFixture, var costDirectory])
{
    RoomFrameCostProbe.Run(costFixture, costDirectory);
    return;
}

if (args is ["--room-layout-receipts", var receiptFixture, var receiptDirectory])
{
    RoomLayoutReceiptProbe.Run(Path.GetFullPath(receiptFixture), Path.GetFullPath(receiptDirectory));
    return;
}

if (args is ["--room-group-transforms", var groupFixture, var groupDirectory])
{
    RoomGroupTransformProbe.Run(Path.GetFullPath(groupFixture), Path.GetFullPath(groupDirectory));
    return;
}

if (args is ["--room-construction-files" or "--room-construction-legacy-limit", var constructionFixture, var constructionDirectory])
{
    RoomConstructionFilesProbe.Run(Path.GetFullPath(constructionFixture), Path.GetFullPath(constructionDirectory), args[0] == "--room-construction-legacy-limit");
    return;
}

if (args is ["--room-world-assemblies", var assemblyEndpoint, var fixture, var assemblyDirectory])
{
    RoomAssemblyProbe.Run(new Uri(assemblyEndpoint), Path.GetFullPath(fixture), Path.GetFullPath(assemblyDirectory));
    return;
}

if (args is ["--room-scene-tracks", var tracksEndpoint, var tracksDirectory])
{
    RoomSceneTrackProbe.Run(new Uri(tracksEndpoint), Path.GetFullPath(tracksDirectory));
    return;
}

if (args is ["--network-v2-wire", var stampedEndpoint])
{
    await NetworkWireProbe.RunAsync(new Uri(stampedEndpoint), requireRelayClock: true);
    return;
}

if (args is ["--network-wire", var wireEndpoint])
{
    await NetworkWireProbe.RunAsync(new Uri(wireEndpoint));
    return;
}

if (args is ["--layout-identity-test"])
{
    RoomUiProbe.VerifyActiveLayoutFallback();
    Console.WriteLine("PASS native fixture: loaded-table and LVB-handle identities match. Distinct phases and prefetch stay separate.");
    return;
}

if (args is ["--room-ui-test", var fixtureEndpoint, var pin])
{
    var signal = new Uri(fixtureEndpoint);
    RoomUiProbe.Verify(signal, pin);
    ResumeProbe.Verify(signal);
    return;
}

if (args is ["--direct-room-ui-test"])
{
    RoomUiProbe.VerifyInvitations();
    RoomUiProbe.VerifyDirect();
    return;
}

if (args is ["--own-root-smoothing-test"])
{
    OwnRootSmoothingProbe.Verify();
    return;
}

if (args is ["--mirror-mount-animation-test"])
{
    MirrorMountAnimationProbe.Verify();
    return;
}

if (args is ["--local-mirror-ui-test"])
{
    RoomUiProbe.VerifyLocalPreview();
    return;
}

if (args is ["--solo-host-mirror-ui-test"])
{
    RoomUiProbe.VerifySoloHost();
    return;
}

if (args is ["--direct-ice-fallback-test"])
{
    await RoomUiProbe.VerifyOptionalStun();
    return;
}

if (args is ["--native-loader-test", var runtimeDir])
{
    NativeLoaderProbe.Verify(Path.GetFullPath(runtimeDir));
    return;
}

const string layout = "actual-map.lvb";
const string rig = "fixture-rig";
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = timeout.Token;
var game = new TestGame();
using var sourceEditor = game.CreateEditor();
using var targetEditor = game.CreateEditor();
using var hostEditor = game.CreateEditor();
var publisherActor = sourceEditor.AddActorWorkspaceEntry(new() { ObjectIndex = 1, GameObjectId = 71, Name = "Remote role" });
var local = targetEditor.AddActorWorkspaceEntry(new() { ObjectIndex = 2, GameObjectId = 72, Name = "Local actor" });
using var source = new AaaMirrorActorSource(sourceEditor, publisherActor, _ => null);
using var playback = new AaaRoomPlayback(targetEditor, _ => rig, id => id == 42);
using var hostPlayback = new AaaRoomPlayback(hostEditor, _ => rig, id => id == 42);
Guid role = Guid.NewGuid();
Require(source.TryCaptureProfile(role, layout, rig, [], out var profile), "AAA appearance capture");

var host = new StarHost(null, null, cue =>
    cue.Kind switch
    {
        MirrorActorCueKind.AnimationStart => AaaMirrorPayloads.ReadAnimationCue(cue).ActionTimelineId is > 0,
        MirrorActorCueKind.AnimationStop => AaaMirrorPayloads.ReadAnimationCue(cue).ActionTimelineId == 0,
        _ => false
    });
try
{
    host.OpenAsync(ct).GetAwaiter().GetResult();
    var endpoint = host.EnableDirect(new(IPAddress.Loopback, 0)).ToString();
    using var publisher = StarGuest.JoinDirectAsync(endpoint, null, host.Code, new(), ct).GetAwaiter().GetResult();
    using var receiver = StarGuest.JoinDirectAsync(endpoint, null, host.Code, new(), ct).GetAwaiter().GetResult();
    var origin = new Origin(publisher.Room, publisher.Member, role);
    var first = Capture();
    publisher.Publish(role, 1, new(Packets: ActorPacketPort.Difference(null, first)));
    ReadVersion(1);

    Tick("wrong-map.lvb");
    Require(game.Spawns == 0, "a different layout does not allocate an actor");
    game.ModelsReady = false;
    Tick(layout);
    var mirror = targetEditor.ActorWorkspaceEntries.Single(actor => actor != local);
    ulong native = mirror.Binding.GameObjectId;
    Require(game.Spawns == 1 && game.AppearanceWrites == 0 && !game.Roots.ContainsKey(native), "model readiness gates output");
    game.ModelsReady = true;
    Tick(layout);
    Require(targetEditor.SelectedActorWorkspaceEntry == local && mirror.DisplayName == "Remote role" &&
        targetEditor.IsMirrorActorPinned(mirror) && game.Roots[native].X == 2 &&
        game.AppliedActions.GetValueOrDefault(native) == 42 && game.AppliedModel.GetValueOrDefault(native) == 17,
        "AAA presents the captured identity, appearance, root and action on the new actor without selecting it");

    Tick(null);
    Require(!game.Roots.ContainsKey(native), "loading releases remote control");
    game.SourceX = 24;
    var next = Capture();
    publisher.Publish(role, 2, new(Packets: ActorPacketPort.Difference(first, next)));
    ReadVersion(2);
    Tick("wrong-map.lvb");
    Require(!game.Roots.ContainsKey(native), "a new frame cannot write in a different layout");
    Tick(layout);
    Require(game.Spawns == 1 && game.Roots[native].X == 24 && targetEditor.ActorWorkspaceEntries.Contains(mirror),
        "return to the layout reapplies the latest frame without another actor");

    hostPlayback.Advance(host.View, layout, DateTimeOffset.UtcNow);
    ulong hostNative = hostEditor.ActorWorkspaceEntries.Single().Binding.GameObjectId;
    Require(game.Roots[hostNative].X == 24 && host.View.Read(origin) is { ProfileRevision: 1, Version: 2 },
        "the host receives the authoritative latest state without changing the profile revision");
    var dispatched = new Queue<ActorAnimationKeyframe>();
    source.AnimationDispatched += frame => { if (frame != null) dispatched.Enqueue(frame); };
    sourceEditor.ManualActorAnimationFrame.ActionTimelineId = 42;
    Require(sourceEditor.ApplyManualActorAnimation() && sourceEditor.ApplyManualActorAnimation() && dispatched.Count == 2,
        "AAA emits two actual local dispatches for the same action ID");
    var firstCue = AaaMirrorPayloads.AnimationCue(role, 1, "replay-1", dispatched.Dequeue(), start: true);
    var nextCue = AaaMirrorPayloads.AnimationCue(role, 1, "replay-2", dispatched.Dequeue(), start: true);
    publisher.PublishCue(role, 3, firstCue with { ProfileRevision = 2 }, lifetimeMilliseconds: 3000);
    Require(ReadPacket(publisher, "reject").Sequence == 2, "host rejects stale or foreign cue profile revisions");
    publisher.PublishCue(role, 3, firstCue with { RoleId = Guid.NewGuid() }, lifetimeMilliseconds: 3000);
    Require(ReadPacket(publisher, "reject").Sequence == 2, "host rejects forged actor identity");
    publisher.PublishCue(role, 3, firstCue, lifetimeMilliseconds: 3000);
    publisher.PublishCue(role, 3, firstCue, lifetimeMilliseconds: 3000);
    publisher.PublishCue(role, 4, nextCue, lifetimeMilliseconds: 3000);
    Require(ReadPacket(publisher, "ack", 4).Version == 2, "transient actions do not create a durable frame version");
    Require(publisher.View.TakePlayback().Count == 0, "the publishing guest stays locally hidden without suppressing actions at the host");
    var accepted = ReadPacket(receiver, "cue");
    var repeated = ReadPacket(receiver, "cue");
    Require(accepted.Sequence == 3 && repeated.Sequence == 4, "accepted cues remain ordered and retry is not rebroadcast");
    Tick(layout);
    hostPlayback.Advance(host.View, layout, DateTimeOffset.UtcNow);
    Require(CueCount(native) == 2 && CueCount(hostNative) == 2, "host and observer each restart the same already-playing action twice");
    Tick(layout);
    Require(CueCount(native) == 2, "repeated framework ticks cannot restart an applied cue");

    publisher.PublishCue(role, 5, nextCue with { Instance = "expired" }, lifetimeMilliseconds: 100);
    ReadPacket(receiver, "cue", 5);
    playback.Advance(receiver.View, layout, DateTimeOffset.UtcNow.AddSeconds(2));
    Require(CueCount(native) == 2, "expired action is not restarted on a deferred render update");

    receiver.Send(new("detach"));
    ReadPacket(receiver, "detached");
    receiver.Dispose();
    using var resumed = StarGuest.JoinDirectAsync(endpoint, null, host.Code, receiver.View, ct,
        receiver.Member, receiver.Resume, receiver.Room, receiver.HostKey).GetAwaiter().GetResult();
    Require(resumed.Member == receiver.Member && resumed.View.Read(origin) is { ProfileRevision: 1, Version: 2 },
        "same membership and profile revision survive reconnect");
    Tick(layout);
    Require(CueCount(native) == 2 && game.Spawns == 2, "reconnection neither replays historical cues nor creates another mirror actor");
    publisher.PublishCue(role, 6, nextCue with { Instance = "after-resume" }, lifetimeMilliseconds: 3000);
    ReadPacket(resumed, "cue", 6);
    Tick(layout);
    Require(CueCount(native) == 3, "the first new action after reconnect reaches the existing target");

    Tick(null);
    game.ModelsReady = false;
    publisher.PublishCue(role, 7, nextCue with { Instance = "waiting-for-model" }, lifetimeMilliseconds: 3000);
    ReadPacket(resumed, "cue", 7);
    Tick(layout);
    Require(CueCount(native) == 3, "a cue waits while the actor model is unavailable");
    Tick("wrong-map.lvb");
    publisher.PublishCue(role, 8, nextCue with { Instance = "other-layout" }, lifetimeMilliseconds: 3000);
    ReadPacket(resumed, "cue", 8);
    Tick("wrong-map.lvb");
    game.ModelsReady = true;
    Tick(layout);
    Require(CueCount(native) == 3 && game.Roots[native].X == 24, "layout changes discard pending actions while keeping latest durable state");

    ReadPacket(publisher, "ack", 8);
    publisher.View.ShowOwnPhantom = true;
    publisher.PublishCue(role, 9, nextCue with { Instance = "visible-own-action" }, lifetimeMilliseconds: 3000);
    ReadPacket(publisher, "ack", 9);
    ReadPacket(resumed, "cue", 9);
    var own = publisher.View.TakePlayback().Single();
    Require(own.State.Source == origin && own.Cues.Select(cue => cue.Revision).SequenceEqual([9L]),
        "the local override receives the new authoritative action only");

    targetEditor.ActorTimeline.Keyframes.Add(new() { Time = 0, Position = new(10, 0, 0) });
    targetEditor.ActorTimeline.Keyframes.Add(new() { Time = 1, Position = new(11, 0, 0) });
    game.AcceptLocalRootPlayback = true;
    targetEditor.PlaySelectedActorWorkspace();
    Require(targetEditor.IsActorWorkspacePlaying && game.Roots.GetValueOrDefault(72ul).X == 10,
        "the local actor is playing its own root track before withdrawal");

    Require(host.KickAsync(publisher.Member, ct).GetAwaiter().GetResult(), "host revokes the source");
    while (resumed.View.Read(origin) != null) resumed.ReadAsync(ct).GetAwaiter().GetResult();
    Tick(layout);
    hostPlayback.Advance(host.View, layout, DateTimeOffset.UtcNow);
    Require(targetEditor.ActorWorkspaceEntries.SequenceEqual([local]) && targetEditor.SelectedActorWorkspaceEntry == local &&
        game.Deletions.SequenceEqual([native, hostNative]) && !game.Roots.ContainsKey(native) && !game.Roots.ContainsKey(hostNative),
        "revocation removes only the spawned mirror and preserves local selection");
    Require(targetEditor.IsActorWorkspacePlaying && game.Roots.GetValueOrDefault(72ul).X == 10,
        "revocation leaves the local trajectory playing");

    Console.WriteLine("PASS native host-star packets reach AAA source and target: same layout, model readiness, latest frame, no duplicate, targeted release, independent local playback");
    Console.WriteLine("PASS AAA action dispatch through the host: same ID replay, identity and profile validation, deduplication, expiry, reconnect, layout change");

    ActorPacketState Capture()
    {
        Require(source.TryCaptureFrame(profile!, false, out var frame), "AAA live frame capture");
        return ActorPacketPort.Encode(profile!, frame!);
    }
    void Tick(string? map) => playback.Advance(receiver.View, map, DateTimeOffset.UtcNow);
    int CueCount(ulong id) => game.ActionCues.Count(item => item.Actor == id && item.Action == 42);
    RoomPacket ReadPacket(StarGuest guest, string kind, long? sequence = null)
    {
        RoomPacket packet;
        do { packet = guest.ReadAsync(ct).GetAwaiter().GetResult(); }
        while (packet.Type != kind || sequence.HasValue && packet.Sequence != sequence);
        return packet;
    }
    void ReadVersion(long version)
    {
        while (receiver.View.Read(origin)?.Version != version) receiver.ReadAsync(ct).GetAwaiter().GetResult();
    }
}
finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

ActorFeedProbe.Verify();

static void Require(bool pass, string description)
{
    if (!pass) throw new InvalidOperationException(description);
}

internal sealed class TestGame
{
    internal static TimelineRecorder.Mirror.AaaMirrorRuntime CreateNetworkRuntime(TimelineController editor, IPluginLog log,
        Func<string?>? playerName = null, Func<ushort, bool>? hasAnimation = null, Func<ActorBinding?>? localPlayer = null,
        Func<SceneObjectEntry, bool>? hasSceneResource = null, TimeProvider? captureClock = null) =>
        new(editor, log, playerName, hasAnimation, localPlayer, hasSceneResource, captureClock,
            Uri.TryCreate(Environment.GetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST"), UriKind.Absolute, out var endpoint)
                && RelayConnection.IsValidOrigin(endpoint) ? endpoint : null);

    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly HashSet<ulong> owned = new();
    private readonly HashSet<ulong> presentationOnly = new();
    private readonly ActorAppearanceArchive sample = new() { Character = new AnamnesisCharaFile { Race = Races.Hyur, ModelType = 17 } };
    internal int Spawns { get; private set; }
    internal int AppearanceWrites { get; private set; }
    internal bool ModelsReady { get; set; }
    internal bool MountReady { get; set; } = true;
    internal bool SourceAppearanceReady { get; set; } = true;
    internal bool SourceStateReady { get; set; } = true;
    internal bool SourceAnimationReady { get; set; } = true;
    internal AnimationPlaybackSample? SourceMotion { get; set; }
    internal readonly Dictionary<ulong, AnimationPlaybackSample> SourceMotionByActor = [];
    internal readonly Dictionary<ulong, TimelineStance> TimelineStances = [];
    internal readonly HashSet<ushort> FiniteNativeClips = [];
    internal readonly List<(ulong Actor, ushort Action, float Seconds)> MotionSeeks = [];
    internal bool MirrorSpawnReady { get; set; } = true;
    internal bool AcceptLocalRootPlayback { get; set; }
    internal float SourceX { get => SourcePosition.X; set => SourcePosition = SourcePosition with { X = value }; }
    internal Vector3 SourcePosition { get; set; } = new(2, 0, 0);
    internal float SourceYaw { get; set; }
    internal readonly Dictionary<ulong, float> Rotations = new();
    internal readonly Dictionary<ulong, Vector3> Roots = new();
    internal int RootWrites { get; private set; }
    internal ulong? RejectRootWritesFor { get; set; }
    internal readonly Dictionary<ulong, ushort> AppliedActions = new();
    internal readonly Dictionary<ulong, ushort> Mounts = new();
    internal readonly Dictionary<ulong, ActorMountFrame> MountFrames = new();
    internal readonly Dictionary<ulong, ActorGazePose> Gazes = new();
    internal ulong SpawnIdBase { get; init; } = 100;
    internal readonly Dictionary<string, ulong> VfxNativeTargets = new();
    internal readonly HashSet<ulong> NativeSources = [];
    internal readonly List<(ulong Actor, ushort Mount)> MountWrites = [];
    internal readonly Dictionary<ulong, int> StartedAnimations = new();
    internal readonly List<(ulong Actor, ushort Action)> ActionCues = [];
    internal readonly Dictionary<ulong, int> AppliedModel = new();
    internal readonly Dictionary<ulong, ActorModelReadback?> ModelReadbacks = [];
    internal readonly Dictionary<ulong, bool> AppliedVisibility = new();
    internal readonly List<ulong> Deletions = [];

    internal TestGame() => Scene = CreateSceneDriver();
    internal OwnedActorVfxDriver? LiveVfx { get; private set; }
    internal readonly List<(string Path, ulong Actor)> VfxPreviews = [];
    internal readonly Dictionary<(string Path, ulong Actor), string> VfxPreviewIds = [];
    internal readonly Dictionary<string, SceneVfxStage> VfxStages = new(StringComparer.Ordinal);
    internal readonly HashSet<string> MissingVfxAssets = new(StringComparer.Ordinal);
    internal Action<ActorBinding, ushort>? OnAnimationApplied;
    internal readonly List<ulong> AnimationResets = [];
    internal readonly HashSet<ulong> PausedAnimations = [];
    internal bool SourceHasDataPath { get; set; }
    internal ulong? WetnessSource { get; set; }

    internal TimelineController CreateEditor(bool useLiveVfx = false, ICameraDriver? camera = null, IWorldDriver? world = null,
        IActorSpawnDriver? spawn = null, IActorAppearanceDriver? appearance = null, IActorParameterDriver? parameters = null,
        IActorGazeDriver? gaze = null) =>
        new(camera ?? Stub<ICameraDriver>(), Stub<IActorRootDriver>(Root),
        Stub<IActorAnimationDriver>(Animation), gaze ?? Stub<IActorGazeDriver>(Gaze), Stub<ICameraDofDriver>(),
        useLiveVfx ? LiveVfx = new OwnedActorVfxDriver(Scene, Stub<IClientState>(), Stub<ITargetManager>()) : Stub<IActorVfxDriver>(),
        Path.GetTempPath(), Stub<IPluginLog>(), new NativeEyeDriver(Stub<IClientState>(), Stub<IGameConfig>()), world,
        parameterDriver: parameters ?? (useLiveVfx ? Stub<IActorParameterDriver>((method, args) =>
        {
            if (method.Name != "TryRead" || WetnessSource != Id(args) ||
                args[1] is not ActorParameterChannel.Wetness) return Default(method.ReturnType);
            args[2] = new ActorParameterKeyframe { Channel = ActorParameterChannel.Wetness, Value = new(.4f, 0, 0) };
            return true;
        }) : null),
        actorSpawnDriver: spawn ?? Stub<IActorSpawnDriver>(Spawn), appearanceDriver: appearance ?? Stub<IActorAppearanceDriver>(Appearance));

    internal readonly Dictionary<ulong, Quaternion> LiveHeadRotations = new();
    internal ActorBonePreview[] ReceivedHeadPose = [];

    internal void AttachHeadRotationFixture(TimelineController editor) => editor.AttachActorBoneDriver(
        Stub<IActorBoneDriver>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IActorBoneDriver.TryReadHeadRotation):
                    if (!LiveHeadRotations.TryGetValue(Id(args), out var rotation) && !owned.Contains(Id(args)))
                        return false;
                    args[1] = rotation == default ? Quaternion.Identity : rotation;
                    args[2] = new ActorBoneRigIdentity((nint)100, (nint)101) { Instance = 1 };
                    return true;
                case nameof(IActorBoneDriver.PublishWorldRemotePose):
                case nameof(IActorBoneDriver.Publish):
                    ReceivedHeadPose = (ActorBonePreview[])args[0]!;
                    return null;
                default:
                    return Default(method.ReturnType);
            }
        }));

    internal readonly Dictionary<string, SceneObjectFrame> SceneFrames = new();
    private readonly ISceneObjectDriver Scene;
    internal ISceneObjectDriver SceneDriver => Scene;
    internal void AttachScene(TimelineController controller) => controller.AttachSceneObjectDriver(Scene);
    private ISceneObjectDriver CreateSceneDriver() =>
        Stub<ISceneObjectDriver>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ISceneObjectDriver.IsMirrorVfxAssetAvailable):
                    return !MissingVfxAssets.Contains((string)args[0]!);
                case nameof(ISceneObjectDriver.ReadVfxState):
                    return VfxStages.TryGetValue((string)args[0]!, out var stage)
                        ? new SceneVfxNativeState(stage, 0, 0, null, 0, 0, 1, null, null, 0, 0, 0) : null;
                case "Create":
                case "CreateRoomDutyVfx":
                case "PreviewVfx":
                    var row = (SceneObjectEntry)args[0]!;
                    if (method.Name == "PreviewVfx" && args.Length > 2 && args[2] is ActorBinding caster)
                    {
                        VfxPreviews.Add((row.Path, caster.GameObjectId));
                        VfxPreviewIds[(row.Path, caster.GameObjectId)] = row.Id;
                        if (args.Length > 3 && args[3] is ActorBinding recipient)
                            VfxNativeTargets[row.Id] = recipient.GameObjectId;
                    }
                    SceneFrames[row.Id] = row.Initial.Clone();
                    return SceneObjectCreateResult.Started;
                case "Contains":
                    return SceneFrames.ContainsKey((string)args[0]!);
                case "TryApply":
                    var id = (string)args[0]!;
                    if (!SceneFrames.ContainsKey(id)) return false;
                    SceneFrames[id] = ((SceneObjectFrame)args[1]!).Clone();
                    return true;
                case "Remove":
                    SceneFrames.Remove((string)args[0]!);
                    break;
            }
            return Default(method.ReturnType);
        });

    internal static IPluginLog CreateLog(Action<string, object?[]>? info = null) => Stub<IPluginLog>((method, args) =>
    {
        if (method.Name == "Information" && args is [string template, object?[] values]) info?.Invoke(template, values);
        return Default(method.ReturnType);
    });

    internal void OwnForNetworkTest(ulong id) => owned.Add(id);
    internal void LoseNativeActorForScene(ulong id) => owned.Remove(id);
    internal bool NetworkFixture { get; set; }

    private object? Gaze(MethodInfo method, object?[] args)
    {
        switch (method.Name)
        {
            case nameof(IActorGazeDriver.TryRead) when Gazes.TryGetValue(Id(args), out var pose):
                args[1] = pose;
                return true;
            case nameof(IActorGazeDriver.TryGetTargetWorldPosition) when args[0] is ulong target &&
                Roots.TryGetValue(target, out var point):
                args[1] = point;
                return true;
            case nameof(IActorGazeDriver.TryGetTargetId):
                args[1] = Id(args);
                return Id(args) != 0;
            case nameof(IActorGazeDriver.TryApplyLive):
                if (NativeSources.Contains(Id(args)))
                {
                    Gazes[Id(args)] = (ActorGazePose)args[1]!;
                    return true;
                }
                goto case nameof(IActorGazeDriver.TryApply);
            case nameof(IActorGazeDriver.TryApply):
                CheckTarget(args);
                Gazes[Id(args)] = (ActorGazePose)args[1]!;
                return true;
            case nameof(IActorGazeDriver.Reset):
                Gazes.Remove(Id(args));
                break;
        }
        return Default(method.ReturnType);
    }

    private object? Root(MethodInfo method, object?[] args)
    {
        if (method.Name == "TryReadActor" && Id(args) == 71)
        {
            if (!SourceStateReady) return false;
            args[1] = new ActorRootKeyframe { Position = SourcePosition, Rotation = SourceYaw,
                ModelRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, SourceYaw) };
            return true;
        }
        if (method.Name == "TryReadActor" && Roots.TryGetValue(Id(args), out var position))
        {
            args[1] = new ActorRootKeyframe { Position = position, Rotation = Rotations[Id(args)] };
            return true;
        }
        if (method.Name == "TryApply")
        {
            CheckRootTarget(args);
            if (Id(args) == RejectRootWritesFor) return false;
            Rotations[Id(args)] = ((ActorRootKeyframe)args[1]!).Rotation;
            Roots[Id(args)] = ((ActorRootKeyframe)args[1]!).Position;
            RootWrites++;
            return true;
        }
        if (method.Name == "TryReset")
        {
            CheckRootTarget(args);
            Roots.Remove(Id(args));
            return true;
        }
        return Default(method.ReturnType);
    }

    private object? Animation(MethodInfo method, object?[] args)
    {
        if (method.Name == "TryRead" && NetworkFixture && owned.Contains(Id(args)))
        {
            args[1] = new ActorAnimationKeyframe { ActionTimelineId = AppliedActions.GetValueOrDefault(Id(args)), Speed = 1 };
            return true;
        }
        if (method.Name == "TryPause" && NetworkFixture && owned.Contains(Id(args))) return PausedAnimations.Add(Id(args));
        if (method.Name == "TryResume" && NetworkFixture) return PausedAnimations.Remove(Id(args));
        ulong id = args.FirstOrDefault() is ActorBinding animationBinding ? animationBinding.GameObjectId : 0;
        if (method.Name == "ReadTimelineStance")
            return TimelineStances.TryGetValue(id, out var stance) ? stance : owned.Contains(id) ? default(TimelineStance) : null;
        if (method.Name == "TryApplyTimelineStance")
        {
            CheckTarget(args);
            TimelineStances[id] = (TimelineStance)args[1]!;
            return true;
        }
        AnimationPlaybackSample? nativeSample = SourceMotionByActor.TryGetValue(id, out var actorMotion)
            ? actorMotion : id == 71 || NativeSources.Contains(id) ? SourceMotion : null;
        if (method.Name == "TryReadAll" && (id == 71 ||
            NetworkFixture && (owned.Contains(id) || nativeSample.HasValue)))
        {
            if (!SourceAnimationReady) return false;
            if (nativeSample is { } motion)
                args[1] = new[] { new ActorAnimationKeyframe { ActionTimelineId = motion.TimelineId, Slot = motion.Slot, Speed = motion.Speed } };
            else
                args[1] = new[] { new ActorAnimationKeyframe { ActionTimelineId = NetworkFixture ? AppliedActions.GetValueOrDefault(Id(args), (ushort)42) : (ushort)42, Speed = 1 } };
            return true;
        }
        if (method.Name == "TryReadPlaybackSample" && nativeSample is { } observed && (uint)args[1]! == observed.Slot)
        {
            args[2] = observed;
            return true;
        }
        if (method.Name == "TryGetClipTiming" && (id == 71 || NativeSources.Contains(id)) &&
            FiniteNativeClips.Contains((ushort)args[1]!))
        {
            args[2] = new AnimationClipTiming(.9f, false, "fixture");
            return true;
        }
        if (method.Name == "TryPositionActiveMotion" && owned.Contains(Id(args)))
        {
            MotionSeeks.Add((Id(args), ((ActorAnimationKeyframe)args[1]!).ActionTimelineId, (float)args[2]!));
            return true;
        }
        if (method.Name is "TryApply" or "TryApplyOnce")
        {
            if (Id(args) == 71) return true;
            CheckTarget(args);
            var action = ((ActorAnimationKeyframe)args[1]!).ActionTimelineId;
            AppliedActions[Id(args)] = action;
            OnAnimationApplied?.Invoke((ActorBinding)args[0]!, action);
            if (action != 0)
                StartedAnimations[Id(args)] = StartedAnimations.GetValueOrDefault(Id(args)) + 1;
            if (method.Name == "TryApplyOnce") ActionCues.Add((Id(args), action));
            return true;
        }
        if (method.Name == "TryReset") { AnimationResets.Add(Id(args)); return true; }
        if (method.Name is "ResetAll" or "ResetAllExcept")
        {
            var preserved = args.FirstOrDefault() as IReadOnlyCollection<ActorBinding>;
            AnimationResets.AddRange(AppliedActions.Keys.Where(id => preserved?.Any(binding => binding.GameObjectId == id) != true));
        }
        if (method.Name is "TryApplySpeed" or "TryApplyTimelineSpeed") return true;
        return Default(method.ReturnType);
    }

    private object? Appearance(MethodInfo method, object?[] args)
    {
        if (method.Name == "ReadReadyModel")
        {
            ulong actor = Id(args);
            return ModelReadbacks.TryGetValue(actor, out var model) ? model :
                owned.Contains(actor) ? new ActorModelReadback(AppliedModel.GetValueOrDefault(actor, 17), (nint)actor) : null;
        }
        if (method.Name == "IsModelAvailable")
            return !ModelReadbacks.TryGetValue(Id(args), out var readback) || readback.HasValue;
        if (method.Name == "TryReadDataPath" && SourceHasDataPath && Id(args) == 71)
        {
            args[1] = new ActorDataPath(101, 1);
            return true;
        }
        if (method.Name == "TryRead" && (Id(args) == 71 || NetworkFixture && (owned.Contains(Id(args)) || NativeSources.Contains(Id(args)))))
        {
            if (!SourceAppearanceReady) return false;
            var appearance = sample.ToAppearance();
            ulong actor = Id(args);
            if (ModelReadbacks.TryGetValue(actor, out var readback) && readback is { } model)
                appearance.ModelCharaId = model.Id;
            else if (owned.Contains(actor) && AppliedModel.TryGetValue(actor, out int applied))
                appearance.ModelCharaId = applied;
            args[1] = appearance;
            return true;
        }
        if (method.Name == "TryApply")
        {
            CheckTarget(args);
            AppearanceWrites++;
            AppliedModel[Id(args)] = ((ActorAppearance)args[1]!).ModelCharaId;
            return true;
        }
        if (method.Name == "TrySetVisible")
        {
            AppliedVisibility[Id(args)] = (bool)args[1]!;
            return true;
        }
        return Default(method.ReturnType);
    }

    private object? Spawn(MethodInfo method, object?[] args)
    {
        if (method.Name == "ReadMount") return Mounts.GetValueOrDefault(Id(args));
        if (method.Name == "ReadMountFrame")
        {
            ushort id = Mounts.GetValueOrDefault(Id(args));
            return MountFrames.TryGetValue(Id(args), out var frame) && frame.Id == id ? frame : new ActorMountFrame(id, 0, 1);
        }
        if (method.Name is "TrySetMount" or "TryApplyMountFrame")
        {
            CheckTarget(args);
            var mount = args[1] is ActorMountFrame frame ? frame : new ActorMountFrame((ushort)args[1]!, 0, 1);
            if (mount.Id != 0 && !MountReady) return false;
            if (Mounts.GetValueOrDefault(Id(args)) != mount.Id) MountWrites.Add((Id(args), mount.Id));
            Mounts[Id(args)] = mount.Id;
            MountFrames[Id(args)] = mount;
            return true;
        }
        if (method.Name == "get_CanSpawn") return MirrorSpawnReady;
        if (method.Name == "Owns") return owned.Contains(Id(args));
        if (method.Name == "IsPresentationOnly") return presentationOnly.Contains(Id(args));
        if (method.Name == "TryRestrictToPresentation")
        {
            CheckTarget(args);
            presentationOnly.Add(Id(args));
            return true;
        }
        if (method.Name == "IsReady") return ModelsReady && owned.Contains(Id(args));
        if (method.Name is "TryClone" or "TryCloneNamed")
        {
            if (args[0] != null) throw new InvalidOperationException("A mirror must not clone the local selection.");
            Spawns++;
            bool named = method.Name == "TryCloneNamed";
            var binding = new ActorBinding { Name = named ? (string)args[1]! : "Clone", ObjectIndex = (ushort)(10 + Spawns), GameObjectId = SpawnIdBase + (ulong)Spawns };
            owned.Add(binding.GameObjectId);
            args[named ? 2 : 1] = binding;
            return true;
        }
        if (method.Name == "TryDelete")
        {
            CheckTarget(args);
            Deletions.Add(Id(args));
            presentationOnly.Remove(Id(args));
            return owned.Remove(Id(args));
        }
        return Default(method.ReturnType);
    }

    private void CheckTarget(object?[] args)
    {
        if (Environment.CurrentManagedThreadId != thread || !owned.Contains(Id(args)))
            throw new InvalidOperationException("Mirror wrote outside its controller thread or owned target.");
    }

    private void CheckRootTarget(object?[] args)
    {
        if (AcceptLocalRootPlayback && Environment.CurrentManagedThreadId == thread && Id(args) == 72) return;
        CheckTarget(args);
    }

    private static ulong Id(object?[] args) => ((ActorBinding)args[0]!).GameObjectId;
    private static object? Default(Type type) => type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
    private static T Stub<T>(Func<MethodInfo, object?[], object?>? call = null) where T : class
    {
        var target = DispatchProxy.Create<T, GameProxy>();
        ((GameProxy)(object)target).Call = call;
        return target;
    }

    public class GameProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?>? Call { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method == null) return null;
            args ??= [];
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
                if (parameters[i].IsOut) args[i] = Default(parameters[i].ParameterType.GetElementType()!);
            return Call == null ? Default(method.ReturnType) : Call(method, args);
        }
    }
}
