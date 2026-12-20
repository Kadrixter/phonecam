namespace PhoneCam.Core.Connection;

public enum AdbDeviceState
{
    Device,
    Unauthorized,
    Offline,
    Authorizing,
    Connecting,
    NoPermissions,
    Recovery,
    Sideload,
    Bootloader,
    Other,
}

/// <summary>Urządzenie z <c>adb devices -l</c>.</summary>
public sealed record AdbDevice
{
    public string Serial { get; init; } = "";
    public AdbDeviceState State { get; init; }
    /// <summary>Stan dokładnie tak, jak wypisał adb.</summary>
    public string RawState { get; init; } = "";
    public string? Model { get; init; }
    public string? Product { get; init; }
    public string? DeviceName { get; init; }
    public string? TransportId { get; init; }
    public string? Usb { get; init; }

    /// <summary>Gotowe do użycia (stan "device").</summary>
    public bool IsReady => State == AdbDeviceState.Device;

    /// <summary>Połączenie adb przez sieć (adb connect / bezprzewodowe debugowanie), a nie kabel.</summary>
    public bool IsNetwork => Serial.Contains(':') || Serial.Contains("._adb-tls-connect.");

    /// <summary>Nazwa do listy w UI, np. "Pixel 8 (1A2B3C)".</summary>
    public string DisplayName => string.IsNullOrEmpty(Model) ? Serial : $"{Model} ({Serial})";

    /// <summary>Opis stanu po polsku (pusty, gdy urządzenie jest gotowe).</summary>
    public string StatusMessage => State switch
    {
        AdbDeviceState.Device => "",
        AdbDeviceState.Unauthorized => ErrorMessages.DeviceUnauthorized,
        AdbDeviceState.Authorizing => "Telefon czeka na autoryzację debugowania USB – potwierdź na ekranie telefonu.",
        AdbDeviceState.Offline => ErrorMessages.DeviceOffline,
        AdbDeviceState.Connecting => "Trwa łączenie z telefonem przez adb...",
        AdbDeviceState.NoPermissions => "Brak uprawnień do urządzenia USB. Zainstaluj sterownik USB producenta telefonu.",
        AdbDeviceState.Recovery => "Telefon jest w trybie recovery. Uruchom go normalnie.",
        AdbDeviceState.Sideload => "Telefon jest w trybie sideload. Uruchom go normalnie.",
        AdbDeviceState.Bootloader => "Telefon jest w trybie bootloadera. Uruchom go normalnie.",
        _ => $"Nieobsługiwany stan urządzenia: {RawState}.",
    };
}

/// <summary>Parser wyjścia <c>adb devices -l</c>.</summary>
public static class AdbDeviceListParser
{
    public static IReadOnlyList<AdbDevice> Parse(string output)
    {
        var list = new List<AdbDevice>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.Ordinal) || line.StartsWith('*')
                || line.StartsWith("adb ", StringComparison.Ordinal))
                continue;

            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            string serial = tokens[0];

            string rawState;
            int propsStart;
            // "no permissions (...)" zawiera spacje i nawiasy – reszta linii to opis.
            if (tokens[1] == "no" && tokens.Length > 2 && tokens[2].StartsWith("permissions", StringComparison.Ordinal))
            {
                rawState = "no permissions";
                propsStart = tokens.Length;
            }
            else
            {
                rawState = tokens[1];
                propsStart = 2;
            }

            var props = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = propsStart; i < tokens.Length; i++)
            {
                int c = tokens[i].IndexOf(':');
                if (c > 0) props[tokens[i][..c]] = tokens[i][(c + 1)..];
            }

            list.Add(new AdbDevice
            {
                Serial = serial,
                RawState = rawState,
                State = ParseState(rawState),
                Model = props.TryGetValue("model", out var m) ? m.Replace('_', ' ') : null,
                Product = props.GetValueOrDefault("product"),
                DeviceName = props.GetValueOrDefault("device"),
                TransportId = props.GetValueOrDefault("transport_id"),
                Usb = props.GetValueOrDefault("usb"),
            });
        }
        return list;
    }

    public static AdbDeviceState ParseState(string s) => s switch
    {
        "device" => AdbDeviceState.Device,
        "unauthorized" => AdbDeviceState.Unauthorized,
        "offline" => AdbDeviceState.Offline,
        "authorizing" => AdbDeviceState.Authorizing,
        "connecting" => AdbDeviceState.Connecting,
        "no permissions" => AdbDeviceState.NoPermissions,
        "recovery" => AdbDeviceState.Recovery,
        "sideload" => AdbDeviceState.Sideload,
        "bootloader" => AdbDeviceState.Bootloader,
        _ => AdbDeviceState.Other,
    };
}
