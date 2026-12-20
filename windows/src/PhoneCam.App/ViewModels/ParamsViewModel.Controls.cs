using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.Media.Audio;
using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>Kontrolki obrazu: ostrość, ekspozycja, balans bieli, zoom, latarka, obrót, dźwięk, tryby telefonu, odsłuch.</summary>
public sealed partial class ParamsViewModel
{
    public ObservableCollection<Option<string>> AfModeOptions { get; } = new();
    public ObservableCollection<Option<string>> AwbOptions { get; } = new();
    public ObservableCollection<Option<int>> RotationOptions { get; } = new()
    {
        new(0, "0°"), new(90, "90°"), new(180, "180°"), new(270, "270°"),
    };
    public ObservableCollection<Option<int>> ScreenOffOptions { get; } = new();
    public ObservableCollection<AudioOutputDevice> MonitorDevices { get; } = new();

    public ICommand RefreshAudioDevicesCommand { get; private set; } = null!;

    private void InitControls()
    {
        RefreshAudioDevicesCommand = new RelayCommand(LoadAudioDevices);
        LoadAudioDevices();
        _monitorEnabled = _app.Monitor.Enabled;
        _monitorVolume = Math.Round(_app.Monitor.Volume * 100);
    }

    // ---------------------------------------------------------------- dostępność (z capabilities)

    public bool HasManualFocus => _cam?.SupportsManualFocus == true;
    public bool CanTapFocus => _caps?.Features.TapFocus != false;
    public double FocusMax => Math.Max(0.1, _cam?.MinFocusDistance ?? 10);
    public bool HasEv => _cam != null && _cam.EvRange.Length == 2 && _cam.EvRange[1] > _cam.EvRange[0];
    public double EvMin => _cam?.EvRange is { Length: 2 } r ? r[0] : 0;
    public double EvMax => _cam?.EvRange is { Length: 2 } r ? r[1] : 0;
    public double EvStep => _cam?.EvStep is > 0 and var s ? s : 0.1;
    public bool HasManualSensor => _cam?.ManualSensor == true && _cam.IsoRange is { Length: 2 } && _cam.ExposureNsRange is { Length: 2 };
    public double IsoMin => _cam?.IsoRange is { Length: 2 } r ? r[0] : 100;
    public double IsoMax => _cam?.IsoRange is { Length: 2 } r ? r[1] : 3200;
    public double ExposureLogMin => _cam?.ExposureNsRange is { Length: 2 } r ? Math.Log10(Math.Max(1, r[0])) : 5;
    public double ExposureLogMax => _cam?.ExposureNsRange is { Length: 2 } r ? Math.Log10(Math.Max(1, r[1])) : 8;
    public bool HasAwb => AwbOptions.Count > 1;
    public bool HasZoom => _cam != null && _cam.Zoom.Max > _cam.Zoom.Min + 0.01;
    public double ZoomMin => _cam?.Zoom.Min ?? 1;
    public double ZoomMax => Math.Max(ZoomMin, _cam?.Zoom.Max ?? 1);
    public bool HasFlash => _cam?.Flash == true;
    public bool HasStabilization => _cam?.SupportsStabilization == true;
    public bool HasHorizonLock => _caps?.Features.HorizonLock == true;
    public bool HasHdr => _cam?.Hdr == true;
    public bool HasNight => _cam?.SupportsNight == true;
    public bool HasAudio => _caps?.Audio.Available == true;
    public bool HasBatterySaver => _caps?.Features.BatterySaver != false;
    public bool HasScreenOff => _caps?.Features.ScreenOff != false;

    private void RebuildControlLists()
    {
        AfModeOptions.Clear();
        foreach (var mode in new[] { AfModes.Continuous, AfModes.Auto, AfModes.Manual })
        {
            bool ok = _cam == null ? mode != AfModes.Manual
                : mode == AfModes.Manual ? _cam.SupportsManualFocus : _cam.AfModes.Count == 0 || _cam.AfModes.Contains(mode);
            if (!ok) continue;
            AfModeOptions.Add(new Option<string>(mode, mode switch
            {
                AfModes.Continuous => "Ciągły",
                AfModes.Auto => "Automatyczny (po dotknięciu)",
                _ => "Ręczny",
            }));
        }
        AwbOptions.Clear();
        var awb = _cam?.AwbModes is { Count: > 0 } list ? list : new List<string> { AwbModes.Auto };
        foreach (var m in awb) AwbOptions.Add(new Option<string>(m, AwbModes.Label(m)));
        OnPropertiesChanged(nameof(HasManualFocus), nameof(CanTapFocus), nameof(FocusMax), nameof(HasEv), nameof(EvMin), nameof(EvMax),
            nameof(EvStep), nameof(HasManualSensor), nameof(IsoMin), nameof(IsoMax), nameof(ExposureLogMin), nameof(ExposureLogMax),
            nameof(HasAwb), nameof(HasZoom), nameof(ZoomMin), nameof(ZoomMax), nameof(HasFlash), nameof(HasStabilization), nameof(HasHorizonLock),
            nameof(HasHdr), nameof(HasNight), nameof(HasAudio), nameof(HasBatterySaver), nameof(HasScreenOff));
    }

    private void RefreshControls()
    {
        SelectedAfMode = AfModeOptions.FirstOrDefault(o => o.Value == _p.AfMode);
        FocusDistance = _p.FocusDistance ?? 0;
        Ev = _p.Ev ?? 0;
        ManualExposure = _p.ManualExposure == true;
        Iso = _p.Iso ?? 400;
        ExposureLog = Math.Log10(Math.Max(1, _p.ExposureNs ?? 16_666_666));
        SelectedAwb = AwbOptions.FirstOrDefault(o => o.Value == _p.Awb) ?? AwbOptions.FirstOrDefault();
        Zoom = _p.Zoom ?? 1;
        Torch = _p.Torch == true;
        Stabilization = _p.Stabilization == true;
        HorizonLock = _p.HorizonLock == true;
        SelectedRotation = RotationOptions.FirstOrDefault(o => o.Value == (_p.Rotation ?? 0));
        Mirror = _p.Mirror == true;
        Audio = _p.Audio == true;
        Hdr = _p.Hdr == true;
        Night = _p.Night == true;
        BatterySaver = _p.BatterySaver == true;
        PhonePreview = _p.Preview != false;
        int screenOff = _p.ScreenOffS ?? 0;
        if (ScreenOffOptions.Count == 0 || ScreenOffOptions.All(o => o.Value != screenOff))
        {
            ScreenOffOptions.Clear();
            foreach (var s in new[] { 0, 5, 10, 30, 60, 120, 300 }.Append(screenOff).Distinct().Order())
                ScreenOffOptions.Add(new Option<int>(s, s == 0 ? "Nie wygaszaj" : s < 60 ? $"Po {s} s" : $"Po {s / 60} min"));
        }
        SelectedScreenOff = ScreenOffOptions.FirstOrDefault(o => o.Value == screenOff);
    }

    // ---------------------------------------------------------------- ostrość

    private Option<string>? _selectedAfMode;
    public Option<string>? SelectedAfMode
    {
        get => _selectedAfMode;
        set
        {
            if (!Set(ref _selectedAfMode, value)) return;
            OnPropertyChanged(nameof(IsManualFocus));
            if (!_applying && value != null) Send(new StreamParams { AfMode = value.Value });
        }
    }

    public bool IsManualFocus => _selectedAfMode?.Value == AfModes.Manual;

    private double _focusDistance;
    public double FocusDistance
    {
        get => _focusDistance;
        set
        {
            if (!Set(ref _focusDistance, Math.Round(value, 2))) return;
            OnPropertyChanged(nameof(FocusLabel));
            if (!_applying) Send(new StreamParams { FocusDistance = _focusDistance }, debounce: true);
        }
    }

    public string FocusLabel => _focusDistance <= 0.01 ? "Nieskończoność" : _focusDistance >= FocusMax - 0.01
        ? $"Najbliżej ({100 / FocusMax:0} cm)" : $"ok. {100 / _focusDistance:0} cm";

    // ---------------------------------------------------------------- ekspozycja

    private double _ev;
    public double Ev
    {
        get => _ev;
        set
        {
            if (!Set(ref _ev, Math.Round(value, 2))) return;
            OnPropertyChanged(nameof(EvLabel));
            if (!_applying) Send(new StreamParams { Ev = _ev }, debounce: true);
        }
    }

    public string EvLabel => _ev.ToString("+0.0;-0.0;0", CultureInfo.CurrentCulture) + " EV";

    private bool _manualExposure;
    public bool ManualExposure
    {
        get => _manualExposure;
        set { if (Set(ref _manualExposure, value) && !_applying) Send(new StreamParams { ManualExposure = value, Iso = (int)_iso, ExposureNs = (long)Math.Pow(10, _exposureLog) }); }
    }

    private double _iso = 400;
    public double Iso
    {
        get => _iso;
        set
        {
            if (!Set(ref _iso, Math.Round(value))) return;
            OnPropertyChanged(nameof(IsoLabel));
            if (!_applying) Send(new StreamParams { Iso = (int)_iso }, debounce: true);
        }
    }

    public string IsoLabel => $"ISO {_iso:0}";

    private double _exposureLog = 7.2;
    /// <summary>log10 czasu naświetlania w ns (suwak w skali logarytmicznej).</summary>
    public double ExposureLog
    {
        get => _exposureLog;
        set
        {
            if (!Set(ref _exposureLog, value)) return;
            OnPropertyChanged(nameof(ExposureLabel));
            if (!_applying) Send(new StreamParams { ExposureNs = (long)Math.Pow(10, value) }, debounce: true);
        }
    }

    public string ExposureLabel
    {
        get
        {
            double s = Math.Pow(10, _exposureLog) / 1e9;
            return s >= 0.5 ? $"{s:0.#} s" : $"1/{Math.Round(1 / s):0} s";
        }
    }

    // ---------------------------------------------------------------- balans bieli, zoom, latarka...

    private Option<string>? _selectedAwb;
    public Option<string>? SelectedAwb
    {
        get => _selectedAwb;
        set { if (Set(ref _selectedAwb, value) && !_applying && value != null) Send(new StreamParams { Awb = value.Value }); }
    }

    private double _zoom = 1;
    public double Zoom
    {
        get => _zoom;
        set
        {
            if (!Set(ref _zoom, Math.Round(value, 2))) return;
            OnPropertyChanged(nameof(ZoomLabel));
            if (!_applying) Send(new StreamParams { Zoom = _zoom }, debounce: true);
        }
    }

    public string ZoomLabel => $"{_zoom:0.0}×";

    private bool _torch;
    public bool Torch { get => _torch; set { if (Set(ref _torch, value) && !_applying) Send(new StreamParams { Torch = value }); } }

    private bool _stabilization;
    public bool Stabilization { get => _stabilization; set { if (Set(ref _stabilization, value) && !_applying) Send(new StreamParams { Stabilization = value }); } }

    private bool _horizonLock;
    public bool HorizonLock { get => _horizonLock; set { if (Set(ref _horizonLock, value) && !_applying) Send(new StreamParams { HorizonLock = value }); } }

    private Option<int>? _selectedRotation;
    public Option<int>? SelectedRotation
    {
        get => _selectedRotation;
        set { if (Set(ref _selectedRotation, value) && !_applying && value != null) Send(new StreamParams { Rotation = value.Value }); }
    }

    private bool _mirror;
    public bool Mirror { get => _mirror; set { if (Set(ref _mirror, value) && !_applying) Send(new StreamParams { Mirror = value }); } }

    private bool _audio;
    /// <summary>Mikrofon telefonu (dźwięk w strumieniu).</summary>
    public bool Audio { get => _audio; set { if (Set(ref _audio, value) && !_applying) Send(new StreamParams { Audio = value }); } }

    private bool _hdr;
    public bool Hdr { get => _hdr; set { if (Set(ref _hdr, value) && !_applying) Send(new StreamParams { Hdr = value }); } }

    private bool _night;
    public bool Night { get => _night; set { if (Set(ref _night, value) && !_applying) Send(new StreamParams { Night = value }); } }

    private bool _batterySaver;
    public bool BatterySaver { get => _batterySaver; set { if (Set(ref _batterySaver, value) && !_applying) Send(new StreamParams { BatterySaver = value }); } }

    private bool _phonePreview = true;
    public bool PhonePreview { get => _phonePreview; set { if (Set(ref _phonePreview, value) && !_applying) Send(new StreamParams { Preview = value }); } }

    private Option<int>? _selectedScreenOff;
    public Option<int>? SelectedScreenOff
    {
        get => _selectedScreenOff;
        set { if (Set(ref _selectedScreenOff, value) && !_applying && value != null) Send(new StreamParams { ScreenOffS = value.Value }); }
    }

    // ---------------------------------------------------------------- odsłuch na PC

    private bool _monitorEnabled;
    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set
        {
            if (!Set(ref _monitorEnabled, value)) return;
            _app.Monitor.Enabled = value;
            _app.Config.Monitor.Enabled = value;
            _app.Settings.SaveSoon();
            if (value && !_audio && _connected)
                _app.Notify.Info("Odsłuch", "Odsłuch działa, gdy mikrofon telefonu jest włączony.");
        }
    }

    private double _monitorVolume = 100;
    public double MonitorVolume
    {
        get => _monitorVolume;
        set
        {
            if (!Set(ref _monitorVolume, Math.Round(Math.Clamp(value, 0, 100)))) return;
            _app.Monitor.Volume = (float)(_monitorVolume / 100);
            _app.Config.Monitor.Volume = _monitorVolume / 100;
            _app.Settings.SaveSoon();
        }
    }

    private AudioOutputDevice? _selectedMonitorDevice;
    public AudioOutputDevice? SelectedMonitorDevice
    {
        get => _selectedMonitorDevice;
        set
        {
            if (!Set(ref _selectedMonitorDevice, value) || value == null || _loadingDevices) return;
            string? id = value.Id.Length == 0 ? null : value.Id;
            _app.Monitor.DeviceId = id;
            _app.Config.Monitor.DeviceId = id;
            _app.Settings.SaveSoon();
        }
    }

    private bool _loadingDevices;

    private void LoadAudioDevices()
    {
        _loadingDevices = true;
        try
        {
            MonitorDevices.Clear();
            MonitorDevices.Add(new AudioOutputDevice("", "Domyślne urządzenie systemu", false));
            try
            {
                foreach (var d in AudioMonitor.GetOutputDevices()) MonitorDevices.Add(d);
            }
            catch (Exception ex)
            {
                Core.Log.Warn(Tag, "Nie udało się pobrać listy urządzeń audio", ex);
            }
            string id = _app.Config.Monitor.DeviceId ?? "";
            SelectedMonitorDevice = MonitorDevices.FirstOrDefault(d => d.Id == id) ?? MonitorDevices[0];
        }
        finally
        {
            _loadingDevices = false;
        }
    }

    // ---------------------------------------------------------------- akcje (skróty, zasobnik)

    public void ToggleTorch()
    {
        if (!HasFlash) { _app.Notify.Info("Latarka", "Ta kamera nie ma lampy błyskowej."); return; }
        Torch = !Torch;
    }

    public void ToggleMic()
    {
        if (!HasAudio) { _app.Notify.Info("Mikrofon", "Telefon nie udostępnia mikrofonu."); return; }
        Audio = !Audio;
        _app.Notify.Info("Mikrofon", Audio ? "Mikrofon telefonu włączony." : "Mikrofon telefonu wyciszony.");
    }

    public void ZoomStep(int direction)
    {
        if (!HasZoom) return;
        double next = direction > 0 ? _zoom * 1.25 : _zoom / 1.25;
        Zoom = Math.Clamp(next, ZoomMin, ZoomMax);
    }

    public void NextCamera()
    {
        if (Cameras.Count < 2) { _app.Notify.Info("Kamera", "Telefon ma tylko jedną kamerę."); return; }
        int i = SelectedCamera == null ? -1 : Cameras.IndexOf(SelectedCamera);
        var next = Cameras[(i + 1) % Cameras.Count];
        SelectedCamera = next;
        _app.Notify.Info("Kamera", $"Przełączono na: {next.Label}.");
    }
}
