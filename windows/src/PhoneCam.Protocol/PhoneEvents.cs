namespace PhoneCam.Protocol;

/// <summary>Typowane zdarzenie od telefonu (PROTOCOL.md 2.11). Utworzyć przez <see cref="From"/>.</summary>
public abstract record PhoneEvent(string Name)
{
    public static PhoneEvent From(EventMessage m) => m.Event switch
    {
        "thermal" => new ThermalEvent(
            ThermalStatusExtensions.Parse(m.Status), m.BatteryTempC, m.Action ?? "none", m.Message),
        "params_changed" => new ParamsChangedEvent(m.Params ?? StreamParams.Empty, m.Reason ?? ""),
        "camera_error" => new CameraErrorEvent(
            ProtocolErrorCodes.Parse(m.Code), m.Code ?? "", m.Message, m.Recoverable ?? false),
        "stream_state" => new StreamStateEvent(m.State ?? ""),
        "battery" => new BatteryEvent(m.Level ?? -1, m.Charging ?? false, m.TempC),
        "screen" => new ScreenEvent(m.State ?? ""),
        "pairing_pin_changed" => new PairingPinChangedEvent(),
        _ => new UnknownPhoneEvent(m.Event),
    };
}

public enum ThermalStatus { None, Light, Moderate, Severe, Critical, Emergency, Shutdown, Unknown }

public static class ThermalStatusExtensions
{
    public static ThermalStatus Parse(string? s) => s switch
    {
        "none" => ThermalStatus.None,
        "light" => ThermalStatus.Light,
        "moderate" => ThermalStatus.Moderate,
        "severe" => ThermalStatus.Severe,
        "critical" => ThermalStatus.Critical,
        "emergency" => ThermalStatus.Emergency,
        "shutdown" => ThermalStatus.Shutdown,
        _ => ThermalStatus.Unknown,
    };

    public static string Label(this ThermalStatus s) => s switch
    {
        ThermalStatus.None => "normalna",
        ThermalStatus.Light => "lekko podwyższona",
        ThermalStatus.Moderate => "podwyższona",
        ThermalStatus.Severe => "wysoka",
        ThermalStatus.Critical => "krytyczna",
        ThermalStatus.Emergency => "alarmowa",
        ThermalStatus.Shutdown => "grozi wyłączeniem",
        _ => "nieznana",
    };
}

/// <summary>Stan termiczny telefonu. <paramref name="Action"/>: "none", "reduced", "restored".</summary>
public sealed record ThermalEvent(ThermalStatus Status, double? BatteryTempC, string Action, string? Message) : PhoneEvent("thermal")
{
    /// <summary>True, gdy warto pokazać powiadomienie (moderate i wyżej albo zmiana parametrów).</summary>
    public bool IsWarning => Status is >= ThermalStatus.Moderate and < ThermalStatus.Unknown || Action == "reduced";

    /// <summary>Tekst do powiadomienia po polsku.</summary>
    public string DisplayText => !string.IsNullOrWhiteSpace(Message)
        ? Message!
        : Action switch
        {
            "reduced" => $"Telefon się nagrzewa (temperatura {Status.Label()}). Obniżono jakość strumienia.",
            "restored" => "Temperatura telefonu wróciła do normy. Przywrócono parametry strumienia.",
            _ => $"Temperatura telefonu: {Status.Label()}.",
        };
}

/// <summary>Telefon sam zmienił parametry. <paramref name="Reason"/>: thermal, battery_saver, camera_fallback, user_phone.</summary>
public sealed record ParamsChangedEvent(StreamParams Params, string Reason) : PhoneEvent("params_changed");

/// <summary>Błąd kamery. <paramref name="RawCode"/> – kod z telefonu.</summary>
public sealed record CameraErrorEvent(ProtocolErrorCode Code, string RawCode, string? Message, bool Recoverable) : PhoneEvent("camera_error")
{
    public string DisplayText => !string.IsNullOrWhiteSpace(Message) ? Message! : ProtocolErrorCodes.DefaultMessage(Code);
}

/// <summary>Stan strumienia: starting, streaming, paused, stopped.</summary>
public sealed record StreamStateEvent(string State) : PhoneEvent("stream_state");

/// <summary>Bateria (co 30 s). <paramref name="Level"/> 0-100, -1 gdy nieznany.</summary>
public sealed record BatteryEvent(int Level, bool Charging, double? TempC) : PhoneEvent("battery");

/// <summary>Stan ekranu telefonu: on, off, blackout.</summary>
public sealed record ScreenEvent(string State) : PhoneEvent("screen");

public sealed record PairingPinChangedEvent() : PhoneEvent("pairing_pin_changed");

/// <summary>Zdarzenie nieznane tej wersji aplikacji (ignorować).</summary>
public sealed record UnknownPhoneEvent(string RawName) : PhoneEvent(RawName);
