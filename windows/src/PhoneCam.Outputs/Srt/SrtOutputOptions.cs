using System.Globalization;
using PhoneCam.Outputs.Common;

namespace PhoneCam.Outputs.Srt;

public enum SrtMode
{
    /// <summary>PhoneCam łączy się z odbiorcą (np. serwerem/OBS w trybie listener).</summary>
    Caller,
    /// <summary>PhoneCam czeka na połączenie odbiorcy (np. OBS/VLC jako caller).</summary>
    Listener,
}

/// <summary>Ustawienia wyjścia SRT (MPEG-TS po SRT, tryb live).</summary>
public sealed record SrtOutputOptions
{
    public SrtMode Mode { get; init; } = SrtMode.Listener;

    /// <summary>Caller: adres odbiorcy (wymagany). Listener: adres do nasłuchu (puste = wszystkie interfejsy).</summary>
    public string Host { get; init; } = "";

    public int Port { get; init; } = 9000;

    /// <summary>Opóźnienie SRT (bufor na retransmisje) w ms. Typowo 120 ms w LAN, 2–4× RTT w internecie.</summary>
    public int LatencyMs { get; init; } = 120;

    /// <summary>Hasło szyfrowania AES (10–79 znaków) albo puste – bez szyfrowania.</summary>
    public string Passphrase { get; init; } = "";

    /// <summary>Długość klucza AES w bajtach: 16, 24 albo 32 (używana tylko z hasłem).</summary>
    public int KeyLength { get; init; } = 16;

    /// <summary>Opcjonalny streamid (np. dla serwerów SRT rozróżniających strumienie).</summary>
    public string StreamId { get; init; } = "";

    /// <summary>Czy dołączać dźwięk z telefonu (AAC), gdy jest dostępny.</summary>
    public bool IncludeAudio { get; init; } = true;

    /// <summary>Odstęp między próbami połączenia w trybie caller (ms).</summary>
    public int ReconnectDelayMs { get; init; } = 3000;

    /// <summary>Zwraca opis błędu po polsku albo null, gdy ustawienia są poprawne.</summary>
    public string? Validate()
    {
        if (Port is < 1 or > 65535) return "Port SRT musi być z zakresu 1–65535.";
        if (Mode == SrtMode.Caller && string.IsNullOrWhiteSpace(Host)) return "Podaj adres odbiorcy SRT (tryb caller).";
        if (Host.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '&' or '@'))
            return "Adres SRT zawiera niedozwolone znaki.";
        if (LatencyMs is < 20 or > 8000) return "Opóźnienie SRT musi być z zakresu 20–8000 ms.";
        if (!string.IsNullOrEmpty(Passphrase))
        {
            if (Passphrase.Length is < 10 or > 79) return "Hasło SRT musi mieć od 10 do 79 znaków.";
            if (KeyLength is not (16 or 24 or 32)) return "Długość klucza SRT musi wynosić 16, 24 albo 32 bajty.";
        }
        if (StreamId.Length > 512) return "streamid SRT może mieć najwyżej 512 znaków.";
        if (ReconnectDelayMs is < 500 or > 60000) return "Odstęp ponawiania SRT musi być z zakresu 0,5–60 s.";
        return null;
    }

    /// <summary>Adres URL dla libsrt (parametry idą osobno jako opcje AVIO).</summary>
    internal string BuildUrl()
    {
        string host = string.IsNullOrWhiteSpace(Host) ? (Mode == SrtMode.Listener ? "0.0.0.0" : "127.0.0.1") : Host.Trim();
        if (host.Contains(':') && !host.StartsWith('[')) host = "[" + host + "]";
        return $"srt://{host}:{Port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>Opcje protokołu srt w FFmpeg (latency w µs!).</summary>
    internal Dictionary<string, string> BuildAvOptions()
    {
        var o = new Dictionary<string, string>
        {
            ["mode"] = Mode == SrtMode.Listener ? "listener" : "caller",
            ["transtype"] = "live",
            ["latency"] = (LatencyMs * 1000L).ToString(CultureInfo.InvariantCulture),
            ["payload_size"] = "1316",
        };
        if (!string.IsNullOrEmpty(Passphrase))
        {
            o["passphrase"] = Passphrase;
            o["pbkeylen"] = KeyLength.ToString(CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrEmpty(StreamId)) o["streamid"] = StreamId;
        return o;
    }

    /// <summary>Adresy, pod którymi odbiorca może się połączyć (tryb listener) albo adres docelowy (caller).</summary>
    public IReadOnlyList<string> GetReceiverUrls()
    {
        var suffix = string.IsNullOrEmpty(StreamId) ? "" : "&streamid=" + Uri.EscapeDataString(StreamId);
        if (Mode == SrtMode.Caller)
            return new[] { $"srt://{Host.Trim()}:{Port}?mode=listener{suffix}" };
        var hosts = string.IsNullOrWhiteSpace(Host) || Host.Trim() == "0.0.0.0"
            ? NetworkAddresses.GetIPv4Addresses().Select(a => a.ToString())
            : new[] { Host.Trim() };
        return hosts.Select(h => $"srt://{h}:{Port}?mode=caller{suffix}").ToList();
    }
}
