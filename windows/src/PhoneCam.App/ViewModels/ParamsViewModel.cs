using System.Collections.ObjectModel;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Settings;
using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>
/// Panel parametrów kamery na żywo. Lista opcji wynika z capabilities telefonu, a stan pól zawsze wraca do
/// faktycznych parametrów telefonu (ParamsChanged / wynik set_params). Część z kontrolkami obrazu: ParamsViewModel.Controls.cs.
/// </summary>
public sealed partial class ParamsViewModel : ObservableObject
{
    private const string Tag = "Parametry";
    public static readonly int[] StandardFps = { 15, 24, 30, 60, 120 };

    private readonly AppServices _app;
    private readonly AbrService _abr;
    private readonly ParamSender _sender;
    private Capabilities? _caps;
    private CameraCaps? _cam;
    private StreamParams _p = StreamParams.Default;
    private bool _applying;
    private bool _connected;
    private string? _listsKey;

    public ParamsViewModel(AppServices app, AbrService abr)
    {
        _app = app;
        _abr = abr;
        _sender = new ParamSender(SendAsync, TimeSpan.FromMilliseconds(150));
        SetBitrateCommand = new RelayCommand(p => { if (p is string s && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mb)) BitrateMbps = mb; });
        ApplyPresetCommand = new RelayCommand(p => ApplyPreset(p as StreamPreset ?? SelectedPreset), p => _connected && (p is StreamPreset || SelectedPreset != null));
        InitControls();
        ReloadPresets();

        var c = app.Connection;
        c.CapabilitiesChanged += (_, _) => Ui.Post(Refresh);
        c.ParamsChanged += (_, _) => Ui.Post(Refresh);
        c.StateChanged += (_, _) => Ui.Post(Refresh);
        c.SessionStarted += (_, _) => Ui.Post(OnSessionStarted);
        c.SessionEnded += (_, _) => Ui.Post(() => _sender.Clear());
        abr.TargetChanged += () => Ui.Post(Refresh);
        Refresh();
    }

    public ICommand SetBitrateCommand { get; }
    public ICommand ApplyPresetCommand { get; }

    public bool IsConnected { get => _connected; private set => Set(ref _connected, value); }

    public ObservableCollection<Option<string>> Cameras { get; } = new();
    public ObservableCollection<SizeOption> Resolutions { get; } = new();
    public ObservableCollection<Option<int>> FpsOptions { get; } = new();
    public ObservableCollection<Option<string>> CodecOptions { get; } = new();
    public ObservableCollection<StreamPreset> Presets { get; } = new();

    private Option<string>? _selectedCamera;
    public Option<string>? SelectedCamera
    {
        get => _selectedCamera;
        set
        {
            if (!Set(ref _selectedCamera, value) || _applying || value == null) return;
            ChangeCamera(value.Value);
        }
    }

    private SizeOption? _selectedResolution;
    public SizeOption? SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (!Set(ref _selectedResolution, value) || _applying || value == null || _cam == null) return;
            var fpsList = _cam.FpsFor(value.Width, value.Height);
            int fps = StreamPresets.NearestFps(fpsList, Display.Fps ?? 30);
            Send(new StreamParams { Width = value.Width, Height = value.Height, Fps = fps });
        }
    }

    private Option<int>? _selectedFps;
    public Option<int>? SelectedFps
    {
        get => _selectedFps;
        set
        {
            if (!Set(ref _selectedFps, value) || _applying || value == null) return;
            Send(new StreamParams { Fps = value.Value });
        }
    }

    private Option<string>? _selectedCodec;
    public Option<string>? SelectedCodec
    {
        get => _selectedCodec;
        set
        {
            if (!Set(ref _selectedCodec, value) || _applying || value == null) return;
            Send(new StreamParams { Codec = value.Value });
        }
    }

    private double _bitrateMbps = 8;
    /// <summary>Bitrate w Mb/s (cel użytkownika – przy ABR faktyczny może być niższy).</summary>
    public double BitrateMbps
    {
        get => _bitrateMbps;
        set
        {
            value = Math.Round(Math.Clamp(value, 0.5, 50), 1);
            if (!Set(ref _bitrateMbps, value) || _applying) return;
            Send(new StreamParams { Bitrate = (int)(value * 1_000_000) }, debounce: true);
        }
    }

    private StreamPreset? _selectedPreset;
    public StreamPreset? SelectedPreset { get => _selectedPreset; set => Set(ref _selectedPreset, value); }

    /// <summary>Parametry do pokazania: faktyczne z telefonu, a przy ABR – cel użytkownika dla bitrate/rozdzielczości/FPS.</summary>
    private StreamParams Display => _p.Merge(_abr.DisplayTarget);

    public CameraCaps? Camera => _cam;
    public StreamParams Current => _p;

    // ------------------------------------------------------------------ stan z telefonu

    private void Refresh()
    {
        var c = _app.Connection;
        IsConnected = c.IsConnected;
        _caps = c.Capabilities;
        _p = StreamParams.Default.Merge(c.CurrentParams);
        _cam = _caps?.FindCamera(_p.CameraId) ?? _caps?.Cameras.FirstOrDefault();
        _applying = true;
        try
        {
            RebuildListsIfNeeded();
            var d = Display;
            SelectedCamera = Cameras.FirstOrDefault(o => o.Value == _p.CameraId);
            SelectedResolution = Resolutions.FirstOrDefault(r => r.Width == d.Width && r.Height == d.Height);
            RebuildFps(d);
            SelectedFps = FpsOptions.FirstOrDefault(o => o.Value == d.Fps);
            SelectedCodec = CodecOptions.FirstOrDefault(o => o.Value == _p.Codec);
            BitrateMbps = Math.Round((d.Bitrate ?? 8_000_000) / 1_000_000.0, 1);
            RefreshControls();
        }
        finally
        {
            _applying = false;
        }
        OnPropertyChanged(nameof(Camera));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RebuildListsIfNeeded()
    {
        string key = $"{_caps?.GetHashCode()}|{_cam?.Id}";
        if (key == _listsKey) return;
        _listsKey = key;
        Cameras.Clear();
        foreach (var cam in _caps?.Cameras ?? new List<CameraCaps>())
            Cameras.Add(new Option<string>(cam.Id, string.IsNullOrWhiteSpace(cam.Label) ? $"Kamera {cam.Id}" : cam.Label));
        Resolutions.Clear();
        if (_cam != null)
            foreach (var s in _cam.Sizes.OrderByDescending(s => (long)s.W * s.H).ThenByDescending(s => s.W))
                Resolutions.Add(new SizeOption(s.W, s.H));
        CodecOptions.Clear();
        CodecOptions.Add(new Option<string>(Codecs.H264, "H.264 (AVC)"));
        if (_caps?.SupportsCodec(Codecs.H265) == true)
            CodecOptions.Add(new Option<string>(Codecs.H265, "H.265 (HEVC)"));
        RebuildControlLists();
    }

    private void RebuildFps(StreamParams d)
    {
        var available = _cam != null && d.Width is { } w && d.Height is { } h ? _cam.FpsFor(w, h) : Array.Empty<int>();
        var wanted = StandardFps.Where(f => available.Contains(f)).ToList();
        if (d.Fps is { } cur && !wanted.Contains(cur) && available.Contains(cur)) wanted.Add(cur);
        wanted.Sort();
        if (FpsOptions.Select(o => o.Value).SequenceEqual(wanted)) return;
        FpsOptions.Clear();
        foreach (var f in wanted) FpsOptions.Add(new Option<int>(f, $"{f} kl/s"));
    }

    private void ChangeCamera(string cameraId)
    {
        var cam = _caps?.FindCamera(cameraId);
        if (cam == null) return;
        var d = Display;
        var patch = new StreamParams { CameraId = cameraId };
        // Nowa kamera może nie mieć obecnej rozdzielczości/FPS – wybieramy najbliższe obsługiwane.
        var size = StreamPresets.NearestSize(cam, d.Width ?? 1920, d.Height ?? 1080);
        if (size != null)
        {
            int fps = StreamPresets.NearestFps(size.Fps, d.Fps ?? 30);
            patch = patch with { Width = size.W, Height = size.H, Fps = fps };
        }
        if (_p.Torch == true && !cam.Flash) patch = patch with { Torch = false };
        if (_p.Hdr == true && !cam.Hdr) patch = patch with { Hdr = false };
        if (_p.Night == true && !cam.SupportsNight) patch = patch with { Night = false };
        Send(patch);
    }

    // ------------------------------------------------------------------ wysyłanie

    private void Send(StreamParams patch, bool debounce = false)
    {
        if (_applying) return;
        if (!_app.Connection.IsConnected && _app.Connection.State != ConnectionState.Reconnecting)
        {
            _app.Notify.Info("Brak połączenia", "Połącz się z telefonem, aby zmieniać parametry.");
            Ui.Post(Refresh);
            return;
        }
        _sender.Queue(patch, debounce);
    }

    private Task SendAsync(StreamParams patch) => SendWithSourceAsync(patch, ParamSources.User);

    private async Task<bool> SendWithSourceAsync(StreamParams patch, string source)
    {
        var baseTarget = Display;
        bool ok = false;
        try
        {
            var result = await _app.Connection.SetParamsAsync(patch, source);
            if (result.Warnings.Count > 0)
                _app.Notify.Info("Telefon zmienił ustawienia", string.Join(" ", result.Warnings));
            UpdateAbrTarget(patch, result.Applied, baseTarget);
            SaveLastParams();
            ok = true;
        }
        catch (PhoneCamException ex)
        {
            Log.Warn(Tag, $"set_params odrzucone: {ex.UserMessage}");
            _app.Notify.Error("Nie zmieniono ustawienia", ex.UserMessage);
        }
        Refresh();
        return ok;
    }

    private void UpdateAbrTarget(StreamParams patch, StreamParams applied, StreamParams baseTarget)
    {
        bool modeChange = patch.CameraId != null || patch.Width != null || patch.Height != null || patch.Fps != null;
        if (!modeChange && patch.Bitrate == null) return;
        var full = StreamParams.Default.Merge(applied);
        var target = full with
        {
            Width = modeChange ? full.Width : baseTarget.Width ?? full.Width,
            Height = modeChange ? full.Height : baseTarget.Height ?? full.Height,
            Fps = modeChange ? full.Fps : baseTarget.Fps ?? full.Fps,
            Bitrate = patch.Bitrate ?? baseTarget.Bitrate ?? full.Bitrate,
        };
        _abr.SetUserTarget(target);
    }

    private void SaveLastParams()
    {
        var user = _app.Connection.UserParams;
        if (user.IsEmpty) return;
        _app.Config.LastParams = (_app.Config.LastParams ?? StreamParams.Empty).Merge(user);
        _app.Settings.SaveSoon();
    }

    private void OnSessionStarted()
    {
        Refresh();
        var c = _app.Connection;
        _abr.SetUserTarget(StreamParams.Default.Merge(c.CurrentParams));
        var saved = _app.Config.LastParams;
        if (c.UserParams.IsEmpty && saved is { IsEmpty: false } && c.Capabilities is { } caps && c.CurrentParams is { } cur)
        {
            var patch = ParamsSanitizer.Sanitize(saved, caps, cur);
            var diff = cur.DiffTo(cur.Merge(patch));
            if (!diff.IsEmpty)
            {
                Log.Info(Tag, "Przywracanie ostatnich parametrów użytkownika");
                _sender.Queue(diff, debounce: false);
            }
        }
    }

    // ------------------------------------------------------------------ presety

    public void ReloadPresets()
    {
        var selected = SelectedPreset?.Name;
        Presets.Clear();
        foreach (var p in StreamPresets.BuiltIn) Presets.Add(p);
        foreach (var p in _app.Config.CustomPresets) Presets.Add(StreamPresets.FromCustom(p));
        SelectedPreset = Presets.FirstOrDefault(p => p.Name == selected) ?? Presets.FirstOrDefault();
    }

    public void ApplyPreset(StreamPreset? preset)
    {
        if (preset == null) return;
        var patch = StreamPresets.Resolve(preset, _cam, _caps);
        Log.Info(Tag, $"Preset {preset.Name}: {patch.Width}x{patch.Height}@{patch.Fps}, {patch.Bitrate / 1e6:0.0} Mb/s");
        if (!_app.Connection.IsConnected)
        {
            _app.Notify.Info("Brak połączenia", "Połącz się z telefonem, aby zastosować preset.");
            return;
        }
        Ui.Run(async () =>
        {
            if (await SendWithSourceAsync(patch, ParamSources.Preset))
                _app.Notify.Success("Preset", $"Zastosowano „{preset.Name}”: {patch.Width}×{patch.Height}, {patch.Fps} kl/s, {patch.Bitrate / 1e6:0.#} Mb/s.");
        });
    }

    /// <summary>Zapisuje bieżące ustawienia jako własny preset (nazwa unikalna – nadpisuje istniejący własny).</summary>
    public string? SaveCurrentAsPreset(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "Podaj nazwę presetu.";
        if (StreamPresets.BuiltIn.Any(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            return "Ta nazwa należy do wbudowanego presetu. Wybierz inną.";
        var d = Display;
        var preset = new StreamPreset(name, d.Width ?? 1920, d.Height ?? 1080, d.Fps ?? 30, d.Bitrate ?? 8_000_000, d.Codec);
        var list = _app.Config.CustomPresets;
        list.RemoveAll(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));
        list.Add(StreamPresets.ToCustom(preset));
        _app.Settings.SaveSoon();
        ReloadPresets();
        SelectedPreset = Presets.FirstOrDefault(p => p.Name == name);
        return null;
    }

    public void DeletePreset(StreamPreset preset)
    {
        if (preset.IsBuiltIn) return;
        _app.Config.CustomPresets.RemoveAll(p => p.Name == preset.Name);
        _app.Settings.SaveSoon();
        ReloadPresets();
    }
}
