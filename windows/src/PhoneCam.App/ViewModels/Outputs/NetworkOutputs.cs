using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Core.Settings;
using PhoneCam.Outputs.Ndi;
using PhoneCam.Outputs.Rtsp;
using PhoneCam.Outputs.Srt;

namespace PhoneCam.App.ViewModels.Outputs;

/// <summary>Wyjście NDI (zdekodowany obraz + dźwięk).</summary>
public sealed class NdiViewModel : OutputViewModelBase
{
    private readonly NdiOutput _ndi;
    private readonly NdiSettings _cfg;

    public NdiViewModel(AppServices app) : this(app, new NdiOutput()) { }

    private NdiViewModel(AppServices app, NdiOutput ndi) : base(app, ndi)
    {
        _ndi = ndi;
        _cfg = app.Config.Outputs.Ndi;
        OpenDownloadCommand = new RelayCommand(() => OpenUrl(NdiOutput.RuntimeDownloadUrl));
        app.Connection.VideoConfigChanged += (_, c) => { if (c.Fps > 0) _ndi.SetFrameRate(c.Fps); };
    }

    public override string Title => "NDI";
    public string Attribution => NdiOutput.Attribution;
    public string DownloadUrl => NdiOutput.RuntimeDownloadUrl;
    public ICommand OpenDownloadCommand { get; }

    private bool? _runtime;
    public bool RuntimeAvailable => _runtime ??= _ndi.IsRuntimeAvailable;
    public string RuntimeMessage => RuntimeAvailable
        ? $"NDI Runtime {_ndi.RuntimeVersion}".Trim()
        : _ndi.RuntimeError ?? NdiOutput.MissingRuntimeMessage;

    public string SourceName
    {
        get => _cfg.SourceName;
        set { if (_cfg.SourceName == value) return; _cfg.SourceName = value; App.Settings.SaveSoon(); OnPropertyChanged(); }
    }

    /// <summary>Ponowne sprawdzenie runtime'u (np. po instalacji NDI Tools).</summary>
    public void RecheckRuntime()
    {
        _runtime = null;
        OnPropertiesChanged(nameof(RuntimeAvailable), nameof(RuntimeMessage));
    }

    protected override string? Validate()
    {
        RecheckRuntime();
        if (!RuntimeAvailable) return RuntimeMessage;
        if (App.Pipeline == null) return App.MediaError ?? "Dekoder wideo jest niedostępny.";
        return new NdiOutputOptions { SourceName = SourceName.Trim() }.Validate();
    }

    protected override bool StartCore()
    {
        var pipeline = App.Pipeline!;
        int fps = App.Connection.CurrentParams?.Fps ?? 30;
        bool ok = _ndi.Start(new NdiOutputOptions { SourceName = SourceName.Trim(), FrameRateNumerator = fps, FrameRateDenominator = 1 });
        if (ok)
        {
            pipeline.AddDecodedSink(_ndi);
            pipeline.AddAudioSink(_ndi);
        }
        return ok;
    }

    protected override void StopCore()
    {
        App.Pipeline?.RemoveDecodedSink(_ndi);
        App.Pipeline?.RemoveAudioSink(_ndi);
        _ndi.Stop();
    }

    protected override void SaveEnabled(bool enabled) => _cfg.Enabled = enabled;

    protected override IReadOnlyList<string> GetUrls() => new[] { $"{Environment.MachineName} ({SourceName.Trim()})" };

    internal static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("UI", $"Nie udało się otworzyć {url}", ex); }
    }
}

/// <summary>Serwer RTSP (H.264/H.265 bez ponownego kodowania).</summary>
public sealed class RtspViewModel : OutputViewModelBase
{
    private readonly RtspServerOutput _rtsp;
    private readonly RtspSettings _cfg;

    public RtspViewModel(AppServices app) : this(app, new RtspServerOutput()) { }

    private RtspViewModel(AppServices app, RtspServerOutput rtsp) : base(app, rtsp)
    {
        _rtsp = rtsp;
        _cfg = app.Config.Outputs.Rtsp;
        _authMode = AuthModes.FirstOrDefault(o => o.Value == _cfg.AuthMode) ?? AuthModes[0];
    }

    public override string Title => "RTSP";

    public ObservableCollection<Option<string>> AuthModes { get; } = new()
    {
        new("none", "Bez logowania"), new("basic", "Basic"), new("digest", "Digest (zalecane)"),
    };

    public double Port { get => _cfg.Port; set { _cfg.Port = (int)value; Save(); } }
    public string Path { get => _cfg.Path; set { _cfg.Path = value; Save(); } }
    public string Username { get => _cfg.Username; set { _cfg.Username = value; Save(); } }
    public string Password { get => _cfg.Password; set { _cfg.Password = value; Save(); } }
    public bool LocalhostOnly { get => _cfg.LocalhostOnly; set { _cfg.LocalhostOnly = value; Save(); } }

    private Option<string> _authMode;
    public Option<string> AuthMode
    {
        get => _authMode;
        set
        {
            if (value == null || !Set(ref _authMode, value)) return;
            _cfg.AuthMode = value.Value;
            OnPropertyChanged(nameof(NeedsCredentials));
            Save();
        }
    }

    public bool NeedsCredentials => _authMode.Value != "none";

    private void Save([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        App.Settings.SaveSoon();
        OnPropertyChanged(name);
    }

    private RtspServerOptions BuildOptions() => new()
    {
        Port = _cfg.Port,
        Path = _cfg.Path,
        AuthMode = _cfg.AuthMode switch { "basic" => RtspAuthMode.Basic, "digest" => RtspAuthMode.Digest, _ => RtspAuthMode.None },
        Username = _cfg.Username.Trim(),
        Password = _cfg.Password,
        LocalhostOnly = _cfg.LocalhostOnly,
    };

    protected override string? Validate() => _cfg.Port < 1 ? "Port RTSP musi być z zakresu 1–65535." : BuildOptions().Validate();

    protected override bool StartCore()
    {
        bool ok = _rtsp.Start(BuildOptions());
        if (ok) App.Connection.AddSink(_rtsp);
        return ok;
    }

    protected override void StopCore()
    {
        App.Connection.RemoveSink(_rtsp);
        _rtsp.Stop();
    }

    protected override void SaveEnabled(bool enabled) => _cfg.Enabled = enabled;

    protected override IReadOnlyList<string> GetUrls() => _rtsp.GetUrls();
}

/// <summary>Wyjście SRT (MPEG-TS, tryb caller albo listener).</summary>
public sealed class SrtViewModel : OutputViewModelBase
{
    private readonly SrtOutput _srt;
    private readonly SrtSettings _cfg;

    public SrtViewModel(AppServices app) : this(app, new SrtOutput()) { }

    private SrtViewModel(AppServices app, SrtOutput srt) : base(app, srt)
    {
        _srt = srt;
        _cfg = app.Config.Outputs.Srt;
        _mode = Modes.FirstOrDefault(o => o.Value == _cfg.Mode) ?? Modes[0];
    }

    public override string Title => "SRT";

    public ObservableCollection<Option<string>> Modes { get; } = new()
    {
        new("listener", "Listener – odbiorca łączy się z komputerem"),
        new("caller", "Caller – komputer łączy się z odbiorcą"),
    };

    private Option<string> _mode;
    public Option<string> Mode
    {
        get => _mode;
        set
        {
            if (value == null || !Set(ref _mode, value)) return;
            _cfg.Mode = value.Value;
            OnPropertyChanged(nameof(IsCaller));
            App.Settings.SaveSoon();
        }
    }

    public bool IsCaller => _mode.Value == "caller";

    public string Host { get => _cfg.Host; set { _cfg.Host = value; Save(); } }
    public double Port { get => _cfg.Port; set { _cfg.Port = (int)value; Save(); } }
    public double LatencyMs { get => _cfg.LatencyMs; set { _cfg.LatencyMs = (int)value; Save(); } }
    public string Passphrase { get => _cfg.Passphrase; set { _cfg.Passphrase = value; Save(); } }
    public string StreamId { get => _cfg.StreamId; set { _cfg.StreamId = value; Save(); } }

    private void Save([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        App.Settings.SaveSoon();
        OnPropertyChanged(name);
    }

    private SrtOutputOptions BuildOptions() => new()
    {
        Mode = _cfg.Mode == "caller" ? SrtMode.Caller : SrtMode.Listener,
        Host = _cfg.Host.Trim(),
        Port = _cfg.Port,
        LatencyMs = _cfg.LatencyMs,
        Passphrase = _cfg.Passphrase,
        StreamId = _cfg.StreamId.Trim(),
    };

    protected override string? Validate() => BuildOptions().Validate();

    protected override bool StartCore()
    {
        bool ok = _srt.Start(BuildOptions());
        if (ok) App.Connection.AddSink(_srt);
        return ok;
    }

    protected override void StopCore()
    {
        App.Connection.RemoveSink(_srt);
        _srt.Stop();
    }

    protected override void SaveEnabled(bool enabled) => _cfg.Enabled = enabled;

    protected override IReadOnlyList<string> GetUrls() => _srt.GetUrls();
}
