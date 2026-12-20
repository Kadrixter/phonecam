using System.Globalization;
using System.Text;

namespace PhoneCam.Outputs.Rtsp;

public enum RtspParseResult { Ok, Incomplete, Invalid }

/// <summary>Żądanie RTSP (linia żądania, nagłówki, opcjonalne ciało).</summary>
public sealed class RtspRequest
{
    /// <summary>Maksymalny rozmiar części nagłówkowej – większe żądanie jest odrzucane.</summary>
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 64 * 1024;

    private readonly Dictionary<string, string> _headers;

    private RtspRequest(string method, string uri, string version, Dictionary<string, string> headers, byte[] body)
    {
        Method = method;
        Uri = uri;
        Version = version;
        _headers = headers;
        Body = body;
    }

    public string Method { get; }
    public string Uri { get; }
    public string Version { get; }
    public byte[] Body { get; }
    public IReadOnlyDictionary<string, string> Headers => _headers;

    public string? GetHeader(string name) => _headers.TryGetValue(name, out var v) ? v : null;

    /// <summary>CSeq albo -1, gdy brak/niepoprawny.</summary>
    public int CSeq => int.TryParse(GetHeader("CSeq"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : -1;

    /// <summary>Identyfikator sesji z nagłówka Session (bez parametrów typu ;timeout=).</summary>
    public string? SessionId
    {
        get
        {
            var s = GetHeader("Session");
            if (string.IsNullOrWhiteSpace(s)) return null;
            int semi = s.IndexOf(';');
            return (semi >= 0 ? s[..semi] : s).Trim();
        }
    }

    /// <summary>
    /// Parsuje jedno żądanie z początku bufora. <paramref name="consumed"/> = liczba bajtów żądania
    /// (nagłówki + ciało), gdy wynik to <see cref="RtspParseResult.Ok"/>.
    /// </summary>
    public static RtspParseResult TryParse(ReadOnlySpan<byte> data, out RtspRequest? request, out int consumed)
    {
        request = null;
        consumed = 0;
        int end = data.IndexOf("\r\n\r\n"u8);
        int sepLen = 4;
        if (end < 0)
        {
            // Część klientów wysyła same \n.
            end = data.IndexOf("\n\n"u8);
            sepLen = 2;
        }
        if (end < 0) return data.Length > MaxHeaderBytes ? RtspParseResult.Invalid : RtspParseResult.Incomplete;
        if (end > MaxHeaderBytes) return RtspParseResult.Invalid;

        string head;
        try { head = Encoding.UTF8.GetString(data[..end]); }
        catch (ArgumentException) { return RtspParseResult.Invalid; }
        var lines = head.Split('\n');
        var first = lines[0].TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (first.Length != 3 || !first[2].StartsWith("RTSP/", StringComparison.Ordinal)) return RtspParseResult.Invalid;
        foreach (char c in first[0])
            if (c is not ((>= 'A' and <= 'Z') or '_')) return RtspParseResult.Invalid;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) return RtspParseResult.Invalid;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
        }

        int bodyLen = 0;
        if (headers.TryGetValue("Content-Length", out var cl))
        {
            if (!int.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out bodyLen) || bodyLen > MaxBodyBytes)
                return RtspParseResult.Invalid;
        }
        int total = end + sepLen + bodyLen;
        if (data.Length < total) return RtspParseResult.Incomplete;
        var body = data.Slice(end + sepLen, bodyLen).ToArray();
        request = new RtspRequest(first[0], first[1], first[2], headers, body);
        consumed = total;
        return RtspParseResult.Ok;
    }
}

/// <summary>Odpowiedź RTSP/1.0.</summary>
public sealed class RtspResponse
{
    private readonly List<KeyValuePair<string, string>> _headers = new();

    public RtspResponse(int code) { Code = code; }

    public int Code { get; }
    public string? ContentType { get; set; }
    public byte[]? Body { get; set; }

    public RtspResponse With(string name, string value)
    {
        _headers.Add(new(name, value));
        return this;
    }

    public static string Reason(int code) => code switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        453 => "Not Enough Bandwidth",
        454 => "Session Not Found",
        455 => "Method Not Valid in This State",
        459 => "Aggregate Operation Not Allowed",
        461 => "Unsupported Transport",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        505 => "RTSP Version Not Supported",
        551 => "Option not supported",
        _ => "Unknown",
    };

    public byte[] ToBytes(int cseq)
    {
        var sb = new StringBuilder();
        sb.Append("RTSP/1.0 ").Append(Code.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(Code)).Append("\r\n");
        if (cseq >= 0) sb.Append("CSeq: ").Append(cseq.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Server: PhoneCam\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (var h in _headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
        int bodyLen = Body?.Length ?? 0;
        if (bodyLen > 0)
        {
            if (ContentType != null) sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(bodyLen.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        sb.Append("\r\n");
        var head = Encoding.UTF8.GetBytes(sb.ToString());
        if (bodyLen == 0) return head;
        var all = new byte[head.Length + bodyLen];
        head.CopyTo(all, 0);
        Body!.CopyTo(all, head.Length);
        return all;
    }
}

/// <summary>Jedna specyfikacja z nagłówka Transport (RFC 2326 12.39).</summary>
public sealed record RtspTransportSpec(
    string Protocol,          // "RTP/AVP", "RTP/AVP/TCP", "RTP/AVP/UDP"
    bool Multicast,
    (int First, int Second)? Interleaved,
    (int First, int Second)? ClientPort,
    string Raw)
{
    public bool IsTcp => Protocol.EndsWith("/TCP", StringComparison.OrdinalIgnoreCase);
    public bool IsRtp => Protocol.StartsWith("RTP/AVP", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parsuje nagłówek Transport (lista specyfikacji rozdzielona przecinkami).</summary>
    public static List<RtspTransportSpec> ParseList(string header)
    {
        var result = new List<RtspTransportSpec>();
        foreach (var raw in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) continue;
            bool multicast = false;
            (int, int)? interleaved = null, clientPort = null;
            foreach (var p in parts.Skip(1))
            {
                int eq = p.IndexOf('=');
                var key = (eq >= 0 ? p[..eq] : p).Trim().ToLowerInvariant();
                var val = eq >= 0 ? p[(eq + 1)..].Trim() : "";
                switch (key)
                {
                    case "multicast": multicast = true; break;
                    case "interleaved": interleaved = ParseRange(val); break;
                    case "client_port": clientPort = ParseRange(val); break;
                }
            }
            result.Add(new RtspTransportSpec(parts[0], multicast, interleaved, clientPort, raw));
        }
        return result;
    }

    private static (int, int)? ParseRange(string v)
    {
        var bits = v.Split('-', StringSplitOptions.TrimEntries);
        if (!int.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)) return null;
        int b = a + 1;
        if (bits.Length > 1 && !int.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out b)) return null;
        return (a, b);
    }
}
