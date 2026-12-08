using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AaaP2p;

internal enum DirectJoinPhase { LocalIce, TcpConnect, SignalReply, HostProof, UdpChannel, Membership }

internal static class DirectSignal
{
    private const int Limit = 48_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool TryParseAddress(string address, out Uri endpoint)
    {
        var raw = address.Trim();
        if (raw.Length is > 0 and <= 270 && Uri.TryCreate("tcp://" + raw, UriKind.Absolute, out var parsed) &&
            parsed.Port > 0 && parsed.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            parsed.UserInfo.Length == 0 && parsed.AbsolutePath == "/" && parsed.Query.Length == 0 &&
            parsed.Fragment.Length == 0 && !raw.Contains('/') && !raw.Contains('\\'))
        {
            endpoint = parsed;
            return true;
        }
        endpoint = null!;
        return false;
    }

    internal static async Task<TcpClient> ConnectAsync(string address, CancellationToken stop)
    {
        if (!TryParseAddress(address, out var endpoint))
            throw new FormatException("Provide a host address and port, such as 192.168.1.2:12345 or [IPv6]:12345.");
        bool dualStack = Socket.OSSupportsIPv6;
        var client = new TcpClient(dualStack ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
        try
        {
            if (dualStack) client.Client.DualMode = true;
            await client.ConnectAsync(endpoint.DnsSafeHost, endpoint.Port, stop);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static bool IsPublicPeer(TcpClient client) =>
        client.Client.RemoteEndPoint is IPEndPoint peer && IsPublicAddress(peer.Address);

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (bytes[0] & 0xe0) == 0x20;
        return bytes[0] is not (0 or 10 or 127 or >= 224) &&
            !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
            !(bytes[0] == 169 && bytes[1] == 254) &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && bytes[1] == 168);
    }

    internal static async Task<SignalMessage> ExchangeAsync(TcpClient client, string locator, SignalMessage offer,
        CancellationToken stop)
    {
        var stream = client.GetStream();
        await WriteFrameAsync(stream, new Offer(locator, offer), stop);
        return await ReadAsync(stream, stop);
    }

    internal static async Task<Offer> ReadOfferAsync(NetworkStream stream, CancellationToken stop)
        => await ReadFrameAsync<Offer>(stream, stop) is { Locator: { Length: 64 } locator, Message.IsValid: true } offer &&
           locator.All(Uri.IsHexDigit)
            ? offer : throw new InvalidDataException("Invalid direct signaling offer.");

    private static async Task<SignalMessage> ReadAsync(NetworkStream stream, CancellationToken stop)
        => await ReadFrameAsync<SignalMessage>(stream, stop) is { IsValid: true } message
            ? message : throw new InvalidDataException("Invalid direct signaling answer.");

    private static async Task<T?> ReadFrameAsync<T>(NetworkStream stream, CancellationToken stop)
    {
        var prefix = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(prefix, stop);
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size is <= 0 or > Limit) throw new InvalidDataException("Invalid direct signaling length.");
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, stop);
        return JsonSerializer.Deserialize<T>(data, Json);
    }

    internal static ValueTask WriteAsync(NetworkStream stream, SignalMessage message, CancellationToken stop)
    {
        if (!message.IsValid) throw new InvalidDataException("Invalid direct signaling answer.");
        return WriteFrameAsync(stream, message, stop);
    }

    private static async ValueTask WriteFrameAsync<T>(NetworkStream stream, T message, CancellationToken stop)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (data.Length > Limit) throw new InvalidDataException("Invalid direct signaling length.");
        var prefix = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, stop);
        await stream.WriteAsync(data, stop);
    }

    internal sealed record Offer(string Locator, SignalMessage Message);
}
