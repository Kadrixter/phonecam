using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Settings;
using PhoneCam.Outputs.VirtualCamera;

namespace PhoneCam.App.ViewModels.Outputs;

/// <summary>Wirtualna kamera Windows 11 (widoczna w Zoom, Teams, OBS, przeglądarkach).</summary>
public sealed class VirtualCameraViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _app;
    private readonly VirtualCameraSettings _cfg;
    private readonly VirtualCameraOutput? _vcam;
    private bool _enabled;
    private bool _busy;
    private string _status = "";

    public VirtualCameraViewModel(AppServices app)
    {
        _app = app;
        _cfg = app.Config.Outputs.VirtualCamera;
        if (VirtualCameraOutput.IsSupported)
        {
            try
            {
                _vcam = new VirtualCameraOutput();
                _vcam.StatusChanged += (_, _) => Ui.Post(Refresh);
            }
            catch (Exception ex)
            {
                Log.Error("VCam", "Nie udało się utworzyć wirtualnej kamery", ex);
                _status = $"Wirtualna kamera jest niedostępna: {ex.Message}";
            }
        }
        RegisterCommand = new AsyncRelayCommand(RegisterAsync, () => IsSupported && !IsRegistered);
        Refresh();
    }

    public ICommand RegisterCommand { get; }

    public bool IsSupported => VirtualCameraOutput.IsSupported && _vcam != null;
    public bool IsRegistered => IsSupported && VirtualCameraOutput.IsRegistered;
    public bool NeedsRegistration => IsSupported && !IsRegistered;
    public string UnsupportedText => VirtualCameraOutput.IsSupported
        ? _status
        : "Wirtualna kamera wymaga Windows 11 (kompilacja 22000 lub nowsza). Na tym systemie użyj wyjścia NDI, RTSP albo SRT.";

    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool ConsumerActive => _vcam?.ConsumerActive == true;
    public bool CanEditName => !_enabled && !_busy;

    public string Name
    {
        get => _cfg.Name;
        set { if (_cfg.Name == value) return; _cfg.Name = value; _app.Settings.SaveSoon(); OnPropertyChanged(); }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled || _busy) return;
            Ui.Run(() => SetEnabledAsync(value), "Wirtualna kamera");
        }
    }

    public async Task SetEnabledAsync(bool value)
    {
        if (value == _enabled || _busy || _vcam == null) return;
        IsBusy = true;
        try
        {
            if (value)
            {
                if (!IsRegistered)
                {
                    _app.Notify.Warning("Wirtualna kamera", "Najpierw zarejestruj komponent wirtualnej kamery (przycisk „Zarejestruj komponent”).");
                    return;
                }
                if (_app.Pipeline == null)
                {
                    _app.Notify.Error("Wirtualna kamera", _app.MediaError ?? "Dekoder wideo jest niedostępny.");
                    return;
                }
                string name = string.IsNullOrWhiteSpace(Name) ? VirtualCameraOutput.DefaultFriendlyName : Name.Trim();
                _app.Pipeline.AddDecodedSink(_vcam);
                if (!await _vcam.StartAsync(name))
                {
                    _app.Pipeline.RemoveDecodedSink(_vcam);
                    _app.Notify.Error("Nie uruchomiono wirtualnej kamery", _vcam.Status);
                    return;
                }
                _enabled = true;
            }
            else
            {
                await _vcam.StopAsync();
                _app.Pipeline?.RemoveDecodedSink(_vcam);
                _enabled = false;
            }
            _cfg.Enabled = _enabled;
            _app.Settings.SaveSoon();
        }
        finally
        {
            IsBusy = false;
            OnPropertiesChanged(nameof(Enabled), nameof(CanEditName));
            Refresh();
        }
    }

    public void Toggle() => Enabled = !Enabled;

    private async Task RegisterAsync()
    {
        if (_vcam == null) return;
        IsBusy = true;
        try
        {
            bool ok = await _vcam.RegisterComponentElevatedAsync();
            if (ok) _app.Notify.Success("Wirtualna kamera", "Komponent zarejestrowany. Możesz włączyć kamerę.");
            else _app.Notify.Error("Nie zarejestrowano komponentu", _vcam.Status);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    public void Refresh()
    {
        if (_vcam != null) Status = _vcam.Status;
        OnPropertiesChanged(nameof(IsRegistered), nameof(NeedsRegistration), nameof(ConsumerActive), nameof(IsSupported), nameof(UnsupportedText));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Dispose()
    {
        try
        {
            if (_vcam != null)
            {
                _app.Pipeline?.RemoveDecodedSink(_vcam);
                _vcam.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("VCam", "Zamykanie wirtualnej kamery", ex);
        }
    }
}
