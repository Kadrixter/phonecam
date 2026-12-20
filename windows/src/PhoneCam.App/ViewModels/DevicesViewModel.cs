using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>Telefon podłączony kablem (z adb).</summary>
public sealed record UsbDeviceItem(AdbDevice Device, bool IsCurrent)
{
    public string Name => string.IsNullOrEmpty(Device.Model) ? Device.Serial : Device.Model.Replace('_', ' ');
    public string Detail => Device.IsReady ? $"Numer seryjny: {Device.Serial}{(Device.IsNetwork ? " (adb przez sieć)" : "")}" : Device.StatusMessage;
    public bool IsReady => Device.IsReady;
    public override string ToString() => Name; // nazwa dla czytników ekranu
}

/// <summary>Telefon znaleziony w sieci.</summary>
public sealed record LanPhoneItem(DiscoveredPhone Phone, bool IsCurrent)
{
    public string Name => Phone.DisplayName;
    public string Detail => $"{(string.IsNullOrEmpty(Phone.Model) ? "" : Phone.Model + " • ")}{Phone.Address}";
    public bool IsTrusted => Phone.IsTrusted;
    public bool IsBusy => Phone.Busy && !IsCurrent;
    public override string ToString() => Name;
}

/// <summary>Zaufany (sparowany) telefon.</summary>
public sealed record TrustedItem(TrustedPhone Phone)
{
    public string Name => string.IsNullOrWhiteSpace(Phone.Name) ? Phone.DeviceName : Phone.Name;
    public string Detail
    {
        get
        {
            var pl = CultureInfo.GetCultureInfo("pl-PL");
            string model = string.IsNullOrWhiteSpace(Phone.Model) ? "" : Phone.Model + " • ";
            string last = Phone.LastConnectedAt is { } t ? $"ostatnio {t.LocalDateTime.ToString("g", pl)}" : "jeszcze nie połączono";
            return $"{model}sparowano {Phone.PairedAt.LocalDateTime.ToString("d", pl)}, {last}";
        }
    }
    /// <summary>Odcisk w tym samym zapisie co w oknie PIN-u (AA:BB:...).</summary>
    public string Fingerprint => FormatFingerprint(Phone.Fingerprint);

    public static string FormatFingerprint(string hex)
    {
        string h = hex.Replace(":", "").Trim();
        if (h.Length % 2 != 0 || !h.All(Uri.IsHexDigit)) return hex;
        return string.Join(':', Enumerable.Range(0, h.Length / 2).Select(i => h.Substring(i * 2, 2))).ToUpperInvariant();
    }
    public override string ToString() => Name;
}

/// <summary>Strona "Urządzenia": USB, LAN (wykrywanie + ręczny adres), zaufane telefony.</summary>
public sealed class DevicesViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _app;
    private readonly DialogService _dialogs;
    private IDisposable? _adbWatch;

    public DevicesViewModel(AppServices app, DialogService dialogs)
    {
        _app = app;
        _dialogs = dialogs;
        var c = app.Connection;
        ConnectUsbCommand = new AsyncRelayCommand(p => p is UsbDeviceItem u ? _app.ConnectUsbAsync(u.Device.Serial) : Task.CompletedTask,
            p => p is UsbDeviceItem { IsReady: true });
        ConnectLanCommand = new AsyncRelayCommand(p => p is LanPhoneItem l ? _app.ConnectAsync(l.Phone) : Task.CompletedTask, p => p is LanPhoneItem);
        ConnectManualCommand = new AsyncRelayCommand(ConnectManualAsync, () => !string.IsNullOrWhiteSpace(ManualHost));
        DisconnectCommand = new AsyncRelayCommand(_app.DisconnectAsync, () => _app.IsBusyOrConnected);
        UnpairCommand = new AsyncRelayCommand(UnpairAsync, () => c.IsConnected && c.Session?.IsEncrypted == true);
        RenameTrustedCommand = new AsyncRelayCommand(p => RenameAsync(p as TrustedItem), p => p is TrustedItem);
        RemoveTrustedCommand = new AsyncRelayCommand(p => RemoveAsync(p as TrustedItem), p => p is TrustedItem);
        RefreshUsbCommand = new AsyncRelayCommand(RefreshUsbAsync);
        ScanLanCommand = new RelayCommand(() => { c.Discovery.Clear(); c.Discovery.StartScanning(TimeSpan.FromSeconds(3)); });

        _manualHost = app.Config.Connection.LastMethod == "lan" ? app.Config.Connection.LastLanHost ?? "" : "";
        c.StateChanged += (_, _) => Ui.Post(OnStateChanged);
        c.Adb.DevicesChanged += (_, list) => Ui.Post(() => UpdateUsb(list));
        c.Discovery.PhonesChanged += (_, list) => Ui.Post(() => UpdateLan(list));
        c.Trust.Changed += (_, _) => Ui.Post(UpdateTrusted);
        UpdateTrusted();
        OnStateChanged();
    }

    public ICommand ConnectUsbCommand { get; }
    public ICommand ConnectLanCommand { get; }
    public ICommand ConnectManualCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand UnpairCommand { get; }
    public ICommand RenameTrustedCommand { get; }
    public ICommand RemoveTrustedCommand { get; }
    public ICommand RefreshUsbCommand { get; }
    public ICommand ScanLanCommand { get; }

    public ObservableCollection<UsbDeviceItem> UsbDevices { get; } = new();
    public ObservableCollection<LanPhoneItem> LanPhones { get; } = new();
    public ObservableCollection<TrustedItem> TrustedPhones { get; } = new();

    public bool AdbAvailable => _app.Connection.Adb.IsAvailable;
    public string UsbEmptyText => AdbAvailable ? ErrorMessages.NoDevices : ErrorMessages.AdbNotFound;

    private string _statusText = "";
    private string _currentPhone = "";
    private bool _isConnected;
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string CurrentPhone { get => _currentPhone; private set => Set(ref _currentPhone, value); }
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }

    private string _manualHost;
    public string ManualHost { get => _manualHost; set => Set(ref _manualHost, value); }

    public bool EncryptUsb
    {
        get => _app.Config.Connection.EncryptUsb;
        set
        {
            if (_app.Config.Connection.EncryptUsb == value) return;
            _app.Config.Connection.EncryptUsb = value;
            _app.Connection.EncryptUsb = value;
            _app.Settings.SaveSoon();
            OnPropertyChanged();
            _app.Notify.Info("Szyfrowanie USB", value
                ? "Kolejne połączenia przez USB będą szyfrowane (TLS) i wymagają sparowania PIN-em."
                : "Kolejne połączenia przez USB będą nieszyfrowane (kabel jest połączeniem lokalnym).");
        }
    }

    /// <summary>Strona widoczna: obserwuj adb i skanuj sieć.</summary>
    public void Activate()
    {
        try
        {
            _adbWatch ??= _app.Connection.Adb.WatchDevices();
        }
        catch (Exception ex)
        {
            Log.Warn("Urządzenia", "Nie udało się uruchomić obserwacji adb", ex);
        }
        _app.Connection.Discovery.StartScanning(TimeSpan.FromSeconds(3));
        Ui.Run(RefreshUsbAsync);
        UpdateLan(_app.Connection.Discovery.Phones);
    }

    /// <summary>Strona schowana: przestań skanować (adb obserwujemy dalej tylko, gdy nie ma połączenia).</summary>
    public void Deactivate()
    {
        _app.Connection.Discovery.StopScanning();
        _adbWatch?.Dispose();
        _adbWatch = null;
    }

    private async Task RefreshUsbAsync()
    {
        if (!AdbAvailable)
        {
            UpdateUsb(Array.Empty<AdbDevice>());
            return;
        }
        try
        {
            var list = await _app.Connection.Adb.GetDevicesAsync();
            UpdateUsb(list);
        }
        catch (PhoneCamException ex)
        {
            Log.Warn("Urządzenia", $"adb devices: {ex.UserMessage}");
            UpdateUsb(Array.Empty<AdbDevice>());
        }
    }

    private void OnStateChanged()
    {
        var c = _app.Connection;
        StatusText = c.Status.Text;
        IsConnected = c.IsConnected;
        CurrentPhone = c.IsConnected && c.Phone is { } p ? $"{p.DisplayName}{(c.Target is { } t ? $" • {(t.Transport == TransportKind.Usb ? "USB" : "Wi-Fi")}{(t.UseTls ? ", szyfrowane" : "")}" : "")}" : "";
        UpdateUsb(c.Adb.Devices);
        UpdateLan(c.Discovery.Phones);
        UpdateTrusted();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateUsb(IReadOnlyList<AdbDevice> list)
    {
        var target = _app.Connection.IsConnected ? _app.Connection.Target : null;
        var items = list.Select(d => new UsbDeviceItem(d, target?.Transport == TransportKind.Usb && target.UsbSerial == d.Serial)).ToList();
        Sync(UsbDevices, items);
        OnPropertyChanged(nameof(UsbEmptyText));
    }

    private void UpdateLan(IReadOnlyList<DiscoveredPhone> list)
    {
        var current = _app.Connection.IsConnected ? _app.Connection.Phone?.Id : null;
        Sync(LanPhones, list.Select(p => new LanPhoneItem(p, p.Id == current)).ToList(),
            i => $"{i.Phone.Id}|{i.Phone.Address}|{i.Phone.Busy}|{i.Phone.IsTrusted}|{i.Phone.DisplayName}|{i.IsCurrent}");
    }

    private void UpdateTrusted() => Sync(TrustedPhones, _app.Connection.Trust.List().Select(p => new TrustedItem(p)).ToList());

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items, Func<T, string>? key = null)
    {
        if (key == null ? target.SequenceEqual(items) : target.Select(key).SequenceEqual(items.Select(key))) return;
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    private async Task ConnectManualAsync()
    {
        string text = ManualHost.Trim();
        int port = ProtocolConstants.ControlTlsPort;
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            if (!int.TryParse(text[(colon + 1)..], out port) || port is < 1 or > 65534)
            {
                _app.Notify.Error("Nieprawidłowy adres", "Port musi być liczbą z zakresu 1–65534.");
                return;
            }
            text = text[..colon];
        }
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            _app.Notify.Error("Nieprawidłowy adres", "Wpisz adres IP telefonu, np. 192.168.1.23.");
            return;
        }
        await _app.ConnectLanAsync(text, port);
    }

    private async Task UnpairAsync()
    {
        var name = _app.Connection.Phone?.DisplayName ?? "telefon";
        if (!await _dialogs.ConfirmAsync("Odwołać parowanie?",
                $"Komputer i telefon „{name}” zapomną o sobie. Przy następnym połączeniu trzeba będzie wpisać PIN.", "Odwołaj parowanie", danger: true))
            return;
        try
        {
            await _app.Connection.UnpairAsync();
            _app.Notify.Success("Parowanie odwołane", $"Telefon „{name}” nie jest już zaufany.");
        }
        catch (PhoneCamException ex)
        {
            _app.Notify.Error("Nie odwołano parowania", ex.UserMessage);
        }
    }

    private async Task RenameAsync(TrustedItem? item)
    {
        if (item == null) return;
        var name = await _dialogs.PromptAsync("Zmień nazwę", "Nazwa telefonu widoczna w PhoneCam na tym komputerze:", item.Name);
        if (name == null) return;
        if (!_app.Connection.Trust.Rename(item.Phone.Id, name))
            _app.Notify.Error("Nie zmieniono nazwy", "Telefon nie jest już na liście zaufanych.");
    }

    private async Task RemoveAsync(TrustedItem? item)
    {
        if (item == null) return;
        if (!await _dialogs.ConfirmAsync("Usunąć zaufany telefon?",
                $"Telefon „{item.Name}” zostanie usunięty z listy zaufanych. Przy następnym połączeniu trzeba będzie ponownie wpisać PIN.",
                "Usuń", danger: true))
            return;
        try
        {
            await _app.Connection.RemoveTrustedPhoneAsync(item.Phone.Id);
            _app.Notify.Success("Usunięto", $"Telefon „{item.Name}” nie jest już zaufany.");
        }
        catch (PhoneCamException ex)
        {
            _app.Notify.Error("Nie usunięto telefonu", ex.UserMessage);
        }
    }

    public void Dispose()
    {
        _adbWatch?.Dispose();
        _app.Connection.Discovery.StopScanning();
    }
}
