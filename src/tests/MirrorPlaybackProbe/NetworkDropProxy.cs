using System.Net;
using System.Net.Sockets;

// Only the guest goes through this loopback proxy. Cancelling its cohort drops publisher,
// subscriber and pairing traffic together without affecting the host relay.
internal sealed class NetworkDropProxy : IDisposable
{
    private readonly Uri destination;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource cohort = new();
    private long blockedUntil;
    internal Uri Endpoint { get; }

    internal NetworkDropProxy(Uri destination)
    {
        this.destination = destination;
        listener.Start();
        Endpoint = new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        _ = AcceptAsync();
    }

    internal void Disconnect()
    {
        Volatile.Write(ref blockedUntil, Environment.TickCount64 + 2200);
        var previous = Interlocked.Exchange(ref cohort, new());
        previous.Cancel();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var peer = await listener.AcceptTcpClientAsync(lifetime.Token);
                var token = Volatile.Read(ref cohort).Token;
                if (Environment.TickCount64 < Volatile.Read(ref blockedUntil)) peer.Dispose();
                else _ = ForwardAsync(peer, token);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }

    private async Task ForwardAsync(TcpClient peer, CancellationToken token)
    {
        using var upstream = new TcpClient();
        using (peer)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
        {
            try
            {
                await upstream.ConnectAsync(destination.Host, destination.Port, stop.Token);
                var input = peer.GetStream();
                var output = upstream.GetStream();
                var forward = input.CopyToAsync(output, stop.Token);
                var reverse = output.CopyToAsync(input, stop.Token);
                await Task.WhenAny(forward, reverse);
                stop.Cancel();
                await Task.WhenAll(forward, reverse);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
        }
    }

    public void Dispose() { lifetime.Cancel(); listener.Stop(); cohort.Cancel(); }
}
