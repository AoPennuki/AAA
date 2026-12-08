using System.Net.WebSockets;
using System.Security.Cryptography;

namespace AaaP2p;

internal static class SignalClient
{
    private static byte[]? loopbackPin;

    internal static void PinLoopbackForTest(Uri service, string hex)
    {
        if (!service.IsLoopback || service.Scheme != "wss" || hex.Length != 64)
            throw new ArgumentException("The certificate fixture applies only to WSS loopback.");
        loopbackPin = Convert.FromHexString(hex);
    }

    internal static ClientWebSocket Open(Uri service)
    {
        var socket = new ClientWebSocket();
        if (service.IsLoopback && loopbackPin is { } pin)
            socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                cert != null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), pin);
        return socket;
    }
}