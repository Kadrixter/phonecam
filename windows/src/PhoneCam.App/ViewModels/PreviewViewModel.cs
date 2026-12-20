using System.Globalization;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core.Connection;
using PhoneCam.Media;
using Wpf.Ui.Controls;

namespace PhoneCam.App.ViewModels;

/// <summary>Strona "Podgląd": obraz na żywo, panel parametrów, statystyki.</summary>
public sealed class PreviewViewModel : ObservableObject
{
    private readonly AppServices _app;
    private bool _viewHasVideo;
    private bool _overlay;
    private bool _fullScreen;

    public PreviewViewModel(AppServices app, ParamsViewModel parameters, StatsViewModel stats, Action navigateToDevices)
    {
        _app = app;
        Params = parameters;
        Stats = stats;
        ConnectLastCommand = new AsyncRelayCommand(ConnectLastAsync, () => !_app.IsBusyOrConnected);
        DisconnectCommand = new AsyncRelayCommand(_app.DisconnectAsync, () => _app.IsBusyOrConnected);
        GoToDevicesCommand = new RelayCommand(navigateToDevices);
        FullScreenCommand = new RelayCommand(() => FullScreenRequested?.Invoke(), () => ShowVideo);
        app.Connection.StateChanged += (_, _) => Ui.Post(UpdateState);
        stats.Updated += UpdateState;
        UpdateState();
    }

    public ParamsViewModel Params { get; }
    public StatsViewModel Stats { get; }
    public VideoPipeline? Pipeline => _fullScreen ? null : _app.Pipeline;

    public ICommand ConnectLastCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand GoToDevicesCommand { get; }
    public ICommand FullScreenCommand { get; }

    /// <summary>Prośba o pełny ekran (dwuklik w podgląd).</summary>
    public event Action? FullScreenRequested;

    /// <summary>Krótki komunikat do paska stanu (np. potwierdzenie ustawienia ostrości).</summary>
    public event Action<string>? StatusMessage;

    public bool ShowVideo => !_overlay && !_fullScreen && _app.Pipeline != null && _app.Connection.IsConnected && (_viewHasVideo || Stats.IsDecoding);
    public bool ShowPlaceholder => !ShowVideo;

    private string _placeholderTitle = "";
    private string _placeholderText = "";
    private SymbolRegular _placeholderSymbol = SymbolRegular.VideoOff24;
    private bool _placeholderBusy;
    private bool _canConnectLast;

    public string PlaceholderTitle { get => _placeholderTitle; private set => Set(ref _placeholderTitle, value); }
    public string PlaceholderText { get => _placeholderText; private set => Set(ref _placeholderText, value); }
    public SymbolRegular PlaceholderSymbol { get => _placeholderSymbol; private set => Set(ref _placeholderSymbol, value); }
    public bool PlaceholderBusy { get => _placeholderBusy; private set => Set(ref _placeholderBusy, value); }
    public bool CanConnectLast { get => _canConnectLast; private set => Set(ref _canConnectLast, value); }

    public void OnViewHasVideoChanged(bool hasVideo)
    {
        _viewHasVideo = hasVideo;
        UpdateState();
    }

    /// <summary>Okno dialogowe na wierzchu – podgląd (HwndHost) trzeba schować, bo zasłoniłby dialog.</summary>
    public void SetOverlay(bool overlay)
    {
        _overlay = overlay;
        UpdateState();
    }

    public void SetFullScreen(bool fullScreen)
    {
        _fullScreen = fullScreen;
        OnPropertyChanged(nameof(Pipeline));
        UpdateState();
    }

    private void UpdateState()
    {
        var st = _app.Connection.Status;
        var c = _app.Config.Connection;
        CanConnectLast = !_app.IsBusyOrConnected && (c.LastMethod == "usb" || !string.IsNullOrEmpty(c.LastLanHost));
        PlaceholderBusy = st.State is ConnectionState.Connecting or ConnectionState.Reconnecting or ConnectionState.PairingRequired;
        if (_fullScreen)
        {
            (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.FullScreenMaximize24, "Pełny ekran", "Podgląd jest wyświetlany na pełnym ekranie. Naciśnij Esc albo kliknij dwukrotnie, aby wrócić.");
        }
        else if (_app.MediaError is { } err)
        {
            (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.ErrorCircle24, "Podgląd niedostępny", err);
        }
        else if (_overlay)
        {
            (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.Video24, "Podgląd wstrzymany", "Podgląd wróci po zamknięciu okna dialogowego.");
        }
        else switch (st.State)
        {
            case ConnectionState.Connected:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.HourglassHalf24, "Oczekiwanie na obraz",
                    string.IsNullOrEmpty(Stats.StreamState) ? "Połączono z telefonem. Obraz pojawi się za chwilę." : Stats.StreamState);
                PlaceholderBusy = true;
                break;
            case ConnectionState.Connecting:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.PlugConnected24, "Łączenie", st.Text);
                break;
            case ConnectionState.PairingRequired:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.Key24, "Parowanie", st.Text);
                break;
            case ConnectionState.Reconnecting:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.ArrowSync24, "Ponowne łączenie", st.Text);
                break;
            case ConnectionState.Failed:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.PlugDisconnected24, "Nie udało się połączyć", st.Text);
                break;
            default:
                (PlaceholderSymbol, PlaceholderTitle, PlaceholderText) = (SymbolRegular.VideoOff24, "Brak połączenia",
                    "Podłącz telefon kablem USB albo wybierz go z listy w sieci na stronie Urządzenia. Na telefonie uruchom aplikację PhoneCam.");
                break;
        }
        OnPropertiesChanged(nameof(ShowVideo), nameof(ShowPlaceholder));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task ConnectLastAsync()
    {
        if (!await _app.ConnectLastAsync())
            _app.Notify.Info("Brak telefonu", "Nie znaleziono ostatnio używanego telefonu. Wybierz telefon na stronie Urządzenia.");
    }

    /// <summary>Kliknięcie w podgląd: tap-to-focus (x, y w zakresie 0..1).</summary>
    public void OnPreviewClicked(double x, double y)
    {
        if (!_app.Connection.IsConnected) return;
        if (!Params.CanTapFocus)
        {
            StatusMessage?.Invoke("Ta kamera nie obsługuje ustawiania ostrości dotknięciem.");
            return;
        }
        string where = string.Format(CultureInfo.GetCultureInfo("pl-PL"), "{0:0}% × {1:0}%", x * 100, y * 100);
        Ui.Run(async () =>
        {
            try
            {
                await _app.Connection.TapFocusAsync(x, y);
                StatusMessage?.Invoke($"Ostrość ustawiona w punkcie {where}");
            }
            catch (PhoneCamException ex)
            {
                StatusMessage?.Invoke($"Nie ustawiono ostrości: {ex.UserMessage}");
            }
        });
    }
}
