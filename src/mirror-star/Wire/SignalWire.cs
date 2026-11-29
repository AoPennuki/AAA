using System.Net.WebSockets;
using System.Text.Json;

namespace AaaP2p;

internal sealed record SignalMessage(string Peer, string Box)
{
    internal bool IsValid => Peer is { Length: 32 } && Peer.All(Uri.IsHexDigit) &&
        Box is { Length: > 40 and <= 44_000 } &&
        Box.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '=');
}

internal static class SignalWire
{
    private const int Limit = 48_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<SignalMessage?> ReceiveAsync(WebSocket socket, CancellationToken stop)
    {
        var buffer = new byte[Limit];
        int length = 0;
        do
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(length), stop);
            if (read.MessageType == WebSocketMessageType.Close) return null;
            if (read.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Invalid signaling message.");
            length += read.Count;
            if (read.EndOfMessage)
            {
                var message = JsonSerializer.Deserialize<SignalMessage>(buffer.AsSpan(0, length), Json);
                return message is { IsValid: true } ? message : throw new InvalidDataException("Invalid signaling envelope.");
            }
        } while (length < buffer.Length);
        throw new InvalidDataException("Signaling message is too large.");
    }

    internal static ValueTask SendAsync(WebSocket socket, SignalMessage message, CancellationToken stop)
    {
        if (!message.IsValid) throw new InvalidDataException("Invalid signaling envelope.");
        return socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json).AsMemory(),
            WebSocketMessageType.Text, endOfMessage: true, stop);
    }
}