#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using AaaP2p;

namespace TimelineRecorder.Mirror;

internal readonly record struct AaaDirectInvitation(string Address, string Code)
{
    public override string ToString() => $"AAA1 {Address} {Code}";

    internal static bool TryCreate(string address, string roomCode, out AaaDirectInvitation invitation)
    {
        invitation = default;
        if (!DirectSignal.TryParseAddress(address, out var endpoint)) return false;
        try
        {
            invitation = new(endpoint.Authority, MatchCode.Parse(roomCode).Text);
            return true;
        }
        catch (FormatException) { return false; }
    }

    internal static bool TryParse(string text, out AaaDirectInvitation invitation)
    {
        invitation = default;
        if (text.Length > 320) return false;
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && parts[0] == "AAA1" && TryCreate(parts[1], parts[2], out invitation);
    }

    internal static string? PublicCandidate(IEnumerable<string> addresses)
    {
        foreach (var address in addresses)
        {
            if (!IPEndPoint.TryParse(address, out var endpoint)) continue;
            var bytes = endpoint.Address.GetAddressBytes();
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (endpoint.Address.ScopeId == 0 && (bytes[0] & 0xe0) == 0x20 &&
                    !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)) return address;
            }
            else if (endpoint.AddressFamily == AddressFamily.InterNetwork &&
                bytes[0] is > 0 and < 224 and not (10 or 127) &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && bytes[1] is 0 or 168) &&
                !(bytes[0] == 198 && bytes[1] is 18 or 19)) return address;
        }
        return null;
    }

    internal static string? LanCandidate(IEnumerable<string> addresses)
    {
        foreach (var address in addresses)
        {
            if (!IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0) continue;
            var bytes = endpoint.Address.GetAddressBytes();
            if (endpoint.AddressFamily == AddressFamily.InterNetwork &&
                (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                    bytes[0] == 192 && bytes[1] == 168))
                return address;
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6 && endpoint.Address.ScopeId == 0 &&
                (bytes[0] & 0xfe) == 0xfc)
                return address;
        }
        return null;
    }
}
