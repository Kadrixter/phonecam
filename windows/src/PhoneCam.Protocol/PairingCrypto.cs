using System.Security.Cryptography;
using System.Text;

namespace PhoneCam.Protocol;

/// <summary>Kryptografia parowania PIN-em (PROTOCOL.md 2.6).</summary>
public static class PairingCrypto
{
    private static readonly byte[] ClientLabel = "PHONECAM-PAIR-v1-CLIENT"u8.ToArray();
    private static readonly byte[] ServerLabel = "PHONECAM-PAIR-v1-SERVER"u8.ToArray();

    /// <summary>proof = HMAC-SHA256(UTF8(PIN), "PHONECAM-PAIR-v1-CLIENT" || nonce || fp_phone || fp_pc).</summary>
    public static byte[] ComputeProof(string pin, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> fpPhone, ReadOnlySpan<byte> fpPc) =>
        Compute(ClientLabel, pin, nonce, fpPhone, fpPc);

    /// <summary>server_proof = HMAC-SHA256(UTF8(PIN), "PHONECAM-PAIR-v1-SERVER" || nonce || fp_phone || fp_pc).</summary>
    public static byte[] ComputeServerProof(string pin, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> fpPhone, ReadOnlySpan<byte> fpPc) =>
        Compute(ServerLabel, pin, nonce, fpPhone, fpPc);

    /// <summary>Porównanie w stałym czasie.</summary>
    public static bool FixedTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>Sprawdza server_proof (base64) w stałym czasie. Zły base64 = false.</summary>
    public static bool VerifyServerProof(string? serverProofBase64, string pin, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> fpPhone, ReadOnlySpan<byte> fpPc)
    {
        if (string.IsNullOrEmpty(serverProofBase64)) return false;
        byte[] received;
        try { received = Convert.FromBase64String(serverProofBase64); }
        catch (FormatException) { return false; }
        var expected = ComputeServerProof(pin, nonce, fpPhone, fpPc);
        return received.Length == expected.Length && FixedTimeEquals(received, expected);
    }

    /// <summary>Normalizuje PIN wpisany przez użytkownika: usuwa spacje i myślniki. Zwraca null, gdy to nie jest 6 cyfr.</summary>
    public static string? NormalizePin(string? input)
    {
        if (input == null) return null;
        var sb = new StringBuilder(6);
        foreach (var ch in input)
        {
            if (ch is ' ' or '-' or '\t') continue;
            if (ch < '0' || ch > '9') return null;
            sb.Append(ch);
        }
        return sb.Length == 6 ? sb.ToString() : null;
    }

    /// <summary>SHA-256 z DER certyfikatu (odcisk z 2.6).</summary>
    public static byte[] Fingerprint(ReadOnlySpan<byte> certificateDer) => SHA256.HashData(certificateDer);

    /// <summary>Odcisk jako hex małymi literami (format pola fingerprint w announce).</summary>
    public static string ToHex(ReadOnlySpan<byte> fp) => Convert.ToHexString(fp).ToLowerInvariant();

    /// <summary>Odcisk w formie czytelnej dla człowieka: "AB:CD:...".</summary>
    public static string ToDisplay(ReadOnlySpan<byte> fp) =>
        string.Join(':', Convert.ToHexString(fp).Chunk(2).Select(c => new string(c)));

    private static byte[] Compute(byte[] label, string pin, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> fpPhone, ReadOnlySpan<byte> fpPc)
    {
        var msg = new byte[label.Length + nonce.Length + fpPhone.Length + fpPc.Length];
        var span = msg.AsSpan();
        label.CopyTo(span);
        span = span[label.Length..];
        nonce.CopyTo(span);
        span = span[nonce.Length..];
        fpPhone.CopyTo(span);
        span = span[fpPhone.Length..];
        fpPc.CopyTo(span);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(pin), msg);
    }
}
