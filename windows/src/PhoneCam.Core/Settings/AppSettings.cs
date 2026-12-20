using System.Text.Json;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Settings;

/// <summary>
/// Ustawienia aplikacji zapisywane w %APPDATA%\PhoneCam\settings.json (patrz <see cref="SettingsStore"/>).
/// Wszystkie pola mają wartości domyślne; po wczytaniu zawsze wołane jest <see cref="Normalize"/>.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Aktualna wersja schematu pliku. Zmiana struktury = +1 i nowy krok w <see cref="SettingsMigrations"/>.</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public ConnectionSettings Connection { get; set; } = new();
    /// <summary>Patch ostatnich parametrów ustawionych przez użytkownika (pola null = nie ustawione).</summary>
    public StreamParams? LastParams { get; set; }
    public List<CustomPreset> CustomPresets { get; set; } = new();
    public AbrSettings Abr { get; set; } = new();
    public OutputSettings Outputs { get; set; } = new();
    public MonitorSettings Monitor { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public GeneralSettings General { get; set; } = new();
    public WindowPlacement? Window { get; set; }

    /// <summary>
    /// Poprawia wartości spoza zakresu i brakujące obiekty (np. po ręcznej edycji pliku albo po wczytaniu starszej wersji).
    /// Bezpieczne do wielokrotnego wywołania.
    /// </summary>
    public void Normalize()
    {
        if (SchemaVersion < CurrentSchemaVersion) SchemaVersion = CurrentSchemaVersion;

        Connection ??= new();
        Connection.Normalize();

        if (LastParams is { IsEmpty: true }) LastParams = null;

        CustomPresets ??= new();
        NormalizePresets();

        Abr ??= new();
        Outputs ??= new();
        Outputs.Normalize();
        Monitor ??= new();
        Monitor.Normalize();
        Hotkeys ??= new();
        Hotkeys.Normalize();
        General ??= new();
        General.Normalize();

        if (Window is { } w && !w.IsValid) Window = null;
    }

    /// <summary>Głęboka kopia (przez serializację JSON; hasła zostają jawne – to kopia w pamięci).</summary>
    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, SettingsJson.Options);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsJson.Options) ?? new AppSettings();
    }

    private void NormalizePresets()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CustomPreset>(CustomPresets.Count);
        foreach (var p in CustomPresets)
        {
            if (p is null) continue;
            p.Name = (p.Name ?? "").Trim();
            if (p.Name.Length == 0 || p.Width <= 0 || p.Height <= 0 || p.Fps <= 0 || p.Bitrate <= 0) continue;
            if (!seen.Add(p.Name)) continue;
            p.Codec = NormalizeCodec(p.Codec);
            result.Add(p);
        }
        CustomPresets = result;
    }

    internal static string? NormalizeCodec(string? codec)
    {
        var c = codec?.Trim().ToLowerInvariant();
        return c is Codecs.H264 or Codecs.H265 ? c : null;
    }

    internal static int ValidPortOr(int port, int fallback) => port is >= 1 and <= 65535 ? port : fallback;

    internal static string NonEmptyOr(string? value, string fallback)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) ? fallback : v;
    }
}

public sealed class ConnectionSettings
{
    public const string MethodUsb = "usb";
    public const string MethodLan = "lan";
    public const int DefaultControlPort = 47100;
    public const int DefaultVideoPort = 47101;

    /// <summary>"usb", "lan" albo null (jeszcze nie łączono).</summary>
    public string? LastMethod { get; set; }
    public string? LastUsbSerial { get; set; }
    public string? LastLanHost { get; set; }
    public int LastLanControlPort { get; set; } = DefaultControlPort;
    public int LastLanVideoPort { get; set; } = DefaultVideoPort;
    public string? LastPhoneId { get; set; }
    public string? LastPhoneName { get; set; }
    public bool AutoConnect { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool EncryptUsb { get; set; }

    internal void Normalize()
    {
        var m = LastMethod?.Trim().ToLowerInvariant();
        LastMethod = m is MethodUsb or MethodLan ? m : null;
        LastUsbSerial = NullIfBlank(LastUsbSerial);
        LastLanHost = NullIfBlank(LastLanHost);
        LastPhoneId = NullIfBlank(LastPhoneId);
        LastPhoneName = NullIfBlank(LastPhoneName);
        LastLanControlPort = AppSettings.ValidPortOr(LastLanControlPort, DefaultControlPort);
        LastLanVideoPort = AppSettings.ValidPortOr(LastLanVideoPort, DefaultVideoPort);
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Preset użytkownika (wbudowane są w <see cref="StreamPresets.BuiltIn"/>).</summary>
public sealed class CustomPreset
{
    public string Name { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    /// <summary>bit/s.</summary>
    public int Bitrate { get; set; }
    /// <summary>"h264"/"h265" albo null = bez zmiany kodeka.</summary>
    public string? Codec { get; set; }
}

public sealed class AbrSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Czy adaptacja może w ostateczności obniżyć rozdzielczość/FPS.</summary>
    public bool AllowModeChanges { get; set; } = true;
}

public sealed class OutputSettings
{
    public VirtualCameraSettings VirtualCamera { get; set; } = new();
    public NdiSettings Ndi { get; set; } = new();
    public RtspSettings Rtsp { get; set; } = new();
    public SrtSettings Srt { get; set; } = new();

    internal void Normalize()
    {
        VirtualCamera ??= new();
        VirtualCamera.Name = AppSettings.NonEmptyOr(VirtualCamera.Name, VirtualCameraSettings.DefaultName);
        Ndi ??= new();
        Ndi.SourceName = AppSettings.NonEmptyOr(Ndi.SourceName, NdiSettings.DefaultSourceName);
        Rtsp ??= new();
        Rtsp.Normalize();
        Srt ??= new();
        Srt.Normalize();
    }
}

public sealed class VirtualCameraSettings
{
    public const string DefaultName = "PhoneCam";
    public bool Enabled { get; set; }
    public string Name { get; set; } = DefaultName;
}

public sealed class NdiSettings
{
    public const string DefaultSourceName = "PhoneCam";
    public bool Enabled { get; set; }
    public string SourceName { get; set; } = DefaultSourceName;
}

public sealed class RtspSettings
{
    public const int DefaultPort = 8554;
    public const string DefaultPath = "phonecam";
    public const string AuthNone = "none";
    public const string AuthBasic = "basic";
    public const string AuthDigest = "digest";

    public bool Enabled { get; set; }
    public int Port { get; set; } = DefaultPort;
    /// <summary>Ścieżka strumienia bez wiodącego ukośnika: rtsp://host:port/&lt;Path&gt;.</summary>
    public string Path { get; set; } = DefaultPath;
    /// <summary>"none", "basic" albo "digest".</summary>
    public string AuthMode { get; set; } = AuthNone;
    public string Username { get; set; } = "";
    /// <summary>W pamięci jawne; w pliku zaszyfrowane DPAPI.</summary>
    public string Password { get; set; } = "";
    public bool LocalhostOnly { get; set; }

    internal void Normalize()
    {
        Port = AppSettings.ValidPortOr(Port, DefaultPort);
        Path = AppSettings.NonEmptyOr((Path ?? "").Trim().Trim('/'), DefaultPath);
        var a = AuthMode?.Trim().ToLowerInvariant();
        AuthMode = a is AuthNone or AuthBasic or AuthDigest ? a : AuthNone;
        Username = (Username ?? "").Trim();
        Password ??= "";
    }
}

public sealed class SrtSettings
{
    public const int DefaultPort = 9000;
    public const int DefaultLatencyMs = 120;
    public const int MinLatencyMs = 20;
    public const int MaxLatencyMs = 8000;
    public const string ModeListener = "listener";
    public const string ModeCaller = "caller";

    public bool Enabled { get; set; }
    /// <summary>"listener" albo "caller".</summary>
    public string Mode { get; set; } = ModeListener;
    /// <summary>Adres celu w trybie caller (w trybie listener ignorowany).</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = DefaultPort;
    public int LatencyMs { get; set; } = DefaultLatencyMs;
    /// <summary>W pamięci jawne; w pliku zaszyfrowane DPAPI. Puste = bez szyfrowania SRT.</summary>
    public string Passphrase { get; set; } = "";
    public string StreamId { get; set; } = "";

    internal void Normalize()
    {
        var m = Mode?.Trim().ToLowerInvariant();
        Mode = m is ModeListener or ModeCaller ? m : ModeListener;
        Host = (Host ?? "").Trim();
        Port = AppSettings.ValidPortOr(Port, DefaultPort);
        LatencyMs = Math.Clamp(LatencyMs, MinLatencyMs, MaxLatencyMs);
        Passphrase ??= "";
        StreamId = (StreamId ?? "").Trim();
    }
}

public sealed class MonitorSettings
{
    /// <summary>Odsłuch dźwięku z telefonu na głośnikach PC.</summary>
    public bool Enabled { get; set; }
    /// <summary>0..1.</summary>
    public double Volume { get; set; } = 1.0;
    /// <summary>Id urządzenia wyjściowego, null = domyślne.</summary>
    public string? DeviceId { get; set; }

    internal void Normalize()
    {
        Volume = double.IsFinite(Volume) ? Math.Clamp(Volume, 0.0, 1.0) : 1.0;
        if (string.IsNullOrWhiteSpace(DeviceId)) DeviceId = null;
    }
}

public sealed class GeneralSettings
{
    public static IReadOnlyList<string> LogLevels { get; } = new[] { "Debug", "Info", "Warn", "Error" };

    public bool Autostart { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool PreferHardwareDecoding { get; set; } = true;
    /// <summary>"Debug", "Info", "Warn" albo "Error".</summary>
    public string LogLevel { get; set; } = "Info";
    public bool ShowThermalNotifications { get; set; } = true;

    /// <summary>Poziom logowania jako enum <see cref="Core.LogLevel"/>.</summary>
    public Core.LogLevel ParsedLogLevel() =>
        Enum.TryParse<Core.LogLevel>(LogLevel, ignoreCase: true, out var l) ? l : Core.LogLevel.Info;

    internal void Normalize()
    {
        var match = LogLevels.FirstOrDefault(l => string.Equals(l, LogLevel?.Trim(), StringComparison.OrdinalIgnoreCase));
        LogLevel = match ?? "Info";
    }
}

/// <summary>Położenie i rozmiar okna głównego (jednostki WPF).</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    internal bool IsValid =>
        double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && double.IsFinite(Height)
        && Width > 0 && Height > 0;
}
