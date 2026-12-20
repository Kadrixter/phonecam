using System.Runtime.InteropServices;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Ndi;

/// <summary>Ustawienia wyjścia NDI.</summary>
public sealed record NdiOutputOptions
{
    /// <summary>Nazwa źródła NDI (odbiorcy widzą "KOMPUTER (nazwa)").</summary>
    public string SourceName { get; init; } = "PhoneCam";

    /// <summary>Grupy NDI (puste = domyślna grupa "public").</summary>
    public string Groups { get; init; } = "";

    /// <summary>Liczba klatek na sekundę zgłaszana odbiorcom (licznik/mianownik).</summary>
    public int FrameRateNumerator { get; init; } = 30;
    public int FrameRateDenominator { get; init; } = 1;

    /// <summary>Czy wysyłać dźwięk.</summary>
    public bool SendAudio { get; init; } = true;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(SourceName)) return "Podaj nazwę źródła NDI.";
        if (SourceName.Length > 100) return "Nazwa źródła NDI może mieć najwyżej 100 znaków.";
        if (FrameRateNumerator <= 0 || FrameRateDenominator <= 0) return "Niepoprawna liczba klatek na sekundę dla NDI.";
        return null;
    }
}

/// <summary>
/// Wyjście NDI: zdekodowane klatki NV12 (z <see cref="IDecodedVideoSink"/>) i audio float
/// (z <see cref="IDecodedAudioSink"/>) wysyłane przez runtime NDI 6 ładowany dynamicznie.
/// Wywołania sinka tylko kopiują dane do własnych buforów; wysyłka idzie w osobnym wątku.
/// Wideo: send_video_async_v2 – NDI trzyma bufor do następnego wywołania, więc bufory krążą
/// (wysyłany / gotowy / wolny), a przy zatorze gubiona jest najstarsza niewysłana klatka.
/// </summary>
public sealed unsafe class NdiOutput : OutputBase, IDecodedVideoSink, IDecodedAudioSink
{
    /// <summary>Atrybucja wymagana przez licencję NDI SDK – pokazać w UI obok opcji NDI.</summary>
    public const string Attribution = "NDI® is a registered trademark of Vizrt NDI AB.";

    /// <summary>Strona z NDI Tools / NDI Runtime.</summary>
    public const string RuntimeDownloadUrl = "https://ndi.video/tools/";

    public const string MissingRuntimeMessage =
        "Nie znaleziono NDI Runtime. Zainstaluj NDI Tools albo NDI Runtime ze strony https://ndi.video/tools/ i uruchom ponownie PhoneCam.";

    private const int MaxAudioChunks = 50;

    private readonly Func<(NdiRuntime? Runtime, string? Error)> _runtimeProvider;
    private readonly object _lifecycleGate = new();
    private readonly object _videoGate = new();
    private readonly Queue<VideoSlot> _free = new();
    private readonly Queue<AudioChunk> _audio = new();
    private readonly AutoResetEvent _wake = new(false);
    private NdiRuntime? _runtime;
    private string? _runtimeError;
    private bool _runtimeChecked;
    private VideoSlot? _pending;
    private VideoSlot? _inFlight;
    private int _slotCount;
    private IntPtr _sender;
    private IntPtr _nameUtf8;
    private IntPtr _groupsUtf8;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _sendAudio;
    private int _fpsN = 30, _fpsD = 1;
    private bool _gotFrame;

    public NdiOutput() : this(() => (NdiRuntime.Shared(out var e), e)) { }

    internal NdiOutput(Func<(NdiRuntime? Runtime, string? Error)> runtimeProvider) : base("NDI")
    {
        _runtimeProvider = runtimeProvider;
    }

    public override bool IsRunning => _running;

    public NdiOutputOptions Options { get; private set; } = new();

    /// <summary>Czy runtime NDI jest zainstalowany i działa. Gdy false – <see cref="RuntimeError"/> ma opis.</summary>
    public bool IsRuntimeAvailable => EnsureRuntime() != null;

    /// <summary>Opis problemu z runtime'em NDI (po polsku) albo null.</summary>
    public string? RuntimeError
    {
        get
        {
            EnsureRuntime();
            return _runtimeError;
        }
    }

    /// <summary>Wersja runtime'u NDI albo null, gdy go brak.</summary>
    public string? RuntimeVersion => EnsureRuntime()?.VersionString;

    private NdiRuntime? EnsureRuntime()
    {
        lock (_lifecycleGate)
        {
            if (!_runtimeChecked)
            {
                try { (_runtime, _runtimeError) = _runtimeProvider(); }
                catch (Exception ex)
                {
                    _runtime = null;
                    _runtimeError = "Nie udało się załadować NDI Runtime: " + ex.Message;
                }
                _runtimeChecked = true;
                if (_runtime != null) Log.Info(LogTag, $"NDI Runtime {_runtime.VersionString} z {_runtime.LibraryPath}");
            }
            return _runtime;
        }
    }

    /// <summary>Zmiana zgłaszanej liczby klatek (np. po zmianie FPS na telefonie), także w trakcie nadawania.</summary>
    public void SetFrameRate(int numerator, int denominator = 1)
    {
        if (numerator <= 0 || denominator <= 0) return;
        Volatile.Write(ref _fpsN, numerator);
        Volatile.Write(ref _fpsD, denominator);
    }

    /// <summary>Tworzy źródło NDI. Zwraca false (i ustawia Status), gdy brak runtime'u albo błąd – nie rzuca.</summary>
    public bool Start(NdiOutputOptions options)
    {
        lock (_lifecycleGate)
        {
            StopCore();
            var err = options.Validate();
            if (err != null)
            {
                SetStatus(OutputState.Error, err);
                return false;
            }
            var rt = EnsureRuntime();
            if (rt == null)
            {
                SetStatus(OutputState.Error, _runtimeError ?? MissingRuntimeMessage);
                return false;
            }
            Options = options;
            ResetCounters();
            SetFrameRate(options.FrameRateNumerator, options.FrameRateDenominator);
            _sendAudio = options.SendAudio;
            try
            {
                _nameUtf8 = Marshal.StringToCoTaskMemUTF8(options.SourceName.Trim());
                _groupsUtf8 = string.IsNullOrWhiteSpace(options.Groups) ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(options.Groups.Trim());
                var create = new NDIlib_send_create_t
                {
                    p_ndi_name = _nameUtf8,
                    p_groups = _groupsUtf8,
                    // Bez taktowania przez NDI – klatki przychodzą w tempie kamery, a send nie może blokować.
                    clock_video = false,
                    clock_audio = false,
                };
                _sender = rt.SendCreate(&create);
            }
            catch (Exception ex)
            {
                Log.Error(LogTag, "NDIlib_send_create", ex);
                _sender = IntPtr.Zero;
            }
            if (_sender == IntPtr.Zero)
            {
                FreeNames();
                SetStatus(OutputState.Error, "Nie udało się utworzyć źródła NDI (NDIlib_send_create).");
                return false;
            }
            _gotFrame = false;
            _running = true;
            _thread = new Thread(SendLoop) { IsBackground = true, Name = "NDI-send" };
            _thread.Start();
            SetStatus(OutputState.Waiting, $"NDI: źródło „{options.SourceName.Trim()}” gotowe – czekam na obraz");
            return true;
        }
    }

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
        if (!_running && _thread == null) return;
        _running = false;
        _wake.Set();
        if (_thread != null && !_thread.Join(3000)) Log.Warn(LogTag, "Wątek NDI nie zakończył się w ciągu 3 s");
        _thread = null;
        if (_sender != IntPtr.Zero && _runtime != null)
        {
            try
            {
                _runtime.SendVideoAsyncV2(_sender, null); // czeka, aż NDI odda ostatni bufor
                _runtime.SendDestroy(_sender);
            }
            catch (Exception ex) { Log.Error(LogTag, "NDIlib_send_destroy", ex); }
        }
        _sender = IntPtr.Zero;
        FreeNames();
        lock (_videoGate)
        {
            _pending = null;
            _inFlight = null;
            _free.Clear();
            _slotCount = 0;
            _audio.Clear();
        }
        SetClientCount(0);
    }

    private void FreeNames()
    {
        if (_nameUtf8 != IntPtr.Zero) Marshal.FreeCoTaskMem(_nameUtf8);
        if (_groupsUtf8 != IntPtr.Zero) Marshal.FreeCoTaskMem(_groupsUtf8);
        _nameUtf8 = _groupsUtf8 = IntPtr.Zero;
    }

    // ---- IDecodedVideoSink ----

    public void OnDecodedFrame(DecodedFrame frame)
    {
        if (!_running) return;
        try
        {
            if (frame.Width <= 0 || frame.Height <= 0) return;
            VideoSlot? slot;
            lock (_videoGate)
            {
                if (_free.Count > 0) slot = _free.Dequeue();
                else if (_slotCount < 3) { slot = new VideoSlot(); _slotCount++; }
                else if (_pending != null)
                {
                    slot = _pending;      // odbiorca nie nadąża – nadpisujemy niewysłaną klatkę
                    _pending = null;
                    AddDropped();
                }
                else return;
            }
            slot.CopyFrom(frame);
            lock (_videoGate)
            {
                if (_pending != null) { _free.Enqueue(_pending); AddDropped(); }
                _pending = slot;
            }
            _wake.Set();
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnDecodedFrame), ex);
        }
    }

    // ---- IDecodedAudioSink ----

    public void OnAudioSamples(ReadOnlySpan<float> interleaved, int channels, int sampleRate, long timestampUs)
    {
        if (!_running || !_sendAudio) return;
        try
        {
            if (channels <= 0 || sampleRate <= 0 || interleaved.Length < channels) return;
            int samples = interleaved.Length / channels;
            var planar = new float[samples * channels];
            for (int s = 0; s < samples; s++)
                for (int c = 0; c < channels; c++)
                    planar[c * samples + s] = interleaved[s * channels + c];
            lock (_videoGate)
            {
                if (_audio.Count >= MaxAudioChunks) { _audio.Dequeue(); AddDropped(); }
                _audio.Enqueue(new AudioChunk(planar, channels, samples, sampleRate, timestampUs));
            }
            _wake.Set();
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnAudioSamples), ex);
        }
    }

    private void SendLoop()
    {
        var rt = _runtime!;
        long nextConnCheck = 0;
        int lastConnections = -1;
        try
        {
            while (_running)
            {
                _wake.WaitOne(200);
                if (!_running) break;
                while (true)
                {
                    AudioChunk? a;
                    lock (_videoGate) a = _audio.Count > 0 ? _audio.Dequeue() : null;
                    if (a == null) break;
                    SendAudio(rt, a);
                }
                VideoSlot? v;
                lock (_videoGate)
                {
                    v = _pending;
                    _pending = null;
                }
                if (v != null) SendVideo(rt, v);

                long now = Environment.TickCount64;
                if (now >= nextConnCheck)
                {
                    nextConnCheck = now + 1000;
                    int n = rt.SendGetNoConnections(_sender, 0);
                    SetClientCount(Math.Max(0, n));
                    if (n != lastConnections || (_gotFrame && State == OutputState.Waiting))
                    {
                        lastConnections = n;
                        UpdateStatus(n);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, "Błąd wątku NDI", ex);
            SetStatus(OutputState.Error, "NDI: błąd wysyłania: " + ex.Message);
        }
    }

    private void UpdateStatus(int connections)
    {
        string name = Options.SourceName.Trim();
        if (!_gotFrame) SetStatus(OutputState.Waiting, $"NDI: źródło „{name}” gotowe – czekam na obraz");
        else SetStatus(OutputState.Running, $"NDI: nadaje jako „{name}” – odbiorców: {Math.Max(0, connections)}");
    }

    private void SendVideo(NdiRuntime rt, VideoSlot slot)
    {
        var f = new NDIlib_video_frame_v2_t
        {
            xres = slot.Width,
            yres = slot.Height,
            FourCC = NdiConstants.FourCCVideoNV12,
            frame_rate_N = Volatile.Read(ref _fpsN),
            frame_rate_D = Volatile.Read(ref _fpsD),
            picture_aspect_ratio = 0f, // 0 = piksele kwadratowe (xres/yres)
            frame_format_type = NdiConstants.FrameFormatProgressive,
            timecode = slot.TimestampUs * 10, // jednostki 100 ns
            p_data = slot.Pointer,
            line_stride_in_bytes = slot.Stride,
            p_metadata = IntPtr.Zero,
            timestamp = 0,
        };
        rt.SendVideoAsyncV2(_sender, &f);
        // Po powrocie NDI zwolniło poprzedni bufor (async trzyma tylko bieżący).
        lock (_videoGate)
        {
            if (_inFlight != null) _free.Enqueue(_inFlight);
            _inFlight = slot;
        }
        AddBytes(slot.Size);
        _gotFrame = true;
    }

    private void SendAudio(NdiRuntime rt, AudioChunk a)
    {
        fixed (float* p = a.Planar)
        {
            var f = new NDIlib_audio_frame_v2_t
            {
                sample_rate = a.SampleRate,
                no_channels = a.Channels,
                no_samples = a.Samples,
                timecode = a.TimestampUs * 10,
                p_data = (IntPtr)p,
                channel_stride_in_bytes = a.Samples * sizeof(float),
                p_metadata = IntPtr.Zero,
                timestamp = 0,
            };
            rt.SendAudioV2(_sender, &f);
        }
        AddBytes(a.Planar.Length * sizeof(float));
    }

    protected override void DisposeCore()
    {
        Stop();
        _wake.Dispose();
    }

    private sealed record AudioChunk(float[] Planar, int Channels, int Samples, int SampleRate, long TimestampUs);

    /// <summary>Bufor klatki NV12 w przypiętej pamięci (Y, potem UV, wspólny stride).</summary>
    private sealed class VideoSlot
    {
        private byte[] _buffer = Array.Empty<byte>();

        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Stride { get; private set; }
        public int Size { get; private set; }
        public long TimestampUs { get; private set; }
        public IntPtr Pointer { get; private set; }

        public void CopyFrom(DecodedFrame f)
        {
            int stride = (f.Width + 1) & ~1;
            int uvRows = (f.Height + 1) / 2;
            int size = stride * (f.Height + uvRows);
            if (_buffer.Length < size)
            {
                _buffer = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                Pointer = Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0);
            }
            var src = f.Buffer;
            int yBytes = Math.Min(stride, f.StrideY);
            for (int y = 0; y < f.Height; y++)
                Buffer.BlockCopy(src, y * f.StrideY, _buffer, y * stride, yBytes);
            int uvBytes = Math.Min(stride, f.StrideUV);
            int uvDst = stride * f.Height;
            for (int y = 0; y < uvRows; y++)
                Buffer.BlockCopy(src, f.OffsetUV + y * f.StrideUV, _buffer, uvDst + y * stride, uvBytes);
            Width = f.Width;
            Height = f.Height;
            Stride = stride;
            Size = size;
            TimestampUs = f.TimestampUs;
        }
    }
}
