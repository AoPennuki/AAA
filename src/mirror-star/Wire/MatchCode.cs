using System.Security.Cryptography;
using System.Text;

namespace AaaP2p;

internal sealed class MatchCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private readonly byte[] key;
    internal string Text { get; }
    internal string Locator { get; }

    private MatchCode(string text)
    {
        Text = string.Join('-', Enumerable.Range(0, 4).Select(index => text.Substring(index * 4, 4)));
        Locator = Convert.ToHexString(Hash("AAA rendezvous v1", text));
        key = Hash("AAA sealed SDP v1", text);
    }

    internal static MatchCode FromHost(byte[] publicKey, byte[] salt)
    {
        byte[] digest = SHA256.HashData([.. publicKey, .. salt]);
        var encoded = new char[16];
        for (int i = 0; i < encoded.Length; i++)
        {
            int bit = i * 5;
            int pair = digest[bit / 8] << 8 | digest[bit / 8 + 1];
            encoded[i] = Alphabet[(pair >> (11 - bit % 8)) & 31];
        }
        return new(new string(encoded));
    }

    internal static MatchCode Parse(string text)
    {
        string code = text.Trim().Replace("-", "").ToUpperInvariant();
        return code.Length == 16 && code.All(Alphabet.Contains)
            ? new(code) : throw new FormatException("Invalid room code.");
    }

    internal SignalMessage Seal(string peer, string kind, string sdp)
    {
        var input = Encoding.UTF8.GetBytes(sdp);
        if (input.Length is 0 or > 32_000) throw new InvalidDataException("Unexpected SDP size.");
        byte[] box = new byte[28 + input.Length];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(box.AsSpan(0, 12), input, box.AsSpan(28), box.AsSpan(12, 16), Bind(peer, kind));
        return new(peer, Convert.ToBase64String(box));
    }

    internal string Open(SignalMessage message, string kind)
    {
        var box = Convert.FromBase64String(message.Box);
        if (box.Length is <= 28 or > 32_028) throw new InvalidDataException("Invalid SDP size.");
        byte[] plaintext = new byte[box.Length - 28];
        using var cipher = new AesGcm(key, 16);
        cipher.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16),
            plaintext, Bind(message.Peer, kind));
        return Encoding.UTF8.GetString(plaintext);
    }

    internal static string RequireFingerprint(string sdp)
    {
        if (!sdp.Contains("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Missing SHA-256 DTLS fingerprint.");
        return sdp;
    }

    internal Uri Endpoint(Uri service, string operation)
    {
        if (!(service.Scheme == "wss" || service.IsLoopback && service.Scheme == "ws") ||
            service.AbsolutePath != "/" || service.UserInfo.Length != 0 || service.Query.Length != 0 ||
            service.Fragment.Length != 0) throw new ArgumentException("Expected a WSS service origin.");
        return new(service, $"v1/{Locator}/{operation}");
    }

    private byte[] Bind(string peer, string kind) => Encoding.ASCII.GetBytes($"v1|{Locator}|{peer}|{kind}");
    private static byte[] Hash(string label, string code) => SHA256.HashData(Encoding.ASCII.GetBytes($"{label}|{code}"));
}