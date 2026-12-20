using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media.Audio;
using PhoneCam.Media.Cpu;
using PhoneCam.Media.Decoding;
using PhoneCam.Media.Gpu;
using PhoneCam.Protocol;

namespace PhoneCam.Media;

/// <summary>
/// Potok mediów PC: pakiety z sieci (IMediaPacketSink) -> kolejka -> dekoder (D3D11VA / programowy)
/// -> widoki <see cref="Rendering.VideoView"/> (GPU, bez kopiowania) i wyjście CPU NV12 dla odbiorców
/// <see cref="IDecodedVideoSink"/>; audio AAC -> <see cref="IDecodedAudioSink"/>.
/// Metody IMediaPacketSink nie blokują (tylko wstawiają do kolejek).
/// </summary>
public sealed unsafe class VideoPipeline : IMediaPacketSink, IDisposable
{
    private const string Tag = "Wideo";
    private const long KeyframeRequestIntervalUs = 1_000_000;
    private const int SoftwareFallbackErrors = 8;

    private readonly VideoPacketQueue _queue = new();
    private readonly StatsCollector _stats = new();
    private readonly Thread _thread;
    private readonly Timer _statsTimer;
    private readonly AudioDecoder _audio;
    private readonly object _gate = new();
    private IVideoFrameTarget[] _targets = Array.Empty<IVideoFrameTarget>();
    private DecodedSinkWorker? _sinkWorker;
    private volatile bool _stop;
    private bool _disposed;

    // Stan wątku dekodera.
    private GpuDevice? _gpu;
    private VideoDecoder? _decoder;
    private VideoStreamConfig? _config;
    private bool _needKey;
    private bool _forceSoftware;
    private int _consecutiveErrors;
    private int _lostGpuId;
    private int _staleConfigLogged = -1;
    private long _lastKeyRequestUs = -10_000_000;
    private long _framesDecoded;

    // Stan publiczny (czytany z innych wątków).
    private VideoStreamConfig? _publicConfig;
    private volatile string _decoderName = "";
    private volatile bool _hardware;
    private volatile string _gpuName = "";

    public VideoPipeline(IClockMapper? clockMapper = null)
    {
        FFmpegLoader.EnsureLoaded();
        ClockMapper = clockMapper;
        _audio = new AudioDecoder();
        _thread = new Thread(DecodeLoop) { IsBackground = true, Name = "PhoneCam.VideoDecode", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _statsTimer = new Timer(_ => PublishStats(), null, 1000, 1000);
    }

    // ------------------------------------------------------------------ konfiguracja

    /// <summary>Mapowanie zegara telefonu na PcClock (do opóźnienia end-to-end). Można podmienić w trakcie.</summary>
    public IClockMapper? ClockMapper { get; set; }

    /// <summary>Prośba o klatkę kluczową (UI podpina RequestKeyframe sesji). Wołane najwyżej raz na sekundę, z puli wątków.</summary>
    public Func<Task>? KeyframeRequester { get; set; }

    private volatile bool _preferHardware = true;

    /// <summary>
    /// Dekodowanie sprzętowe D3D11VA (domyślnie tak). Zmiana w trakcie strumienia od razu otwiera dekoder
    /// ponownie z bieżącą konfiguracją (i prosi telefon o klatkę kluczową).
    /// </summary>
    public bool PreferHardwareDecoding
    {
        get => _preferHardware;
        set
        {
            if (_preferHardware == value) return;
            _preferHardware = value;
            var cfg = CurrentConfig;
            if (cfg != null) _queue.EnqueueConfig(cfg);
        }
    }

    /// <summary>Ile klatek może czekać w kolejce dekodera, zanim zacznie się wyrzucanie (domyślnie 3).</summary>
    public int MaxQueuedFrames { get => _queue.MaxQueuedFrames; set => _queue.MaxQueuedFrames = Math.Max(1, value); }

    /// <summary>Jak długo najstarsza klatka może czekać w przepełnionej kolejce (domyślnie 100 ms).</summary>
    public TimeSpan MaxQueueDelay
    {
        get => TimeSpan.FromTicks(_queue.MaxQueueDelayUs * 10);
        set => _queue.MaxQueueDelayUs = Math.Max(0, value.Ticks / 10);
    }

    // ------------------------------------------------------------------ stan

    public VideoStreamConfig? CurrentConfig => Volatile.Read(ref _publicConfig);
    public string DecoderName => _decoderName;
    public bool IsHardwareDecoding => _hardware;
    public string GpuName => _gpuName;
    public long FramesDecodedTotal => Interlocked.Read(ref _framesDecoded);
    public StreamStats? LastStats { get; private set; }
    public AudioDecoder Audio => _audio;

    /// <summary>Migawka statystyk co 1 s (wątek puli).</summary>
    public event Action<StreamStats>? StatsUpdated;
    /// <summary>Dekoder przełączony na nową konfigurację (wątek dekodera – nie blokować).</summary>
    public event Action<VideoStreamConfig>? VideoConfigApplied;
    /// <summary>Strumień przerwany (wątek dekodera – nie blokować).</summary>
    public event Action? StreamResetApplied;

    // ------------------------------------------------------------------ odbiorcy

    public void AddDecodedSink(IDecodedVideoSink sink)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sinkWorker ??= new DecodedSinkWorker();
            _sinkWorker.Add(sink);
        }
    }

    public void RemoveDecodedSink(IDecodedVideoSink sink)
    {
        lock (_gate) _sinkWorker?.Remove(sink);
    }

    public void AddAudioSink(IDecodedAudioSink sink) => _audio.AddSink(sink);
    public void RemoveAudioSink(IDecodedAudioSink sink) => _audio.RemoveSink(sink);

    internal void AttachTarget(IVideoFrameTarget target)
    {
        lock (_gate)
        {
            if (Array.IndexOf(_targets, target) < 0) _targets = _targets.Append(target).ToArray();
        }
    }

    internal void DetachTarget(IVideoFrameTarget target)
    {
        lock (_gate) _targets = _targets.Where(t => !ReferenceEquals(t, target)).ToArray();
    }

    // ------------------------------------------------------------------ IMediaPacketSink (wątek sieci)

    public void OnVideoConfig(VideoStreamConfig config) => _queue.EnqueueConfig(config);

    public void OnVideoPacket(in VideoPacket packet)
    {
        var clock = ClockMapper;
        if (clock is { IsSynced: true })
            _stats.OnNetworkLatency((packet.ReceivedAtUs - clock.PhoneToPcUs(packet.TimestampUs)) / 1000.0);
        var r = _queue.EnqueuePacket(packet, PcClock.NowUs);
        _stats.OnReceived(packet.Data.Length, _queue.PacketCount);
        if (r.Dropped > 0)
        {
            _stats.OnDropped(r.Dropped);
            if (r.NeedKeyframe) Log.Warn(Tag, $"Dekoder nie nadąża – wyrzucono {r.Dropped} klatek, czekam na klatkę kluczową");
            if (r.NeedKeyframe || _queue.WaitingForKeyframe) RequestKeyframe("przepełniona kolejka dekodera");
        }
    }

    public void OnAudioConfig(AudioStreamConfig config) => _audio.OnConfig(config);
    public void OnAudioPacket(in AudioPacket packet) => _audio.OnPacket(packet);

    public void OnStreamReset()
    {
        _queue.EnqueueReset();
        _audio.Reset();
    }

    // ------------------------------------------------------------------ wątek dekodera

    private void DecodeLoop()
    {
        while (!_stop)
        {
            try
            {
                CheckDeviceLost();
                if (!_queue.TryDequeue(out var item, 100)) continue;
                switch (item.Kind)
                {
                    case QueueItemKind.Config: ApplyConfig(item.Config!); break;
                    case QueueItemKind.Reset: ApplyReset(); break;
                    case QueueItemKind.Packet: DecodePacket(item.Packet); break;
                }
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "Nieoczekiwany błąd w wątku dekodera", ex);
                _needKey = true;
                RequestKeyframe("błąd dekodera");
            }
        }
        CloseDecoder();
        _gpu?.Release();
        _gpu = null;
    }

    private void ApplyConfig(VideoStreamConfig cfg)
    {
        CloseDecoder();
        _config = cfg;
        _forceSoftware = false;
        _needKey = true;
        _consecutiveErrors = 0;
        Volatile.Write(ref _publicConfig, cfg);
        Log.Info(Tag, $"VIDEO_CONFIG #{cfg.ConfigId}: {cfg.Codec} {cfg.Width}x{cfg.Height} @{cfg.Fps}, {cfg.Bitrate / 1000} kb/s, " +
                      $"HDR={cfg.Hdr} ({cfg.Transfer}/{cfg.Primaries}/{cfg.Range}), obrót {cfg.Rotation}, lustro {cfg.Mirror}");
        EnsureGpu();
        OpenDecoder();
        try { VideoConfigApplied?.Invoke(cfg); }
        catch (Exception ex) { Log.Warn(Tag, "Obsługa VideoConfigApplied zgłosiła wyjątek", ex); }
    }

    private void ApplyReset()
    {
        CloseDecoder();
        _config = null;
        Volatile.Write(ref _publicConfig, null);
        lock (_gate) _sinkWorker?.Clear();
        foreach (var t in Volatile.Read(ref _targets))
        {
            try { t.OnStreamReset(); }
            catch (Exception ex) { Log.Warn(Tag, "Renderer zgłosił wyjątek przy resecie", ex); }
        }
        try { StreamResetApplied?.Invoke(); }
        catch (Exception ex) { Log.Warn(Tag, "Obsługa StreamResetApplied zgłosiła wyjątek", ex); }
    }

    private void EnsureGpu()
    {
        if (_gpu != null && !_gpu.IsRemoved) return;
        _gpu?.Release();
        _gpu = GpuDevice.TryCreate(out var err);
        _gpuName = _gpu?.AdapterName ?? "";
        if (_gpu == null) Log.Error(Tag, $"Brak urządzenia D3D11 – podgląd niedostępny, dekodowanie programowe. {err}");
    }

    private void OpenDecoder()
    {
        if (_config == null) return;
        bool wantHw = PreferHardwareDecoding && !_forceSoftware && _gpu is { IsWarp: false };
        try
        {
            _decoder = VideoDecoder.Open(_config, wantHw ? _gpu : null);
        }
        catch (Exception ex) when (wantHw)
        {
            Log.Warn(Tag, $"Nie udało się otworzyć dekodera sprzętowego ({ex.Message}) – przechodzę na programowy");
            try { _decoder = VideoDecoder.Open(_config, null); }
            catch (Exception ex2) { Log.Error(Tag, "Nie udało się otworzyć dekodera programowego", ex2); }
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Nie udało się otworzyć dekodera", ex);
        }
        _decoderName = _decoder?.Description ?? "brak dekodera";
        _hardware = _decoder is { HardwareRequested: true };
    }

    private void CloseDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
    }

    private void DecodePacket(in VideoPacket p)
    {
        if (_config == null || p.ConfigId != _config.ConfigId)
        {
            // Pakiet starej konfiguracji (albo przed pierwszym VIDEO_CONFIG) – nie do zdekodowania.
            if (_staleConfigLogged != p.ConfigId)
            {
                _staleConfigLogged = p.ConfigId;
                Log.Debug(Tag, $"Pominięto pakiet config_id={p.ConfigId}, aktualna konfiguracja {_config?.ConfigId.ToString() ?? "brak"}");
            }
            return;
        }
        if (_decoder == null) { _stats.OnDropped(1); return; }
        if (_needKey)
        {
            if (!p.IsKey)
            {
                _stats.OnDropped(1);
                RequestKeyframe("oczekiwanie na klatkę kluczową");
                return;
            }
            _needKey = false;
        }

        int ret = _decoder.Send(p.Data.Span, p.TimestampUs, p.IsKey);
        if (ret < 0 && ret != FFmpegUtil.ErrorEagain)
        {
            HandleDecodeError(ret, "wysłanie pakietu");
            return;
        }
        DrainFrames();
    }

    private void DrainFrames()
    {
        while (_decoder != null)
        {
            int ret = _decoder.Receive(out var frame);
            if (ret == FFmpegUtil.ErrorEagain || ret == ffmpeg.AVERROR_EOF) break;
            if (ret < 0) { HandleDecodeError(ret, "odbiór klatki"); break; }
            _consecutiveErrors = 0;
            if ((frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0)
            {
                ffmpeg.av_frame_free(&frame);
                _stats.OnDropped(1);
                continue;
            }
            _decoderName = _decoder.Description;
            _hardware = _decoder.IsHardware == true;
            var vf = new VideoFrame(frame, _gpu, _config!, PcClock.NowUs);
            try { Deliver(vf); }
            finally { vf.Release(); }
        }
    }

    private void Deliver(VideoFrame vf)
    {
        Interlocked.Increment(ref _framesDecoded);
        _stats.OnDecoded(LatencyMs(vf.TimestampUs));
        foreach (var t in Volatile.Read(ref _targets))
        {
            try { t.OnFrame(vf); }
            catch (Exception ex) { Log.Warn(Tag, "Renderer zgłosił wyjątek", ex); }
        }
        DecodedSinkWorker? worker;
        lock (_gate) worker = _sinkWorker;
        worker?.Offer(vf);
    }

    private void HandleDecodeError(int ret, string where)
    {
        _stats.OnDecodeError();
        _consecutiveErrors++;
        if (_consecutiveErrors <= 3 || _consecutiveErrors % 30 == 0)
            Log.Warn(Tag, $"Błąd dekodowania ({where}): {FFmpegUtil.ErrorText(ret)}, z rzędu: {_consecutiveErrors}");

        if (_gpu != null && _gpu.IsRemoved)
        {
            HandleDeviceLost();
            return;
        }
        if (_decoder is { HardwareRequested: true } && _consecutiveErrors >= SoftwareFallbackErrors)
        {
            Log.Warn(Tag, "Dekoder sprzętowy wielokrotnie zgłasza błędy – przełączam na dekodowanie programowe");
            CloseDecoder();
            _forceSoftware = true;
            OpenDecoder();
            _consecutiveErrors = 0;
        }
        else
        {
            _decoder?.Flush();
        }
        _needKey = true;
        RequestKeyframe("błąd dekodowania");
    }

    /// <summary>Wołane przez renderer, gdy Present/Blt zgłosi utratę urządzenia.</summary>
    internal void ReportDeviceLost(GpuDevice gpu) => Volatile.Write(ref _lostGpuId, gpu.Id);

    private void CheckDeviceLost()
    {
        int id = Interlocked.Exchange(ref _lostGpuId, 0);
        if (id != 0 && _gpu != null && _gpu.Id == id) HandleDeviceLost();
    }

    private void HandleDeviceLost()
    {
        Log.Warn(Tag, $"Utracono urządzenie GPU \"{_gpu?.AdapterName}\" – odtwarzam urządzenie i dekoder");
        CloseDecoder();
        _gpu?.Release();
        _gpu = null;
        EnsureGpu();
        OpenDecoder();
        _needKey = true;
        RequestKeyframe("odtworzenie urządzenia GPU");
    }

    private void RequestKeyframe(string reason)
    {
        long now = PcClock.NowUs;
        long last = Interlocked.Read(ref _lastKeyRequestUs);
        if (now - last < KeyframeRequestIntervalUs) return;
        if (Interlocked.CompareExchange(ref _lastKeyRequestUs, now, last) != last) return;
        _stats.OnKeyframeRequested();
        var req = KeyframeRequester;
        Log.Debug(Tag, $"Prośba o klatkę kluczową: {reason}");
        if (req == null) return;
        AsyncRunner.FireAndForget(req, Tag, "Prośba o klatkę kluczową nie powiodła się");
    }

    // ------------------------------------------------------------------ statystyki

    private double? LatencyMs(long phoneTimestampUs)
    {
        var clock = ClockMapper;
        if (clock == null || !clock.IsSynced) return null;
        return (PcClock.NowUs - clock.PhoneToPcUs(phoneTimestampUs)) / 1000.0;
    }

    /// <summary>Wołane przez renderer po Present (statystyki wyświetlania i opóźnienia).</summary>
    internal void OnFramePresented(VideoFrame frame)
    {
        if (!frame.MarkPresented()) return;
        _stats.OnDisplayed(LatencyMs(frame.TimestampUs));
    }

    private void PublishStats()
    {
        if (_stop) return;
        try
        {
            var cfg = CurrentConfig;
            var clock = ClockMapper;
            var s = _stats.Snapshot(x => x with
            {
                DecoderQueueDepth = _queue.PacketCount,
                DecoderName = _decoderName,
                HardwareDecoding = _hardware,
                GpuName = _gpuName,
                Width = cfg?.Width ?? 0,
                Height = cfg?.Height ?? 0,
                Codec = cfg?.Codec,
                Hdr = cfg?.Hdr ?? false,
                ConfigFps = cfg?.Fps ?? 0,
                ConfigBitrate = cfg?.Bitrate ?? 0,
                AudioPacketsTotal = _audio.PacketsTotal,
                AudioPacketsDropped = _audio.PacketsDropped,
            }, clock is { IsSynced: true });
            LastStats = s;
            StatsUpdated?.Invoke(s);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Błąd przy publikowaniu statystyk", ex);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop = true;
        _statsTimer.Dispose();
        _queue.Close();
        if (!_thread.Join(5000)) Log.Warn(Tag, "Wątek dekodera nie zakończył się w 5 s");
        DecodedSinkWorker? worker;
        lock (_gate) { worker = _sinkWorker; _sinkWorker = null; _targets = Array.Empty<IVideoFrameTarget>(); }
        worker?.Dispose();
        _audio.Dispose();
    }
}
