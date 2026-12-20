using System.Security.Cryptography;
using System.Text;

namespace PhoneCam.Outputs.Rtsp;

public enum RtspAuthMode
{
    /// <summary>Bez uwierzytelnienia.</summary>
    None,
    /// <summary>Basic (login i hasło przesyłane jawnie w base64 – tylko w zaufanej sieci).</summary>
    Basic,
    /// <summary>Digest MD5 (RFC 2617) – hasło nie jest przesyłane jawnie.</summary>
    Digest,
}

/// <summary>Uwierzytelnianie RTSP: Basic albo Digest (MD5, z qop=auth i bez).</summary>
public sealed class RtspAuthenticator
{
    public const string Realm = "PhoneCam";
    private static readonly TimeSpan NonceLifetime = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _nonces = new();
    private readonly string _user;
    private readonly string _password;

    public RtspAuthenticator(RtspAuthMode mode, string user, string password)
    {
        Mode = mode;
        _user = user;
        _password = password;
    }

    public RtspAuthMode Mode { get; }

    /// <summary>Wartość nagłówka WWW-Authenticate dla odpowiedzi 401.</summary>
    public string CreateChallenge()
    {
        if (Mode == RtspAuthMode.Basic) return $"Basic realm=\"{Realm}\"";
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var old in _nonces.Where(kv => now - kv.Value > NonceLifetime).Select(kv => kv.Key).ToList())
                _nonces.Remove(old);
            if (_nonces.Count > 1000) _nonces.Clear();
            _nonces[nonce] = now;
        }
        return $"Digest realm=\"{Realm}\", nonce=\"{nonce}\", algorithm=MD5, qop=\"auth\"";
    }

    /// <summary>Sprawdza nagłówek Authorization dla danej metody.</summary>
    public bool Verify(string method, string? authorization)
    {
        if (Mode == RtspAuthMode.None) return true;
        if (string.IsNullOrWhiteSpace(authorization)) return false;
        authorization = authorization.Trim();
        if (Mode == RtspAuthMode.Basic)
        {
            if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
            string decoded;
            try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim())); }
            catch (FormatException) { return false; }
            return FixedEquals(decoded, _user + ":" + _password);
        }

        if (!authorization.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)) return false;
        var p = ParseParams(authorization[7..]);
        if (!p.TryGetValue("username", out var user) || !p.TryGetValue("nonce", out var nonce)
            || !p.TryGetValue("uri", out var uri) || !p.TryGetValue("response", out var response))
            return false;
        if (p.TryGetValue("realm", out var realm) && realm != Realm) return false;
        lock (_gate)
        {
            if (!_nonces.TryGetValue(nonce, out var issued) || DateTime.UtcNow - issued > NonceLifetime) return false;
        }
        if (!FixedEquals(user, _user)) return false;
        string ha1 = Md5($"{_user}:{Realm}:{_password}");
        string ha2 = Md5($"{method}:{uri}");
        string expected = p.TryGetValue("qop", out var qop) && qop.Equals("auth", StringComparison.OrdinalIgnoreCase)
            ? Md5($"{ha1}:{nonce}:{p.GetValueOrDefault("nc", "")}:{p.GetValueOrDefault("cnonce", "")}:{qop}:{ha2}")
            : Md5($"{ha1}:{nonce}:{ha2}");
        return FixedEquals(expected, response.ToLowerInvariant());
    }

    /// <summary>Parsuje listę par klucz=wartość (wartości mogą być w cudzysłowach z przecinkami w środku).</summary>
    internal static Dictionary<string, string> ParseParams(string s)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (s[i] == ',' || char.IsWhiteSpace(s[i]))) i++;
            int keyStart = i;
            while (i < s.Length && s[i] != '=' && s[i] != ',') i++;
            var key = s[keyStart..i].Trim();
            if (i >= s.Length || s[i] != '=') { if (key.Length > 0) result[key] = ""; continue; }
            i++;
            string value;
            if (i < s.Length && s[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) i++;
                    sb.Append(s[i++]);
                }
                i++;
                value = sb.ToString();
            }
            else
            {
                int vs = i;
                while (i < s.Length && s[i] != ',') i++;
                value = s[vs..i].Trim();
            }
            if (key.Length > 0) result[key] = value;
        }
        return result;
    }

    internal static string Md5(string s) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
