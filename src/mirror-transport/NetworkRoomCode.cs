using System.Security.Cryptography;
using System.Text;

namespace TimelineRecorder.Mirror.V3;

public static class NetworkRoomCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Digits = 12;

    internal static string FromTicket(string ticket)
    {
        var bytes = Convert.FromHexString(ticket.AsSpan(0, 16));
        Span<char> output = stackalloc char[Digits];
        int index = 0, bits = 0, buffer = 0;
        foreach (byte value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5 && index < Digits)
            {
                bits -= 5;
                output[index++] = Alphabet[(buffer >> bits) & 31];
            }
        }
        return new string(output);
    }

    internal static string Display(string shortCode) =>
        $"{shortCode[..4]}-{shortCode[4..8]}-{shortCode[8..12]}";

    public static bool TryNormalize(string? text, out string code)
    {
        code = "";
        if (text is not { Length: <= 64 }) return false;
        Span<char> result = stackalloc char[Digits];
        int length = 0;
        foreach (char c in text)
        {
            if (c == '-' || char.IsWhiteSpace(c)) continue;
            char normalized = char.ToUpperInvariant(c) switch { 'O' => '0', 'I' or 'L' => '1', var ch => ch };
            if (length >= Digits || !Alphabet.Contains(normalized)) return false;
            result[length++] = normalized;
        }
        if (length != Digits) return false;
        code = new string(result);
        return true;
    }

    internal static bool Matches(string presented, string stored) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(presented), Encoding.ASCII.GetBytes(stored));
}
