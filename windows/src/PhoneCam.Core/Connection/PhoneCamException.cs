using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>Rodzaj błędu połączenia – do decyzji w UI i w auto-reconnect.</summary>
public enum ErrorKind
{
    Unknown,
    AdbNotFound,
    AdbFailed,
    NoDevices,
    DeviceNotFound,
    DeviceUnauthorized,
    DeviceOffline,
    ConnectionRefused,
    AppNotRunning,
    Timeout,
    NetworkError,
    PairingRequired,
    PairingCancelled,
    PinInvalid,
    PinLocked,
    ServerProofInvalid,
    CertificateChanged,
    /// <summary>Telefon ufa temu PC, ale PC nie ma telefonu na liście – stare parowanie odwołane, potrzebny PIN.</summary>
    TrustRevoked,
    /// <summary>Pod adresem odpowiada inny telefon niż oczekiwany.</summary>
    WrongPhone,
    Busy,
    VersionUnsupported,
    ProtocolError,
    PhoneError,
    SessionClosed,
    Cancelled,
}

/// <summary>
/// Błąd PhoneCam z komunikatem po polsku gotowym do pokazania użytkownikowi (<see cref="UserMessage"/>).
/// Wszystkie operacje Core rzucają wyłącznie tym typem (i pochodnymi).
/// </summary>
public class PhoneCamException : Exception
{
    public PhoneCamException(ErrorKind kind, string userMessage, Exception? inner = null)
        : base(userMessage, inner)
    {
        Kind = kind;
        UserMessage = userMessage;
    }

    public ErrorKind Kind { get; }
    public string UserMessage { get; }

    /// <summary>True, gdy ponawianie połączenia ma sens (np. sieć, timeout, telefon chwilowo niedostępny).</summary>
    public bool IsTransient => Kind is ErrorKind.ConnectionRefused or ErrorKind.AppNotRunning or ErrorKind.Timeout
        or ErrorKind.NetworkError or ErrorKind.SessionClosed or ErrorKind.DeviceNotFound or ErrorKind.DeviceOffline
        or ErrorKind.NoDevices or ErrorKind.Busy or ErrorKind.PhoneError or ErrorKind.ProtocolError;
}

/// <summary>Błąd zgłoszony przez telefon wiadomością <c>error</c> (kod z PROTOCOL.md 2.2).</summary>
public sealed class PhoneCamProtocolException : PhoneCamException
{
    public PhoneCamProtocolException(ProtocolErrorCode code, string rawCode, string? phoneMessage, string? param)
        : base(KindFor(code), BuildMessage(code, phoneMessage))
    {
        Code = code;
        RawCode = rawCode;
        PhoneMessage = phoneMessage;
        Param = param;
    }

    public ProtocolErrorCode Code { get; }
    public string RawCode { get; }
    /// <summary>Komunikat przysłany przez telefon (może być null).</summary>
    public string? PhoneMessage { get; }
    /// <summary>Nazwa parametru przy unsupported_param.</summary>
    public string? Param { get; }

    internal static PhoneCamProtocolException From(ErrorMessage e) =>
        new(ProtocolErrorCodes.Parse(e.Code), e.Code, e.Message, e.Param);

    private static ErrorKind KindFor(ProtocolErrorCode code) => code switch
    {
        ProtocolErrorCode.PinInvalid => ErrorKind.PinInvalid,
        ProtocolErrorCode.PinLocked => ErrorKind.PinLocked,
        ProtocolErrorCode.Busy => ErrorKind.Busy,
        ProtocolErrorCode.VersionUnsupported => ErrorKind.VersionUnsupported,
        ProtocolErrorCode.PairingRequired => ErrorKind.PairingRequired,
        ProtocolErrorCode.BadRequest or ProtocolErrorCode.UnknownType or ProtocolErrorCode.NotAuthenticated => ErrorKind.ProtocolError,
        _ => ErrorKind.PhoneError,
    };

    private static string BuildMessage(ProtocolErrorCode code, string? phoneMessage)
    {
        // Przy tych kodach nasz komunikat mówi więcej niż techniczny tekst z telefonu.
        if (code is ProtocolErrorCode.PinInvalid or ProtocolErrorCode.PinLocked or ProtocolErrorCode.Busy
            or ProtocolErrorCode.VersionUnsupported || string.IsNullOrWhiteSpace(phoneMessage))
            return ProtocolErrorCodes.DefaultMessage(code);
        return phoneMessage!;
    }
}

/// <summary>Polskie komunikaty dla typowych błędów połączenia.</summary>
public static class ErrorMessages
{
    public const string AdbNotFound = "Nie znaleziono programu adb.exe (platform-tools). Zainstaluj aplikację ponownie.";
    public const string NoDevices = "Nie wykryto żadnego telefonu przez USB. Podłącz telefon kablem i włącz debugowanie USB w opcjach programisty.";
    public const string DeviceUnauthorized = "Zatwierdź debugowanie USB na telefonie (okno „Zezwolić na debugowanie USB?”) i zaznacz „Zawsze zezwalaj z tego komputera”.";
    public const string DeviceOffline = "Telefon jest w stanie offline. Odłącz i podłącz kabel ponownie albo zrestartuj telefon.";
    public const string ConnectionRefused = "Telefon odrzucił połączenie. Upewnij się, że aplikacja PhoneCam na telefonie jest uruchomiona, a usługa przesyłania obrazu włączona.";
    public const string AppNotRunning = "Aplikacja PhoneCam na telefonie nie jest uruchomiona albo usługa przesyłania obrazu jest zatrzymana. Otwórz aplikację na telefonie.";
    public const string Timeout = "Telefon nie odpowiada (przekroczony czas oczekiwania). Sprawdź, czy telefon i komputer są w tej samej sieci.";
    public const string RequestTimeout = "Telefon nie odpowiedział na polecenie w wyznaczonym czasie.";
    public const string NetworkError = "Błąd sieci – połączenie z telefonem zostało przerwane.";
    public const string HostUnreachable = "Nie można połączyć się z telefonem pod tym adresem. Sprawdź adres IP i czy oba urządzenia są w tej samej sieci.";
    public const string PairingRequired = "Telefon wymaga sparowania PIN-em.";
    public const string PairingCancelled = "Parowanie anulowane.";
    public const string ServerProofInvalid = "Telefon nie potwierdził znajomości PIN-u. Połączenie przerwano, bo ktoś może podszywać się pod telefon (atak MITM).";
    public const string CertificateChanged = "Certyfikat telefonu jest inny niż zapisany przy parowaniu. Telefon mógł zostać przeinstalowany albo ktoś się pod niego podszywa. Jeśli to Twój telefon i aplikacja była przeinstalowana, usuń go z listy zaufanych i sparuj ponownie.";
    public const string SessionClosed = "Połączenie z telefonem zostało zamknięte.";
    public const string Cancelled = "Operacja anulowana.";
    public const string TrustRevoked = "Ten telefon nie jest na liście zaufanych urządzeń komputera. Stare parowanie zostało odwołane – połącz się ponownie i wpisz PIN z ekranu telefonu.";
    public const string WrongPhone = "Pod tym adresem odpowiada inny telefon niż oczekiwany.";
    public const string TlsFailed = "Nie udało się nawiązać szyfrowanego połączenia z telefonem (TLS). Sprawdź, czy aplikacja na telefonie jest aktualna.";
    public const string PhoneClosedConnection = "Telefon zamknął połączenie.";
    public const string InvalidPinFormat = "PIN musi mieć 6 cyfr.";

    public static string DeviceNotFound(string serial) => $"Telefon {serial} nie jest podłączony przez USB.";
}
