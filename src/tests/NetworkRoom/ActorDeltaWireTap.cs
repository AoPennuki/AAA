using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Loopback fixture measuring the actual WebSocket text payload in each direction.
internal sealed class ActorDeltaWireTap(WebApplication app, Uri endpoint, ConcurrentQueue<ActorDeltaWireTap.Sample> samples) : IAsyncDisposable
{
    internal sealed record Sample(string Key, bool Upstream, int Bytes, long Sequence, long? BaseSequence, string? BoneChannel,
        string Type = "actor_state", long? Revision = null, long? TrackBaseline = null);
    internal ConcurrentQueue<Sample> Samples { get; } = samples;
    internal Uri Endpoint { get; } = endpoint;

    internal static async Task<ActorDeltaWireTap> StartAsync(Uri relay, CancellationToken stop)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var samples = new ConcurrentQueue<Sample>();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 404;
                return;
            }
            using var upstream = new ClientWebSocket();
            await upstream.ConnectAsync(new Uri(relay, context.Request.Path.ToUriComponent()), context.RequestAborted);
            using var downstream = await context.WebSockets.AcceptWebSocketAsync();
            using var link = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var send = ForwardAsync(downstream, upstream, true, samples, link.Token);
            var receive = ForwardAsync(upstream, downstream, false, samples, link.Token);
            await Task.WhenAny(send, receive);
            link.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        });
        await app.StartAsync(stop);
        var origin = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new ActorDeltaWireTap(app, new UriBuilder(origin) { Scheme = "ws" }.Uri, samples);
    }

    private static async Task ForwardAsync(WebSocket source, WebSocket destination, bool upstream,
        ConcurrentQueue<Sample> samples, CancellationToken stop)
    {
        byte[] buffer = new byte[65536];
        using var message = new MemoryStream();
        for (;;)
        {
            var chunk = await source.ReceiveAsync(buffer.AsMemory(), stop);
            if (chunk.MessageType == WebSocketMessageType.Close)
            {
                if (destination.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await destination.CloseOutputAsync(source.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        source.CloseStatusDescription ?? "", stop);
                return;
            }

            message.Write(buffer, 0, chunk.Count);
            if (chunk.EndOfMessage)
            {
                using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var frame = json.RootElement;
                if (frame.TryGetProperty("type", out var type) && type.GetString() == "actor_state")
                {
                    samples.Enqueue(new(frame.GetProperty("key").GetString()!, upstream, (int)message.Length,
                        frame.GetProperty("sequence").GetInt64(),
                        frame.TryGetProperty("actorStateBaseSequence", out var basis) ? basis.GetInt64() : null,
                        frame.GetProperty("payload").TryGetProperty("bone", out var bone) ? bone.GetProperty("channel").GetString() : null));
                }
                else if (type.ValueKind == JsonValueKind.String &&
                    type.GetString() is ("project_upsert" or "actor_track_upsert" or "actor_track_patch" or "project_track_patch") &&
                    frame.TryGetProperty("key", out var key) && key.GetString() is { } track &&
                    (track == "timeline:camera" || track.StartsWith("timeline:actor:", StringComparison.Ordinal)))
                {
                    samples.Enqueue(new(track, upstream, (int)message.Length, frame.GetProperty("sequence").GetInt64(), null, null,
                        type.GetString()!,
                        frame.TryGetProperty("revision", out var revision) ? revision.GetInt64() : null,
                        frame.TryGetProperty("timelineBaseRevision", out var version) ? version.GetInt64() : null));
                }
                message.SetLength(0);
            }
            await destination.SendAsync(buffer.AsMemory(0, chunk.Count), chunk.MessageType, chunk.EndOfMessage, stop);
        }
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
