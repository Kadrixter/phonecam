using PhoneCam.App.Infrastructure;
using PhoneCam.Core;
using PhoneCam.Core.Adaptive;
using PhoneCam.Core.Connection;
using PhoneCam.Media;
using PhoneCam.Protocol;

namespace PhoneCam.App.Services;

/// <summary>
/// Adaptacyjny bitrate: co sekundę łączy statystyki dekodera i sesji w próbkę dla
/// <see cref="AdaptiveBitrateController"/> i wysyła telefonowi decyzje (source "abr").
/// Cel (sufit) ustawia panel parametrów – ABR nigdy go nie przekracza.
/// </summary>
public sealed class AbrService : ObservableObject
{
    private const string Tag = "ABR";
    private readonly AppServices _app;
    private readonly AdaptiveBitrateController _controller = new();
    private readonly object _gate = new();
    private StreamParams? _userTarget;
    private bool _enabled;
    private bool _sending;
    private string _statusText = "Wyłączony";

    public AbrService(AppServices app)
    {
        _app = app;
        _enabled = app.Config.Abr.Enabled;
        _controller.AllowModeChanges = app.Config.Abr.AllowModeChanges;
        if (app.Pipeline != null) app.Pipeline.StatsUpdated += OnStreamStats;
        app.Connection.SessionStarted += (_, _) => { lock (_gate) _controller.Reset(); };
        app.Connection.SessionEnded += (_, _) => Ui.Post(UpdateStatus);
        UpdateStatus();
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            _app.Config.Abr.Enabled = value;
            _app.Settings.SaveSoon();
            OnPropertyChanged();
            if (!value) RestoreTarget();
            else lock (_gate) _controller.Reset();
            UpdateStatus();
            TargetChanged?.Invoke();
        }
    }

    public bool AllowModeChanges
    {
        get => _controller.AllowModeChanges;
        set
        {
            if (_controller.AllowModeChanges == value) return;
            lock (_gate) _controller.AllowModeChanges = value;
            _app.Config.Abr.AllowModeChanges = value;
            _app.Settings.SaveSoon();
            OnPropertyChanged();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    /// <summary>Cel ABR do pokazania w panelu (bitrate/rozdzielczość/FPS), null gdy ABR wyłączony albo bez celu.</summary>
    public StreamParams? DisplayTarget
    {
        get
        {
            if (!_enabled) return null;
            lock (_gate)
            {
                if (_controller.TargetMode is not { } m) return null;
                return new StreamParams { Bitrate = _controller.TargetBitrate, Width = m.Width, Height = m.Height, Fps = m.Fps };
            }
        }
    }

    /// <summary>Zmienił się cel (do odświeżenia panelu). Wątek UI.</summary>
    public event Action? TargetChanged;

    /// <summary>Ustawia cel użytkownika (pełne parametry po zmianie). Wątek UI.</summary>
    public void SetUserTarget(StreamParams full)
    {
        _userTarget = full;
        Configure(full);
        // ABR mógł wcześniej obniżyć tryb/bitrate – telefon musi wrócić do nowego celu.
        if (_enabled) RestoreTarget();
    }

    /// <summary>Telefon sam obniżył parametry (np. temperatura) – nowy, tymczasowy sufit.</summary>
    public void ApplyPhoneLimit(StreamParams phoneParams)
    {
        if (_userTarget == null)
        {
            Configure(phoneParams);
            return;
        }
        var t = _userTarget;
        long userPixels = (long)(t.Width ?? 0) * (t.Height ?? 0) * (t.Fps ?? 0);
        long phonePixels = (long)(phoneParams.Width ?? 0) * (phoneParams.Height ?? 0) * (phoneParams.Fps ?? 0);
        var ceiling = phonePixels < userPixels ? phoneParams : t;
        ceiling = ceiling with { Bitrate = Math.Min(t.Bitrate ?? int.MaxValue, phoneParams.Bitrate ?? int.MaxValue) };
        Configure(ceiling);
    }

    /// <summary>Koniec ograniczenia telefonu – wraca cel użytkownika.</summary>
    public void ClearPhoneLimit()
    {
        if (_userTarget != null) Configure(_userTarget);
    }

    private void Configure(StreamParams p)
    {
        if (p.Width is not { } w || p.Height is not { } h || p.Fps is not { } fps || p.Bitrate is not { } br) return;
        var target = new AbrMode(w, h, fps);
        var cam = _app.Connection.Capabilities?.FindCamera(p.CameraId);
        var ladder = cam != null ? AdaptiveBitrateController.BuildLadder(cam, target) : Array.Empty<AbrMode>();
        lock (_gate) _controller.Configure(br, target, ladder);
        UpdateStatus();
        TargetChanged?.Invoke();
    }

    private void RestoreTarget()
    {
        var cur = _app.Connection.CurrentParams;
        StreamParams? target;
        lock (_gate)
        {
            if (_controller.TargetMode is not { } m || cur == null) return;
            target = new StreamParams { Bitrate = _controller.TargetBitrate, Width = m.Width, Height = m.Height, Fps = m.Fps };
        }
        var diff = cur.DiffTo(cur.Merge(target));
        if (diff.IsEmpty || !_app.Connection.IsConnected) return;
        Ui.Run(async () =>
        {
            try { await _app.Connection.SetParamsAsync(diff, ParamSources.Abr); }
            catch (PhoneCamException ex) { Log.Warn(Tag, $"Przywracanie celu: {ex.UserMessage}"); }
        });
    }

    private void OnStreamStats(StreamStats st)
    {
        // Wątek puli (co 1 s).
        if (!_enabled || _sending || !_app.Connection.IsConnected) return;
        var cur = _app.Connection.CurrentParams;
        var session = _app.Connection.Stats;
        if (cur == null) return;
        var sample = new AbrSample
        {
            Time = TimeSpan.FromTicks(PcClock.NowUs * 10),
            LatencyAvgMs = st.LatencyAvgMs,
            LatencyP95Ms = st.LatencyP95Ms,
            FramesDropped = st.FramesDroppedLastSecond,
            DecoderQueueDepth = st.DecoderQueueDepth,
            ReceiveQueueBytes = session?.ReceiveQueueBytes ?? 0,
            RttMs = session?.LastRttMs ?? -1,
            MinRttMs = session?.MinRttMs ?? -1,
            MissedPongs = session?.MissedPongs ?? 0,
            ReceivedKbps = st.ReceivedKbps,
            ReceivedFps = st.ReceivedFps,
            ConfiguredFps = st.ConfigFps > 0 ? st.ConfigFps : cur.Fps ?? 0,
        };
        AbrDecision? decision;
        lock (_gate)
        {
            if (_controller.TargetMode == null) return;
            decision = _controller.Update(sample);
        }
        Ui.Post(UpdateStatus);
        if (decision == null) return;

        var patch = new StreamParams { Bitrate = decision.Bitrate };
        if (decision.Mode is { } m)
            patch = patch with { Width = m.Width, Height = m.Height, Fps = m.Fps };
        patch = cur.DiffTo(cur.Merge(patch));
        if (patch.IsEmpty) return;
        _sending = true;
        Log.Info(Tag, $"{decision.Reason} -> bitrate {decision.Bitrate / 1e6:0.0} Mb/s{(decision.Mode is { } mm ? $", tryb {mm}" : "")}");
        _ = SendAsync(patch);
    }

    private async Task SendAsync(StreamParams patch)
    {
        try
        {
            await _app.Connection.SetParamsAsync(patch, ParamSources.Abr).ConfigureAwait(false);
        }
        catch (PhoneCamException ex)
        {
            Log.Warn(Tag, $"Telefon odrzucił zmianę ABR: {ex.UserMessage}");
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd wysyłania zmiany ABR", ex);
        }
        finally
        {
            _sending = false;
        }
    }

    private void UpdateStatus()
    {
        if (!_enabled)
        {
            StatusText = "Wyłączony – parametry tylko według ustawień";
            return;
        }
        string text;
        lock (_gate)
            text = _controller.TargetMode == null || !_app.Connection.IsConnected ? "Czeka na połączenie" : _controller.StatusText;
        StatusText = text;
    }
}
