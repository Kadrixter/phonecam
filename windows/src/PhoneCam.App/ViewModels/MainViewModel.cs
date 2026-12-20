using System.Windows.Input;
using System.Windows.Threading;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Settings;
using PhoneCam.Protocol;
using Wpf.Ui.Controls;

namespace PhoneCam.App.ViewModels;

public enum AppPage { Preview, Devices, Outputs, Settings, About }

/// <summary>Główny view-model: strony, pasek stanu, powiadomienia o zdarzeniach telefonu, skróty.</summary>
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherTimer _statusTimer;
    private string _connectionText = "Nie połączono";
    private SymbolRegular _connectionSymbol = SymbolRegular.PlugDisconnected24;
    private bool _isConnected;
    private string _transientStatus = "";
    private ConnectionState _lastState = ConnectionState.Disconnected;

    public MainViewModel(AppServices app)
    {
        App = app;
        Dialogs = new DialogService();
        Hotkeys = new HotkeyService(app);
        Abr = new AbrService(app);
        Params = new ParamsViewModel(app, Abr);
        Stats = new StatsViewModel(app, Abr);
        Preview = new PreviewViewModel(app, Params, Stats, () => NavigateRequested?.Invoke(AppPage.Devices));
        Devices = new DevicesViewModel(app, Dialogs);
        Outputs = new OutputsViewModel(app);
        Settings = new SettingsViewModel(app, Hotkeys, Dialogs, Params, Abr);
        About = new AboutViewModel();

        ToggleConnectionCommand = new AsyncRelayCommand(app.ToggleConnectionAsync);
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); TransientStatus = ""; };

        app.PinDialog = Dialogs.ShowPinAsync;
        Dialogs.IsOpenChanged += open => Preview.SetOverlay(open);
        Preview.StatusMessage += ShowTransient;
        app.Connection.StateChanged += (_, st) => Ui.Post(() => OnStateChanged(st));
        app.Connection.EventReceived += (_, e) => Ui.Post(() => OnPhoneEvent(e));

        Hotkeys.SetHandler(HotkeyActions.SwitchCamera, IfConnected(Params.NextCamera));
        Hotkeys.SetHandler(HotkeyActions.ZoomIn, IfConnected(() => Params.ZoomStep(+1)));
        Hotkeys.SetHandler(HotkeyActions.ZoomOut, IfConnected(() => Params.ZoomStep(-1)));
        Hotkeys.SetHandler(HotkeyActions.Torch, IfConnected(Params.ToggleTorch));
        Hotkeys.SetHandler(HotkeyActions.MuteMic, IfConnected(Params.ToggleMic));
        Hotkeys.SetHandler(HotkeyActions.StartStop, () => Ui.Run(app.ToggleConnectionAsync, "Skrót połącz/rozłącz"));
        OnStateChanged(app.Connection.Status);
    }

    public AppServices App { get; }
    public DialogService Dialogs { get; }
    public HotkeyService Hotkeys { get; }
    public AbrService Abr { get; }
    public ParamsViewModel Params { get; }
    public StatsViewModel Stats { get; }
    public PreviewViewModel Preview { get; }
    public DevicesViewModel Devices { get; }
    public OutputsViewModel Outputs { get; }
    public SettingsViewModel Settings { get; }
    public AboutViewModel About { get; }

    public ICommand ToggleConnectionCommand { get; }

    /// <summary>Prośba o przejście na stronę (np. z panelu zastępczego podglądu).</summary>
    public event Action<AppPage>? NavigateRequested;

    /// <summary>Zmiana stanu połączenia (dla ikony w zasobniku).</summary>
    public event Action? ConnectionChanged;

    public string ConnectionText { get => _connectionText; private set => Set(ref _connectionText, value); }
    public SymbolRegular ConnectionSymbol { get => _connectionSymbol; private set => Set(ref _connectionSymbol, value); }
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }
    public string TransientStatus { get => _transientStatus; private set => Set(ref _transientStatus, value); }
    public string? MediaError => App.MediaError;

    private Action IfConnected(Action action) => () =>
    {
        if (App.Connection.IsConnected) action();
        else App.Notify.Info("Brak połączenia", "Skrót działa po połączeniu z telefonem.");
    };

    public void ShowTransient(string text)
    {
        TransientStatus = text;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void OnStateChanged(ConnectionStatus st)
    {
        ConnectionText = st.Text;
        IsConnected = st.State == ConnectionState.Connected;
        ConnectionSymbol = st.State switch
        {
            ConnectionState.Connected => App.Connection.Target?.Transport == TransportKind.Usb ? SymbolRegular.UsbPlug24 : SymbolRegular.Wifi124,
            ConnectionState.Connecting or ConnectionState.Reconnecting => SymbolRegular.ArrowSync24,
            ConnectionState.PairingRequired => SymbolRegular.Key24,
            ConnectionState.Failed => SymbolRegular.ErrorCircle24,
            _ => SymbolRegular.PlugDisconnected24,
        };
        // Zerwane połączenie, gdy okno jest schowane, warto zgłosić dymkiem.
        if (st.State == ConnectionState.Reconnecting && _lastState == ConnectionState.Connected)
            App.Notify.Warning("Połączenie przerwane", st.Text);
        else if (st.State == ConnectionState.Failed && st.Error != null)
            App.Notify.Error("Nie udało się połączyć", st.Text);
        else if (st.State == ConnectionState.Connected && _lastState == ConnectionState.Reconnecting)
            App.Notify.Success("Połączono ponownie", st.Text);
        _lastState = st.State;
        ConnectionChanged?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnPhoneEvent(PhoneEvent e)
    {
        bool thermalNotify = App.Config.General.ShowThermalNotifications;
        switch (e)
        {
            case ThermalEvent t:
                if (t.Action == "restored")
                {
                    Abr.ClearPhoneLimit();
                    if (thermalNotify) App.Notify.Success("Temperatura telefonu", t.DisplayText);
                }
                else if (t.IsWarning && thermalNotify)
                {
                    App.Notify.Warning("Telefon się nagrzewa", t.DisplayText, balloon: true);
                }
                break;
            case ParamsChangedEvent p:
                var full = StreamParams.Default.Merge(App.Connection.CurrentParams).Merge(p.Params);
                switch (p.Reason)
                {
                    case "thermal":
                        Abr.ApplyPhoneLimit(full);
                        if (thermalNotify)
                            App.Notify.Warning("Telefon obniżył jakość", $"Z powodu temperatury: {Describe(full)}.", balloon: true);
                        break;
                    case "battery_saver":
                        Abr.ApplyPhoneLimit(full);
                        App.Notify.Info("Oszczędzanie baterii", $"Telefon zmienił parametry: {Describe(full)}.");
                        break;
                    case "camera_fallback":
                        App.Notify.Warning("Zmiana kamery", $"Wybrana kamera jest niedostępna – telefon użył innej ({Describe(full)}).");
                        break;
                    case "user_phone":
                        App.Notify.Info("Zmiana na telefonie", "Parametry zmieniono w aplikacji na telefonie.");
                        break;
                }
                break;
            case CameraErrorEvent c:
                App.Notify.Error(c.Recoverable ? "Problem z kamerą telefonu" : "Błąd kamery telefonu", c.DisplayText, balloon: !c.Recoverable);
                break;
            case PairingPinChangedEvent:
                Log.Info("App", "Telefon zmienił PIN parowania");
                break;
        }
    }

    private static string Describe(StreamParams p) =>
        $"{p.Width}×{p.Height}, {p.Fps} kl/s, {(p.Bitrate ?? 0) / 1e6:0.#} Mb/s";

    /// <summary>Tekst do podpowiedzi ikony w zasobniku.</summary>
    public string TrayTooltip
    {
        get
        {
            var c = App.Connection;
            string text = c.IsConnected && c.Phone is { } p ? $"Połączono: {p.DisplayName}" : c.Status.Text;
            if (Outputs.VirtualCamera.Enabled) text += "\nWirtualna kamera włączona";
            text = "PhoneCam – " + text;
            return text.Length > 120 ? text[..120] : text;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Hotkeys.Dispose();
        Devices.Dispose();
        Outputs.Dispose();
        await App.DisposeAsync();
    }
}
