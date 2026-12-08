using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using TimelineRecorder.Mirror;
using TimelineRecorder.Mirror.V3;
using ActorMirrorRelay.V3;

if (args.FirstOrDefault() == "--aaa-native-qa")
{
    Environment.ExitCode = await NativeQaLauncher.RunAsync(args[1..]);
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["urls"] is null)
    builder.WebHost.UseUrls("http://127.0.0.1:5078");
var app = builder.Build();
app.UseWebSockets();
app.MapGet("/healthz", () => Results.Text("AAA R39 v3"));


var sessions = new ConcurrentDictionary<string, MirrorSession>();
using var connections = new SemaphoreSlim(Math.Clamp(app.Configuration.GetValue("Mirror:MaxConnections", 4096), 1, 8192));
app.MapGet("/mirror/publish", context => RunAsync(context, publish: true));
app.MapGet("/mirror/subscribe", context => RunAsync(context, publish: false));
new TransportEndpoints(app, connections).Map();

// Server-hosted sightseeing rooms: no game client, no Dalamud, no rendered world.
var origin = (app.Configuration["urls"] ?? "http://127.0.0.1:5078").Split(';')[0]
    .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
    .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);
var relayOrigin = new Uri(origin.TrimEnd('/') + "/");
var presetDirectory = app.Configuration["Headless:PresetDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "headless-presets");
var headless = new HeadlessHostService(app.Services.GetRequiredService<ILogger<HeadlessHostService>>(), relayOrigin, presetDirectory);
app.Lifetime.ApplicationStarted.Register(() => _ = headless.StartAsync(app.Lifetime.ApplicationStopping));
app.MapGet("/headless/rooms", () => Results.Json(headless.Rooms.Select(room => new
{
    key = room.Key,
    code = room.Code,
    members = room.Members,
    capacity = HeadlessRooms.Capacity,
    territory = room.Preset.Territory,
    cycle = room.Preset.ShowCycleSeconds,
    presetVersion = room.Preset.Version,
    preset = Path.GetFileName(room.PresetPath),
}).ToArray()));
app.Run();

async Task RunAsync(HttpContext context, bool publish)
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    if (!connections.Wait(0))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return;
    }

    try
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, app.Lifetime.ApplicationStopping);
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(sessionStop.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(8));
            var hello = await MirrorProtocol.ReceiveAsync<MirrorHello>(socket, handshake.Token);
            if (hello is null) return;
            if (hello.Version != MirrorProtocol.Version)
                throw new JsonException("Unsupported protocol.");
            if (publish)
                await PublishAsync(socket, sessionStop.Token, handshake.Token);
            else
                await SubscribeAsync(socket, hello.Code, sessionStop, handshake.Token);
        }
        catch (JsonException)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid mirror message");
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "Mirror ended");
        }
    }
    finally
    {
        connections.Release();
    }
}

async Task PublishAsync(WebSocket socket, CancellationToken cancellation, CancellationToken handshake)
{
    var session = new MirrorSession();
    string code;
    do { code = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)); }
    while (!sessions.TryAdd(code, session));

    try
    {
        await MirrorProtocol.SendAsync(socket, new MirrorHello(MirrorProtocol.Version, code), handshake);
        long lastSequence = 0;
        long lastForward = 0;
        while (!cancellation.IsCancellationRequested)
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            var frame = await MirrorProtocol.ReceiveAsync<MirrorFrame>(socket, readTimeout.Token);
            if (frame is null) break;
            if (!frame.IsValid() || frame.Sequence <= lastSequence)
                throw new JsonException("Invalid frame or sequence.");
            lastSequence = frame.Sequence;
            long now = Stopwatch.GetTimestamp();
            if (lastForward != 0 && Stopwatch.GetElapsedTime(lastForward, now).TotalMilliseconds < 20)
                continue;
            lastForward = now;
            session.Publish(frame);
        }
    }
    finally
    {
        sessions.TryRemove(code, out _);
        session.End();
    }
}

async Task SubscribeAsync(WebSocket socket, string? code, CancellationTokenSource stop, CancellationToken handshake)
{
    if (!MirrorProtocol.IsCode(code) || !sessions.TryGetValue(code!.ToUpperInvariant(), out var session) ||
        session.Subscribe() is not { } frames)
    {
        await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Code unavailable or subscriber limit reached");
        return;
    }

    try
    {
        await MirrorProtocol.SendAsync(socket, new MirrorHello(MirrorProtocol.Version), handshake);
        var send = SendFramesAsync(socket, frames.Reader, stop.Token);
        var receive = MirrorProtocol.ReceiveAsync<MirrorHello>(socket, stop.Token);
        await Task.WhenAny(send, receive);
        stop.Cancel();
        try { await Task.WhenAll(send, receive); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    finally
    {
        session.Unsubscribe(frames);
    }
}

static async Task SendFramesAsync(WebSocket socket, ChannelReader<MirrorFrame> frames, CancellationToken cancellation)
{
    await foreach (var frame in frames.ReadAllAsync(cancellation))
    {
        using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        sendTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        await MirrorProtocol.SendAsync(socket, frame, sendTimeout.Token);
    }
}

static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
{
    if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try { await socket.CloseOutputAsync(status, reason, timeout.Token); }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
}

internal sealed class MirrorSession
{
    private const int MaxSubscribers = 8;
    private readonly object gate = new();
    private MirrorFrame? latest;
    private readonly HashSet<Channel<MirrorFrame>> subscribers = new();
    private bool ended;

    internal Channel<MirrorFrame>? Subscribe()
    {
        lock (gate)
        {
            if (ended || subscribers.Count >= MaxSubscribers) return null;
            var channel = Channel.CreateBounded<MirrorFrame>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });
            subscribers.Add(channel);
            if (latest is not null) channel.Writer.TryWrite(latest);
            return channel;
        }
    }

    internal void Publish(MirrorFrame frame)
    {
        lock (gate)
        {
            latest = frame;
            foreach (var subscriber in subscribers) subscriber.Writer.TryWrite(frame);
        }
    }

    internal void Unsubscribe(Channel<MirrorFrame> frames)
    {
        lock (gate)
        {
            if (subscribers.Remove(frames)) frames.Writer.TryComplete();
        }
    }

    internal void End()
    {
        lock (gate)
        {
            ended = true;
            latest = null;
            foreach (var subscriber in subscribers) subscriber.Writer.TryComplete();
            subscribers.Clear();
        }
    }
}
