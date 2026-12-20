using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Srt;

/// <summary>
/// Wyjście SRT: MPEG-TS (libavformat) po SRT (libsrt w FFmpeg), bez rekompresji.
/// Sink tylko kopiuje referencje do kolejki; muxowanie i wysyłka idą w osobnym wątku.
/// Caller: po rozłączeniu ponawia co <see cref="SrtOutputOptions.ReconnectDelayMs"/>.
/// Listener: po rozłączeniu odbiorcy od razu znowu nasłuchuje.
/// Nowy VIDEO_CONFIG (inny kodek/rozdzielczość/CSD) albo nowe audio: muxer jest zamykany i otwierany
/// ponownie na tym samym połączeniu (nowa wersja tablic PAT/PMT), od najbliższej klatki kluczowej.
/// </summary>
public sealed unsafe class SrtOutput : OutputBase, IMediaPacketSink
{
    private const long QueueMaxBytes = 16L * 1024 * 1024;
    private const int QueueMaxUnits = 1000;

    private readonly object _lifecycleGate = new();
    private readonly object _mediaGate = new();
    private readonly MediaTimeline _timeline = new();
    private readonly AVIOInterruptCB_callback _interruptCallback;

    private volatile DropToKeyQueue<SrtItem> _queue = new(QueueMaxBytes, QueueMaxUnits);
    private ManualResetEventSlim _stopEvent = new(false);
    private Thread? _worker;
    private volatile bool _abort;
    private volatile bool _connected;
    private volatile bool _running;
    private volatile bool _includeAudio;
    private long _lastOverflows;

    private VideoStreamConfig? _video;
    private IReadOnlyList<byte[]> _parameterSets = Array.Empty<byte[]>();
    private AudioStreamConfig? _audio;
    private Adts.AdtsParams _adts;

    public SrtOutput() : base("SRT")
    {
        _interruptCallback = InterruptCallback;
    }

    public override bool IsRunning => _running;

    /// <summary>Ustawienia z ostatniego Start.</summary>
    public SrtOutputOptions Options { get; private set; } = new();

    /// <summary>Adresy dla odbiorcy (do pokazania w UI).</summary>
    public IReadOnlyList<string> GetUrls() => Options.GetReceiverUrls();

    /// <summary>Uruchamia wyjście. Zwraca false przy błędzie ustawień/FFmpeg (opis w Status), nie rzuca.</summary>
    public bool Start(SrtOutputOptions options)
    {
        var err = options.Validate();
        if (err != null)
        {
            SetStatus(OutputState.Error, err);
            return false;
        }
        Options = options;
        string what = options.Mode == SrtMode.Listener
            ? $"SRT: czekam na odbiorcę na porcie {options.Port}"
            : $"SRT: łączenie z {options.Host}:{options.Port}…";
        return StartCore(options.BuildUrl(), options.BuildAvOptions(), reconnect: true, options.IncludeAudio,
            options.ReconnectDelayMs, what);
    }

    /// <summary>
    /// Start z dowolnym adresem AVIO (np. "file:x.ts") – ten sam kod muxujący co dla SRT.
    /// Bez ponawiania: po zakończeniu sesji wyjście się wyłącza. Używane w testach.
    /// </summary>
    internal bool StartRaw(string url, Dictionary<string, string> avOptions, bool includeAudio) =>
        StartCore(url, avOptions, reconnect: false, includeAudio, 1000, "Otwieranie " + url);

    private bool StartCore(string url, Dictionary<string, string> avOptions, bool reconnect, bool includeAudio, int delayMs, string waitingText)
    {
        lock (_lifecycleGate)
        {
            StopCore();
            if (!FFmpegLoader.TryLoad(out var ffErr))
            {
                SetStatus(OutputState.Error, "SRT niedostępne: " + ffErr);
                return false;
            }
            ResetCounters();
            _abort = false;
            _includeAudio = includeAudio;
            _stopEvent.Dispose();
            _stopEvent = new ManualResetEventSlim(false);
            _queue = new DropToKeyQueue<SrtItem>(QueueMaxBytes, QueueMaxUnits);
            _lastOverflows = 0;
            _running = true;
            SetStatus(OutputState.Starting, waitingText);
            var session = new WorkerSettings(url, avOptions, reconnect, includeAudio, delayMs, waitingText);
            _worker = new Thread(() => WorkerLoop(session)) { IsBackground = true, Name = "SRT-worker" };
            _worker.Start();
            return true;
        }
    }

    /// <summary>Zatrzymuje wyjście (przerywa także czekanie na odbiorcę).</summary>
    public void Stop()
    {
        lock (_lifecycleGate)
        {
            StopCore();
            SetStatus(OutputState.Stopped, "Wyłączone");
        }
    }

    private void StopCore()
    {
        _abort = true;
        _connected = false;
        _stopEvent.Set();
        _queue.Complete();
        var w = _worker;
        if (w != null && w != Thread.CurrentThread && !w.Join(5000))
            Log.Warn(LogTag, "Wątek SRT nie zakończył się w ciągu 5 s");
        _worker = null;
        _running = false;
        SetClientCount(0);
    }

    /// <summary>Wołane przez FFmpeg w trakcie blokujących operacji: 1 = przerwij.</summary>
    private int InterruptCallback(void* opaque) => _abort ? 1 : 0;

    private sealed record WorkerSettings(string Url, Dictionary<string, string> Options, bool Reconnect,
        bool IncludeAudio, int DelayMs, string WaitingText);

    private void WorkerLoop(WorkerSettings s)
    {
        try
        {
            while (!_abort)
            {
                SetStatus(OutputState.Waiting, s.WaitingText);
                AVIOContext* pb = null;
                int ret = OpenAvio(s, &pb);
                if (ret < 0)
                {
                    if (_abort) break;
                    var msg = $"SRT: nie udało się {(s.Options.GetValueOrDefault("mode") == "listener" ? "rozpocząć nasłuchu" : "połączyć")}: {FfError.Describe(ret)}";
                    if (!s.Reconnect) { SetStatus(OutputState.Error, msg); break; }
                    SetStatus(OutputState.Error, $"{msg}. Ponowna próba za {s.DelayMs / 1000.0:0.#} s");
                    _stopEvent.Wait(s.DelayMs);
                    continue;
                }

                _queue.Reset();
                _timeline.Reset();
                _connected = true;
                SetClientCount(1);
                SetStatus(OutputState.Running, "SRT: połączono z odbiorcą");
                RequestKeyFrame();
                string reason = RunSession(pb);
                _connected = false;
                SetClientCount(0);
                ffmpeg.avio_closep(&pb);
                if (_abort) break;
                if (!s.Reconnect)
                {
                    SetStatus(OutputState.Stopped, "Zakończono: " + reason);
                    break;
                }
                bool listener = s.Options.GetValueOrDefault("mode") == "listener";
                SetStatus(OutputState.Error, $"SRT: odbiorca rozłączony ({reason}) – " +
                                             (listener ? "czekam na ponowne połączenie" : $"ponawianie za {s.DelayMs / 1000.0:0.#} s"));
                if (!listener) _stopEvent.Wait(s.DelayMs);
            }
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, "Nieoczekiwany błąd wątku SRT", ex);
            SetStatus(OutputState.Error, "SRT: błąd wewnętrzny: " + ex.Message);
        }
        finally
        {
            _connected = false;
            if (!_abort) _running = false;
        }
    }

    private int OpenAvio(WorkerSettings s, AVIOContext** pb)
    {
        AVDictionary* opts = null;
        foreach (var kv in s.Options) ffmpeg.av_dict_set(&opts, kv.Key, kv.Value, 0);
        var cb = new AVIOInterruptCB { callback = _interruptCallback, opaque = null };
        int ret = ffmpeg.avio_open2(pb, s.Url, ffmpeg.AVIO_FLAG_WRITE, &cb, &opts);
        ffmpeg.av_dict_free(&opts);
        return ret;
    }

    /// <summary>Pętla wysyłki dla jednego połączenia. Zwraca powód zakończenia.</summary>
    private string RunSession(AVIOContext* pb)
    {
        TsMuxer? mux = null;
        int tablesVersion = 0;
        long lastPos = pb->pos;
        try
        {
            while (!_abort)
            {
                if (!_queue.TryDequeue(out var item, 500) || item == null) continue;
                if (mux == null || !mux.Matches(item.Video, item.Audio))
                {
                    if (mux != null)
                    {
                        mux.Dispose();
                        mux = null;
                        tablesVersion = (tablesVersion + 1) & 31;
                        Log.Info(LogTag, "Zmiana konfiguracji strumienia – nowy muxer MPEG-TS");
                    }
                    // Nowy muxer zaczyna od klatki kluczowej, żeby odbiorca mógł od razu dekodować.
                    if (!(item.IsVideo && item.IsKeyFrame)) continue;
                    mux = TsMuxer.Open(pb, item.Video, item.Audio, tablesVersion, out var err);
                    if (mux == null) return "błąd muxera: " + err;
                }
                long media = _timeline.ToMediaUs(item.TimestampUs);
                int ret = item.IsVideo
                    ? mux.WriteVideo(item.Data.Span, media, item.IsKeyFrame)
                    : mux.WriteAudio(item.Data.Span, media);
                if (ret < 0) return _abort ? "zatrzymano" : FfError.Describe(ret);
                long pos = pb->pos;
                if (pos > lastPos) AddBytes(pos - lastPos);
                lastPos = pos;
            }
            return "zatrzymano";
        }
        finally
        {
            mux?.Dispose();
        }
    }

    // ---- IMediaPacketSink ----

    public void OnVideoConfig(VideoStreamConfig config) => Guard(nameof(OnVideoConfig), () =>
    {
        lock (_mediaGate)
        {
            _video = config;
            _parameterSets = NalTools.ParameterSets(config.Codec, config.CodecConfig);
        }
    });

    public void OnVideoPacket(in VideoPacket packet)
    {
        try
        {
            if (!_connected) return;
            VideoStreamConfig? video;
            AudioStreamConfig? audio;
            IReadOnlyList<byte[]> ps;
            lock (_mediaGate)
            {
                video = _video;
                audio = _includeAudio ? _audio : null;
                ps = _parameterSets;
            }
            if (video == null || video.ConfigId != packet.ConfigId) return;
            // SPS/PPS przed każdym IDR – odbiorca może dołączyć w dowolnym momencie.
            var data = NalTools.WithParameterSets(video.Codec, packet.Data, packet.IsKey, ps);
            Enqueue(new SrtItem(true, packet.IsKey, data, packet.TimestampUs, video, audio));
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnVideoPacket), ex);
        }
    }

    public void OnAudioConfig(AudioStreamConfig config) => Guard(nameof(OnAudioConfig), () =>
    {
        lock (_mediaGate)
        {
            _audio = config;
            _adts = Adts.ParseAudioSpecificConfig(config.AudioSpecificConfig, config.SampleRate, config.Channels);
        }
    });

    public void OnAudioPacket(in AudioPacket packet)
    {
        try
        {
            if (!_connected || !_includeAudio || packet.Data.Length == 0) return;
            VideoStreamConfig? video;
            AudioStreamConfig? audio;
            Adts.AdtsParams adts;
            lock (_mediaGate)
            {
                video = _video;
                audio = _audio;
                adts = _adts;
            }
            if (video == null || audio == null) return;
            var frame = Adts.Wrap(adts, packet.Data.Span);
            Enqueue(new SrtItem(false, false, frame, packet.TimestampUs, video, audio));
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnAudioPacket), ex);
        }
    }

    public void OnStreamReset() => Guard(nameof(OnStreamReset), () =>
    {
        _queue.Reset();
        if (_connected) SetStatus(OutputState.Waiting, "SRT: połączono z odbiorcą, telefon rozłączony – czekam na obraz");
    });

    private void Enqueue(SrtItem item)
    {
        var q = _queue;
        if (!q.Enqueue(item)) AddDropped();
        long overflows = q.Overflows;
        if (overflows != Interlocked.Exchange(ref _lastOverflows, overflows))
        {
            Log.Warn(LogTag, "Kolejka SRT przepełniona – odrzucono klatki do następnej kluczowej");
            RequestKeyFrame();
        }
        else if (State != OutputState.Running && _connected)
        {
            SetStatus(OutputState.Running, "SRT: połączono z odbiorcą");
        }
    }

    protected override void DisposeCore()
    {
        Stop();
        _stopEvent.Dispose();
    }

    /// <summary>Element kolejki SRT: dane i konfiguracja z chwili przyjęcia pakietu.</summary>
    private sealed class SrtItem : IQueuedUnit
    {
        public SrtItem(bool isVideo, bool isKey, ReadOnlyMemory<byte> data, long timestampUs, VideoStreamConfig video, AudioStreamConfig? audio)
        {
            IsVideo = isVideo;
            IsKeyFrame = isKey;
            Data = data;
            TimestampUs = timestampUs;
            Video = video;
            Audio = audio;
        }

        public bool IsVideo { get; }
        public bool IsKeyFrame { get; }
        public ReadOnlyMemory<byte> Data { get; }
        public long TimestampUs { get; }
        public VideoStreamConfig Video { get; }
        public AudioStreamConfig? Audio { get; }
        public int Size => Data.Length + 64;
    }
}
