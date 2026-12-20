using System.Net;
using PhoneCam.App.Infrastructure;
using PhoneCam.Core;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Security;
using PhoneCam.Core.Settings;
using PhoneCam.Media;
using PhoneCam.Media.Audio;
using PhoneCam.Protocol;

namespace PhoneCam.App.Services;

/// <summary>
/// Korzeń kompozycji: połączenie z telefonem, dekoder, odsłuch, ustawienia i powiadomienia.
/// Wyjścia (wirtualna kamera, NDI, RTSP, SRT) są w <see cref="ViewModels.OutputsViewModel"/>.
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    private const string Tag = "App";
    private readonly IdentityStore _identity;
    private readonly AdbClient _adb;
    private string? _autoPin;

    public AppServices(SettingsService settings, CommandLineOptions options)
    {
        Settings = settings;
        Options = options;
        _autoPin = options.Pin;
        Notify = new NotificationService();

        // --profile: osobny katalog na tożsamość i zaufane telefony (testy); inaczej domyślne %APPDATA%\PhoneCam.
        string? dir = options.ProfileDir;
        if (dir != null) Directory.CreateDirectory(dir);
        _identity = new IdentityStore(dir);
        _adb = new AdbClient();
        var trust = new TrustStore(dir != null ? Path.Combine(dir, "trusted-phones.json") : null);
        var discovery = new LanDiscovery(trust);
        Connection = new ConnectionManager(_identity, trust, _adb, discovery);

        var cfg = settings.Current;
        Connection.AutoReconnect = cfg.Connection.AutoReconnect;
        Connection.EncryptUsb = cfg.Connection.EncryptUsb;
        Connection.PinPrompt = OnPinPromptAsync;

        if (FFmpegLoader.TryLoad(out var ffErr))
        {
            try
            {
                Pipeline = new VideoPipeline { PreferHardwareDecoding = cfg.General.PreferHardwareDecoding };
                Pipeline.KeyframeRequester = RequestKeyframeQuietAsync;
                Connection.AddSink(Pipeline);
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "Nie udało się uruchomić dekodera", ex);
                MediaError = $"Nie udało się uruchomić dekodera wideo: {ex.Message}. Podgląd, wirtualna kamera i NDI nie będą działać.";
            }
        }
        else
        {
            MediaError = $"Brak bibliotek FFmpeg ({ffErr}). Podgląd, wirtualna kamera i NDI nie będą działać – zainstaluj PhoneCam ponownie.";
        }

        Monitor = new AudioMonitor
        {
            Volume = (float)cfg.Monitor.Volume,
            DeviceId = cfg.Monitor.DeviceId,
            Enabled = cfg.Monitor.Enabled,
        };
        Monitor.Error += msg => Notify.Warning("Odsłuch dźwięku", msg);
        Pipeline?.AddAudioSink(Monitor);

        Connection.SessionStarted += (_, s) =>
        {
            if (Pipeline != null) Pipeline.ClockMapper = s.Clock;
            Ui.Post(() => RememberSession(s));
        };
    }

    public SettingsService Settings { get; }
    public AppSettings Config => Settings.Current;
    public CommandLineOptions Options { get; }
    public NotificationService Notify { get; }
    public ConnectionManager Connection { get; }
    public VideoPipeline? Pipeline { get; }
    public AudioMonitor Monitor { get; }

    /// <summary>Opis problemu z dekoderem (brak FFmpeg/GPU) albo null.</summary>
    public string? MediaError { get; }

    /// <summary>Okno PIN-u (ustawiane przez główne okno).</summary>
    public Func<PairingPrompt, CancellationToken, Task<string?>>? PinDialog { get; set; }

    public bool IsBusyOrConnected => Connection.State is ConnectionState.Connected or ConnectionState.Connecting
        or ConnectionState.PairingRequired or ConnectionState.Reconnecting;

    private async Task<string?> OnPinPromptAsync(PairingPrompt prompt, CancellationToken ct)
    {
        // --pin z wiersza poleceń: wpisany automatycznie tylko przy pierwszej próbie.
        if (_autoPin is { } pin && prompt.Attempt == 1)
        {
            _autoPin = null;
            Log.Info(Tag, "PIN z wiersza poleceń");
            return pin;
        }
        var dialog = PinDialog;
        if (dialog == null) return null;
        return await Ui.InvokeAsync(() => dialog(prompt, ct));
    }

    private async Task RequestKeyframeQuietAsync()
    {
        try
        {
            if (Connection.IsConnected) await Connection.RequestKeyframeAsync();
        }
        catch (PhoneCamException ex)
        {
            Log.Debug(Tag, $"request_keyframe: {ex.UserMessage}");
        }
    }

    /// <summary>Prośba o klatkę kluczową dla wyjść (nie rzuca).</summary>
    public void RequestKeyframe() => _ = RequestKeyframeQuietAsync();

    // ------------------------------------------------------------------ łączenie

    public Task<bool> ConnectUsbAsync(string serial)
    {
        Config.Connection.LastMethod = "usb";
        Config.Connection.LastUsbSerial = serial;
        Settings.SaveSoon();
        return Connection.ConnectUsbAsync(serial);
    }

    public Task<bool> ConnectLanAsync(string host, int controlPort = ProtocolConstants.ControlTlsPort, string? phoneId = null)
    {
        Config.Connection.LastMethod = "lan";
        Config.Connection.LastLanHost = host;
        Config.Connection.LastLanControlPort = controlPort;
        Config.Connection.LastLanVideoPort = controlPort + 1;
        Settings.SaveSoon();
        return Connection.ConnectLanAsync(host, controlPort, controlPort + 1, phoneId);
    }

    public Task<bool> ConnectAsync(DiscoveredPhone phone)
    {
        Config.Connection.LastMethod = "lan";
        Config.Connection.LastLanHost = phone.Address.ToString();
        Config.Connection.LastLanControlPort = phone.ControlPort;
        Config.Connection.LastLanVideoPort = phone.VideoPort;
        Config.Connection.LastPhoneId = phone.Id;
        Settings.SaveSoon();
        return Connection.ConnectAsync(phone);
    }

    public Task DisconnectAsync() => Connection.DisconnectAsync();

    /// <summary>Łączy z ostatnio używanym telefonem. Zwraca false, gdy nie ma czego użyć.</summary>
    public async Task<bool> ConnectLastAsync()
    {
        var c = Config.Connection;
        if (c.LastMethod == "usb")
        {
            string? serial = c.LastUsbSerial;
            try
            {
                var devices = await Connection.Adb.GetDevicesAsync();
                var ready = devices.Where(d => d.IsReady).ToList();
                if (serial == null || ready.All(d => d.Serial != serial))
                    serial = ready.Count == 1 ? ready[0].Serial : serial;
            }
            catch (PhoneCamException ex)
            {
                Log.Warn(Tag, $"adb devices: {ex.UserMessage}");
            }
            if (serial == null) return false;
            await ConnectUsbAsync(serial);
            return true;
        }
        if (c.LastMethod == "lan")
        {
            // Telefon mógł zmienić adres – najpierw szukamy go po id w sieci.
            if (c.LastPhoneId is { } id)
            {
                try
                {
                    var found = await Connection.Discovery.FindByIdAsync(id, TimeSpan.FromSeconds(2));
                    if (found != null)
                    {
                        await ConnectAsync(found);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is PhoneCamException or System.Net.Sockets.SocketException)
                {
                    Log.Warn(Tag, $"Wyszukiwanie telefonu: {ex.Message}");
                }
            }
            if (!string.IsNullOrWhiteSpace(c.LastLanHost))
            {
                await Connection.ConnectLanAsync(c.LastLanHost, c.LastLanControlPort, c.LastLanVideoPort, c.LastPhoneId);
                return true;
            }
        }
        return false;
    }

    /// <summary>Start/stop (skrót i menu w zasobniku): rozłącza, gdy połączono, w przeciwnym razie łączy z ostatnim telefonem.</summary>
    public async Task ToggleConnectionAsync()
    {
        if (IsBusyOrConnected)
        {
            await DisconnectAsync();
            return;
        }
        if (!await ConnectLastAsync())
            Notify.Info("Brak telefonu", "Nie ma zapamiętanego telefonu. Wybierz telefon na stronie Urządzenia.");
    }

    /// <summary>Połączenie przy starcie: z wiersza poleceń albo (gdy włączone) z ostatnim telefonem.</summary>
    public async Task StartupConnectAsync()
    {
        if (!await RunConnectSwitchesAsync(Options) && Config.Connection.AutoConnect)
            await ConnectLastAsync();
    }

    /// <summary>--connect / --usb (także przekazane z drugiej instancji). False, gdy żadnego nie podano.</summary>
    public async Task<bool> RunConnectSwitchesAsync(CommandLineOptions o)
    {
        if (o.Pin != null) _autoPin = o.Pin;
        if (o.ConnectHost is { } host)
        {
            await ConnectLanAsync(host, o.ConnectPort);
            return true;
        }
        if (o.UsbSerial is { } serial)
        {
            await ConnectUsbAsync(serial);
            return true;
        }
        return false;
    }

    private void RememberSession(PhoneSession s)
    {
        var c = Config.Connection;
        c.LastPhoneId = s.Phone.Id;
        c.LastPhoneName = s.Phone.DisplayName;
        if (s.Target.Transport == TransportKind.Usb)
        {
            c.LastMethod = "usb";
            c.LastUsbSerial = s.Target.UsbSerial ?? c.LastUsbSerial;
        }
        else
        {
            c.LastMethod = "lan";
            if (IPAddress.TryParse(s.Target.Host, out _) || !string.IsNullOrWhiteSpace(s.Target.Host))
                c.LastLanHost = s.Target.Host;
        }
        Settings.SaveSoon();
    }

    public async ValueTask DisposeAsync()
    {
        try { await Connection.DisposeAsync(); }
        catch (Exception ex) { Log.Warn(Tag, "Zamykanie połączenia", ex); }
        Connection.Discovery.Dispose();
        _adb.Dispose();
        _identity.Dispose();
        try { Pipeline?.Dispose(); } catch (Exception ex) { Log.Warn(Tag, "Zamykanie dekodera", ex); }
        try { Monitor.Dispose(); } catch (Exception ex) { Log.Warn(Tag, "Zamykanie odsłuchu", ex); }
    }
}
