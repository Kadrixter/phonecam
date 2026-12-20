namespace PhoneCam.Protocol;

/// <summary>Kody błędów z wiadomości <c>error</c> (PROTOCOL.md 2.2).</summary>
public enum ProtocolErrorCode
{
    Unknown,
    BadRequest,
    UnknownType,
    VersionUnsupported,
    PairingRequired,
    PinInvalid,
    PinLocked,
    NotAuthenticated,
    Busy,
    UnsupportedParam,
    CameraInUse,
    CameraDisabled,
    CameraError,
    EncoderError,
    Internal,
}

public static class ProtocolErrorCodes
{
    private static readonly Dictionary<string, ProtocolErrorCode> FromWireMap = new()
    {
        ["bad_request"] = ProtocolErrorCode.BadRequest,
        ["unknown_type"] = ProtocolErrorCode.UnknownType,
        ["version_unsupported"] = ProtocolErrorCode.VersionUnsupported,
        ["pairing_required"] = ProtocolErrorCode.PairingRequired,
        ["pin_invalid"] = ProtocolErrorCode.PinInvalid,
        ["pin_locked"] = ProtocolErrorCode.PinLocked,
        ["not_authenticated"] = ProtocolErrorCode.NotAuthenticated,
        ["busy"] = ProtocolErrorCode.Busy,
        ["unsupported_param"] = ProtocolErrorCode.UnsupportedParam,
        ["camera_in_use"] = ProtocolErrorCode.CameraInUse,
        ["camera_disabled"] = ProtocolErrorCode.CameraDisabled,
        ["camera_error"] = ProtocolErrorCode.CameraError,
        ["encoder_error"] = ProtocolErrorCode.EncoderError,
        ["internal"] = ProtocolErrorCode.Internal,
    };

    public static ProtocolErrorCode Parse(string? code) =>
        code != null && FromWireMap.TryGetValue(code, out var c) ? c : ProtocolErrorCode.Unknown;

    public static string ToWire(ProtocolErrorCode code) =>
        FromWireMap.FirstOrDefault(kv => kv.Value == code).Key ?? "internal";

    /// <summary>
    /// Domyślny polski komunikat dla kodu. Telefon zwykle przysyła własny (też po polsku) –
    /// wtedy ten jest tylko zapasowy.
    /// </summary>
    public static string DefaultMessage(ProtocolErrorCode code) => code switch
    {
        ProtocolErrorCode.BadRequest => "Telefon odrzucił nieprawidłowe żądanie.",
        ProtocolErrorCode.UnknownType => "Telefon nie obsługuje tego polecenia (zaktualizuj aplikację na telefonie).",
        ProtocolErrorCode.VersionUnsupported => "Wersje aplikacji na telefonie i komputerze są niezgodne. Zaktualizuj obie aplikacje.",
        ProtocolErrorCode.PairingRequired => "Telefon wymaga sparowania PIN-em.",
        ProtocolErrorCode.PinInvalid => "Nieprawidłowy PIN. Sprawdź PIN widoczny na ekranie telefonu.",
        ProtocolErrorCode.PinLocked => "Za dużo błędnych prób PIN-u. Telefon wylosował nowy PIN – odczekaj 30 sekund i spróbuj ponownie.",
        ProtocolErrorCode.NotAuthenticated => "Połączenie nie zostało uwierzytelnione.",
        ProtocolErrorCode.Busy => "Telefon jest już połączony z innym komputerem.",
        ProtocolErrorCode.UnsupportedParam => "Ta kamera nie obsługuje wybranego ustawienia.",
        ProtocolErrorCode.CameraInUse => "Kamera jest zajęta przez inną aplikację na telefonie.",
        ProtocolErrorCode.CameraDisabled => "Kamera jest zablokowana na telefonie (np. przez zasady urządzenia).",
        ProtocolErrorCode.CameraError => "Błąd kamery na telefonie.",
        ProtocolErrorCode.EncoderError => "Błąd kodera wideo na telefonie.",
        ProtocolErrorCode.Internal => "Wewnętrzny błąd aplikacji na telefonie.",
        _ => "Nieznany błąd telefonu.",
    };
}
