using PhoneCam.Outputs.Common;

namespace PhoneCam.Outputs.Rtsp;

/// <summary>Ustawienia serwera RTSP.</summary>
public sealed record RtspServerOptions
{
    /// <summary>Port TCP serwera (domyślnie 8554). 0 = dowolny wolny (testy).</summary>
    public int Port { get; init; } = 8554;

    /// <summary>Ścieżka strumienia bez ukośników, np. "phonecam" -> rtsp://ip:port/phonecam.</summary>
    public string Path { get; init; } = "phonecam";

    public RtspAuthMode AuthMode { get; init; } = RtspAuthMode.None;
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";

    /// <summary>
    /// Czy zezwalać na RTP po UDP (unicast, client_port). Gdy false, klient dostaje 461 i przechodzi
    /// na TCP interleaved. Gdy klient proponuje oba, serwer zawsze wybiera TCP interleaved.
    /// </summary>
    public bool AllowUdp { get; init; } = true;

    /// <summary>Maksymalna liczba jednoczesnych połączeń.</summary>
    public int MaxClients { get; init; } = 16;

    /// <summary>Nasłuch tylko na 127.0.0.1 (np. tylko dla OBS na tym komputerze).</summary>
    public bool LocalhostOnly { get; init; }

    /// <summary>Maksymalny rozmiar ładunku RTP.</summary>
    public int MaxRtpPayload { get; init; } = RtpPacketizer.DefaultMaxPayload;

    /// <summary>Zwraca opis błędu po polsku albo null, gdy ustawienia są poprawne.</summary>
    public string? Validate()
    {
        if (Port is < 0 or > 65535) return "Port RTSP musi być z zakresu 1–65535.";
        var p = NormalizedPath;
        if (p.Length == 0) return "Ścieżka RTSP nie może być pusta.";
        foreach (char c in p)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/'))
                return "Ścieżka RTSP może zawierać tylko litery łacińskie, cyfry oraz znaki - _ . /";
        if (AuthMode != RtspAuthMode.None)
        {
            if (string.IsNullOrWhiteSpace(Username)) return "Podaj nazwę użytkownika dla uwierzytelniania RTSP.";
            if (Username.Contains(':')) return "Nazwa użytkownika RTSP nie może zawierać dwukropka.";
            if (string.IsNullOrEmpty(Password)) return "Podaj hasło dla uwierzytelniania RTSP.";
        }
        if (MaxClients is < 1 or > 256) return "Limit klientów RTSP musi być z zakresu 1–256.";
        if (MaxRtpPayload is < 200 or > 65000) return "Rozmiar ładunku RTP musi być z zakresu 200–65000 bajtów.";
        return null;
    }

    /// <summary>Ścieżka bez ukośników na początku i końcu.</summary>
    public string NormalizedPath => (Path ?? "").Trim().Trim('/');
}

/// <summary>Jedna jednostka do wysłania (access unit wideo albo ramka audio) po pakietyzacji.</summary>
internal sealed class RtpMediaUnit : IQueuedUnit
{
    public RtpMediaUnit(int track, bool isKey, uint rtpTimestamp, long mediaUs, List<RtpChunk> chunks)
    {
        Track = track;
        IsKeyFrame = isKey;
        RtpTimestamp = rtpTimestamp;
        MediaUs = mediaUs;
        Chunks = chunks;
        foreach (var c in chunks) Size += c.Payload.Length + 16;
    }

    public int Track { get; }
    public bool IsVideo => Track == SdpBuilder.VideoTrack;
    public bool IsKeyFrame { get; }
    public uint RtpTimestamp { get; }
    public long MediaUs { get; }
    public List<RtpChunk> Chunks { get; }
    public int Size { get; }
}
