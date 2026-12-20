using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

public enum TransportKind { Usb, Lan }

/// <summary>Dokąd i jak łączy się sesja.</summary>
public sealed record ConnectionTarget
{
    public TransportKind Transport { get; init; }
    public string Host { get; init; } = "127.0.0.1";
    public int ControlPort { get; init; }
    public int VideoPort { get; init; }
    /// <summary>TLS + parowanie (LAN zawsze, USB z opcją "szyfruj też przez USB").</summary>
    public bool UseTls { get; init; }
    /// <summary>Numer seryjny adb (tylko USB).</summary>
    public string? UsbSerial { get; init; }
    /// <summary>Oczekiwany id telefonu (jeśli znany – np. z discovery albo poprzedniej sesji).</summary>
    public string? ExpectedPhoneId { get; init; }

    public override string ToString() => Transport == TransportKind.Usb
        ? $"USB {UsbSerial} (127.0.0.1:{ControlPort}/{VideoPort}{(UseTls ? ", TLS" : "")})"
        : $"LAN {Host}:{ControlPort}/{VideoPort}";
}

/// <summary>Dane do okna "Podaj PIN".</summary>
public sealed record PairingPrompt
{
    public string PhoneName { get; init; } = "";
    public string PhoneModel { get; init; } = "";
    public string PhoneId { get; init; } = "";
    /// <summary>Odcisk certyfikatu telefonu w formie "AB:CD:..." (do porównania z ekranem telefonu, jeśli pokazuje).</summary>
    public string PhoneFingerprint { get; init; } = "";
    /// <summary>Numer próby, od 1.</summary>
    public int Attempt { get; init; } = 1;
    /// <summary>Komunikat poprzedniej nieudanej próby (np. "Nieprawidłowy PIN..."), null przy pierwszej.</summary>
    public string? ErrorMessage { get; init; }
}

public enum SessionCloseReason
{
    /// <summary>Rozłączenie na żądanie (DisconnectAsync/ByeAsync/Dispose).</summary>
    Local,
    /// <summary>Telefon wysłał bye (powód w <see cref="SessionClosedInfo.PhoneReason"/>).</summary>
    PhoneBye,
    /// <summary>5 s bez danych.</summary>
    Timeout,
    /// <summary>Gniazdo zamknięte/zerwane.</summary>
    ConnectionLost,
    /// <summary>Błędne dane od telefonu.</summary>
    ProtocolError,
    /// <summary>PC odwołał parowanie (unpair).</summary>
    Unpaired,
}

/// <summary>Informacja o zamknięciu sesji.</summary>
public sealed record SessionClosedInfo(SessionCloseReason Reason, string Message, string? PhoneReason = null)
{
    /// <summary>Czy po takim zamknięciu warto automatycznie łączyć ponownie.</summary>
    public bool ShouldReconnect => Reason switch
    {
        SessionCloseReason.Local or SessionCloseReason.Unpaired => false,
        SessionCloseReason.PhoneBye => PhoneReason is not (ByeReasons.Replaced or ByeReasons.Unpaired),
        _ => true,
    };
}

/// <summary>Wynik set_params.</summary>
public sealed record SetParamsResult(StreamParams Applied, bool Reconfigured, IReadOnlyList<string> Warnings);

/// <summary>Migawka statystyk sesji (liczone co sekundę).</summary>
public sealed record SessionStats
{
    public long VideoBytesTotal { get; init; }
    public long VideoPacketsTotal { get; init; }
    public long KeyframesTotal { get; init; }
    public long AudioPacketsTotal { get; init; }
    /// <summary>Bajty/s na kanale wideo (wideo + audio + nagłówki) w ostatniej sekundzie.</summary>
    public long VideoBytesPerSecond { get; init; }
    /// <summary>Pakiety wideo w ostatniej sekundzie (≈ FPS odbioru).</summary>
    public double VideoPacketsPerSecond { get; init; }
    /// <summary>RTT ostatniego ping/pong w ms, -1 gdy brak.</summary>
    public double LastRttMs { get; init; } = -1;
    public double MinRttMs { get; init; } = -1;
    /// <summary>Średnie opóźnienie od naświetlenia klatki do odebrania przez PC (ms) w ostatniej sekundzie, -1 gdy brak synchronizacji.</summary>
    public double FrameLatencyMs { get; init; } = -1;
    /// <summary>Bajty czekające w buforze odbiorczym gniazda wideo (wskaźnik kolejki dla adaptacyjnego bitrate).</summary>
    public int ReceiveQueueBytes { get; init; }
    /// <summary>Ping-i bez odpowiedzi w ostatniej sekundzie (TCP nie gubi pakietów – to wskaźnik zatoru).</summary>
    public int MissedPongs { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
}
