using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Settings;

namespace PhoneCam.App.ViewModels;

/// <summary>Wiersz skrótu klawiszowego w ustawieniach.</summary>
public sealed class HotkeyRow : ObservableObject
{
    private readonly HotkeyService _service;
    private string _gesture;
    private string? _error;

    public HotkeyRow(HotkeyService service, string action, string gesture)
    {
        _service = service;
        Action = action;
        _gesture = gesture;
        _error = service.ErrorFor(action);
    }

    public string Action { get; }
    public string Label => HotkeyActions.Label(Action);

    /// <summary>Skrót w formacie zapisu ("Ctrl+Alt+C"); zmiana od razu rejestruje go w systemie.</summary>
    public string Gesture
    {
        get => _gesture;
        set
        {
            if (!Set(ref _gesture, value ?? "")) return;
            Error = _service.Change(Action, _gesture);
        }
    }

    public string? Error { get => _error; set => Set(ref _error, value); }

    public void Reload(string gesture)
    {
        _gesture = gesture;
        OnPropertyChanged(nameof(Gesture));
        Error = _service.ErrorFor(Action);
    }
}

/// <summary>Strona "Ustawienia": ogólne, skróty, presety, ABR, logi.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppServices _app;
    private readonly HotkeyService _hotkeys;
    private readonly DialogService _dialogs;

    public SettingsViewModel(AppServices app, HotkeyService hotkeys, DialogService dialogs, ParamsViewModel parameters, AbrService abr)
    {
        _app = app;
        _hotkeys = hotkeys;
        _dialogs = dialogs;
        Params = parameters;
        Abr = abr;
        foreach (var action in HotkeyActions.All)
            Hotkeys.Add(new HotkeyRow(hotkeys, action, app.Config.Hotkeys.Get(action)));
        hotkeys.ErrorsChanged += () => { foreach (var r in Hotkeys) r.Error = hotkeys.ErrorFor(r.Action); };
        ResetHotkeysCommand = new RelayCommand(ResetHotkeys);
        OpenLogsCommand = new RelayCommand(() => OpenFolder(Log.Directory));
        OpenSettingsFolderCommand = new RelayCommand(() => OpenFolder(Path.GetDirectoryName(app.Settings.FilePath)!));
        SavePresetCommand = new AsyncRelayCommand(SavePresetAsync);
        DeletePresetCommand = new AsyncRelayCommand(p => DeletePresetAsync(p as StreamPreset), p => p is StreamPreset { IsBuiltIn: false });
        _selectedLogLevel = LogLevels.FirstOrDefault(o => o.Value.ToString() == app.Config.General.LogLevel) ?? LogLevels[1];
        _autostart = AutostartManager.IsEnabled();
    }

    public ParamsViewModel Params { get; }
    public AbrService Abr { get; }
    public ObservableCollection<HotkeyRow> Hotkeys { get; } = new();
    public ICommand ResetHotkeysCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand OpenSettingsFolderCommand { get; }
    public ICommand SavePresetCommand { get; }
    public ICommand DeletePresetCommand { get; }

    public string LogFolder => Log.Directory;
    public string SettingsFile => _app.Settings.FilePath;

    private GeneralSettings G => _app.Config.General;

    private bool _autostart;
    public bool Autostart
    {
        get => _autostart;
        set
        {
            if (_autostart == value) return;
            var err = AutostartManager.Set(value);
            if (err != null)
            {
                _app.Notify.Error("Autostart", err);
                OnPropertyChanged();
                return;
            }
            _autostart = value;
            G.Autostart = value;
            _app.Settings.SaveSoon();
            OnPropertyChanged();
        }
    }

    public bool CloseToTray { get => G.CloseToTray; set { G.CloseToTray = value; Saved(); } }
    public bool ShowThermalNotifications { get => G.ShowThermalNotifications; set { G.ShowThermalNotifications = value; Saved(); } }

    public bool PreferHardwareDecoding
    {
        get => G.PreferHardwareDecoding;
        set
        {
            G.PreferHardwareDecoding = value;
            if (_app.Pipeline != null) _app.Pipeline.PreferHardwareDecoding = value;
            Saved();
        }
    }

    public bool AutoConnect { get => _app.Config.Connection.AutoConnect; set { _app.Config.Connection.AutoConnect = value; Saved(); } }

    public bool AutoReconnect
    {
        get => _app.Config.Connection.AutoReconnect;
        set
        {
            _app.Config.Connection.AutoReconnect = value;
            _app.Connection.AutoReconnect = value;
            Saved();
        }
    }

    public bool HotkeysEnabled
    {
        get => _app.Config.Hotkeys.Enabled;
        set
        {
            _app.Config.Hotkeys.Enabled = value;
            Saved();
            var problems = _hotkeys.ApplyAll();
            if (value && problems.Count > 0) _app.Notify.Warning("Skróty klawiszowe", string.Join("\n", problems));
        }
    }

    public ObservableCollection<Option<LogLevel>> LogLevels { get; } = new()
    {
        new(LogLevel.Debug, "Szczegółowy (diagnostyka)"),
        new(LogLevel.Info, "Normalny"),
        new(LogLevel.Warn, "Tylko ostrzeżenia i błędy"),
        new(LogLevel.Error, "Tylko błędy"),
    };

    private Option<LogLevel> _selectedLogLevel;
    public Option<LogLevel> SelectedLogLevel
    {
        get => _selectedLogLevel;
        set
        {
            if (value == null || !Set(ref _selectedLogLevel, value)) return;
            Log.MinLevel = value.Value;
            G.LogLevel = value.Value.ToString();
            _app.Settings.SaveSoon();
        }
    }

    public IEnumerable<StreamPreset> CustomPresets => Params.Presets.Where(p => !p.IsBuiltIn);

    private void Saved([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        _app.Settings.SaveSoon();
        OnPropertyChanged(name);
    }

    private void ResetHotkeys()
    {
        foreach (var row in Hotkeys)
        {
            string def = HotkeyActions.Defaults[row.Action];
            _app.Config.Hotkeys.Bindings[row.Action] = def;
        }
        _app.Settings.SaveSoon();
        var problems = _hotkeys.ApplyAll();
        foreach (var row in Hotkeys) row.Reload(_app.Config.Hotkeys.Get(row.Action));
        if (problems.Count > 0) _app.Notify.Warning("Skróty klawiszowe", string.Join("\n", problems));
        else _app.Notify.Success("Skróty klawiszowe", "Przywrócono domyślne skróty.");
    }

    private async Task SavePresetAsync()
    {
        var name = await _dialogs.PromptAsync("Zapisz preset", "Nazwa presetu (zapisze bieżącą rozdzielczość, FPS, bitrate i kodek):", "Mój preset");
        if (name == null) return;
        var err = Params.SaveCurrentAsPreset(name);
        if (err != null) _app.Notify.Error("Nie zapisano presetu", err);
        else _app.Notify.Success("Preset zapisany", $"„{name}” jest dostępny na liście presetów.");
        OnPropertyChanged(nameof(CustomPresets));
    }

    private async Task DeletePresetAsync(StreamPreset? preset)
    {
        if (preset == null || preset.IsBuiltIn) return;
        if (!await _dialogs.ConfirmAsync("Usunąć preset?", $"Preset „{preset.Name}” zostanie usunięty.", "Usuń", danger: true)) return;
        Params.DeletePreset(preset);
        OnPropertyChanged(nameof(CustomPresets));
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _app.Notify.Error("Nie otwarto folderu", ex.Message);
        }
    }
}
