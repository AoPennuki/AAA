using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AaaP2p;

internal sealed class HostIdentity : IDisposable
{
    private readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly object gate = new();
    internal byte[] PublicKey { get; }

    internal HostIdentity() => PublicKey = signer.ExportSubjectPublicKeyInfo();

    internal MatchCode NewCode(out byte[] salt)
    {
        salt = RandomNumberGenerator.GetBytes(16);
        return MatchCode.FromHost(PublicKey, salt);
    }

    internal string Sign(byte[] salt, string peer, string sdp)
    {
        byte[] signature;
        lock (gate) signature = signer.SignData(Bind(salt, peer, sdp), HashAlgorithmName.SHA256);
        return JsonSerializer.Serialize(new SignedAnswer(salt, PublicKey, signature, sdp));
    }

    internal static (string Sdp, string HostKey) Verify(MatchCode code, string peer, string answer, string? expectedHostKey)
    {
        var signed = JsonSerializer.Deserialize<SignedAnswer>(answer);
        if (signed is not { Salt.Length: 16, PublicKey.Length: 91, Signature.Length: 64 } ||
            signed.Sdp == null || MatchCode.FromHost(signed.PublicKey, signed.Salt).Locator != code.Locator)
            throw new CryptographicException("The signaling response does not match the invited host.");
        string keyFingerprint = Convert.ToHexString(SHA256.HashData(signed.PublicKey));
        if (expectedHostKey != null && keyFingerprint != expectedHostKey)
            throw new CryptographicException("The previous host did not sign this reconnect.");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(signed.PublicKey, out int length);
        if (length != signed.PublicKey.Length || verifier.KeySize != 256 ||
            !verifier.VerifyData(Bind(signed.Salt, peer, signed.Sdp), signed.Signature, HashAlgorithmName.SHA256))
            throw new CryptographicException("The host signature was invalid.");
        return (MatchCode.RequireFingerprint(signed.Sdp), keyFingerprint);
    }

    private static byte[] Bind(byte[] salt, string peer, string sdp) =>
        Encoding.UTF8.GetBytes($"AAA host v1|{Convert.ToHexString(salt)}|{peer}|{sdp}");

    public void Dispose()
    {
        lock (gate) signer.Dispose();
    }

    private sealed record SignedAnswer(byte[] Salt, byte[] PublicKey, byte[] Signature, string Sdp);
}