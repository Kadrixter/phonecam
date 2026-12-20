using System.Globalization;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core.Connection;
using PhoneCam.Media;
using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>Statystyki na żywo: FPS, opóźnienie, bitrate, zgubione klatki, dekoder, RTT, temperatura i bateria telefonu.</summary>
public sealed class StatsViewModel : ObservableObject
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private readonly AppServices _app;
    private StreamStats? _stream;
    private SessionStats? _session;

    public StatsViewModel(AppServices app, AbrService abr)
    {
        _app = app;
        Abr = abr;
        if (app.Pipeline != null) app.Pipeline.StatsUpdated += s => Ui.Post(() => { _stream = s; Update(); });
        app.Connection.StatsUpdated += (_, s) => Ui.Post(() => { _session = s; if (app.Pipeline == null) Update(); });
        app.Connection.EventReceived += (_, e) => Ui.Post(() => OnPhoneEvent(e));
        app.Connection.SessionEnded += (_, _) => Ui.Post(Clear);
        app.Connection.SessionStarted += (_, _) => Ui.Post(Clear);
        Clear();
    }

    public AbrService Abr { get; }

    private string _fps = "–", _latency = "–", _bitrate = "–", _dropped = "–", _decoder = "–", _rtt = "–",
        _video = "–", _thermal = "–", _battery = "–", _streamState = "";
    private bool _thermalWarning;
    private bool _hasData;

    public string Fps { get => _fps; private set => Set(ref _fps, value); }
    public string Latency { get => _latency; private set => Set(ref _latency, value); }
    public string Bitrate { get => _bitrate; private set => Set(ref _bitrate, value); }
    public string Dropped { get => _dropped; private set => Set(ref _dropped, value); }
    public string Decoder { get => _decoder; private set => Set(ref _decoder, value); }
    public string Rtt { get => _rtt; private set => Set(ref _rtt, value); }
    public string Video { get => _video; private set => Set(ref _video, value); }
    public string Thermal { get => _thermal; private set => Set(ref _thermal, value); }
    public string Battery { get => _battery; private set => Set(ref _battery, value); }
    public string StreamState { get => _streamState; private set => Set(ref _streamState, value); }
    public bool ThermalWarning { get => _thermalWarning; private set => Set(ref _thermalWarning, value); }
    public bool HasData { get => _hasData; private set => Set(ref _hasData, value); }

    /// <summary>Czy dekoder dostaje klatki (do decyzji, czy pokazać podgląd).</summary>
    public bool IsDecoding => _stream is { DecodedFps: > 0 } && _app.Connection.IsConnected;

    public event Action? Updated;

    private void Clear()
    {
        _stream = null;
        _session = null;
        Fps = Latency = Bitrate = Dropped = Rtt = Video = Thermal = Battery = "–";
        ThermalWarning = false;
        Decoder = _app.Pipeline == null ? "niedostępny (brak FFmpeg)" : "–";
        StreamState = "";
        HasData = false;
        Updated?.Invoke();
    }

    private void Update()
    {
        var st = _stream;
        var ss = _session ?? _app.Connection.Stats;
        if (!_app.Connection.IsConnected)
        {
            Updated?.Invoke();
            return;
        }
        HasData = true;
        if (st != null)
        {
            Fps = string.Format(Pl, "{0:0.#} / {1:0.#} kl/s", st.ReceivedFps, st.DisplayedFps > 0 ? st.DisplayedFps : st.DecodedFps);
            Latency = st.LatencyAvgMs is { } avg
                ? string.Format(Pl, "{0:0} ms (p95 {1:0} ms){2}", avg, st.LatencyP95Ms ?? avg, st.LatencyAtDisplay ? "" : ", bez ekranu")
                : st.ClockSynced ? "–" : "synchronizacja zegara...";
            Bitrate = st.ConfigBitrate > 0
                ? string.Format(Pl, "{0:0.0} z {1:0.0} Mb/s", st.ReceivedKbps / 1000.0, st.ConfigBitrate / 1_000_000.0)
                : FormatBitrate(st.ReceivedKbps * 1000);
            Dropped = string.Format(Pl, "{0}/s (łącznie {1})", st.FramesDroppedLastSecond, st.FramesDroppedTotal);
            Decoder = string.IsNullOrEmpty(st.DecoderName) ? "–"
                : $"{(st.HardwareDecoding ? "sprzętowy" : "programowy")}, {st.DecoderName}{(string.IsNullOrEmpty(st.GpuName) ? "" : $", {st.GpuName}")}";
            Video = st.Width > 0
                ? $"{st.Width} × {st.Height}, {st.ConfigFps} kl/s, {(st.Codec == VideoCodec.H265 ? "H.265" : "H.264")}{(st.Hdr ? ", HDR" : "")}"
                : "–";
        }
        else if (ss != null)
        {
            Fps = string.Format(Pl, "{0:0.#} kl/s (odebrane)", ss.VideoPacketsPerSecond);
            Bitrate = FormatBitrate(ss.VideoBytesPerSecond * 8.0);
        }
        if (ss != null)
            Rtt = ss.LastRttMs >= 0 ? string.Format(Pl, "{0:0} ms (min {1:0} ms){2}", ss.LastRttMs, ss.MinRttMs, ss.MissedPongs > 0 ? $", brak odpowiedzi: {ss.MissedPongs}" : "") : "–";
        Updated?.Invoke();
    }

    private static string FormatBitrate(double bps) =>
        bps >= 1_000_000 ? string.Format(Pl, "{0:0.0} Mb/s", bps / 1_000_000) : string.Format(Pl, "{0:0} kb/s", bps / 1000);

    private void OnPhoneEvent(PhoneEvent e)
    {
        switch (e)
        {
            case ThermalEvent t:
                Thermal = $"{char.ToUpper(t.Status.Label()[0])}{t.Status.Label()[1..]}" +
                          (t.BatteryTempC is { } temp ? string.Format(Pl, ", bateria {0:0.#} °C", temp) : "");
                ThermalWarning = t.IsWarning && t.Action != "restored";
                break;
            case BatteryEvent b:
                Battery = (b.Level >= 0 ? $"{b.Level}%" : "?") + (b.Charging ? ", ładowanie" : "") +
                          (b.TempC is { } bt ? string.Format(Pl, ", {0:0.#} °C", bt) : "");
                break;
            case StreamStateEvent s:
                StreamState = s.State switch
                {
                    "starting" => "Telefon uruchamia kamerę...",
                    "paused" => "Strumień wstrzymany na telefonie",
                    "stopped" => "Telefon zatrzymał strumień",
                    _ => "",
                };
                break;
        }
    }
}
