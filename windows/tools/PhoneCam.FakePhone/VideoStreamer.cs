using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>
/// Parametry enkodera wynikające ze StreamParams. W SDR telefon sam obraca obraz (przy 90/270 zamienia
/// szerokość z wysokością) i wysyła rotation 0; w HDR obraz idzie prosto do enkodera, a obrót/odbicie
/// robi PC (PROTOCOL.md 3.2).
/// </summary>
internal readonly record struct EncoderSpec(VideoCodec Codec, int Width, int Height, int Fps, bool TenBit, int ConfigRotation, bool ConfigMirror)
{
    public static EncoderSpec From(StreamParams p)
    {
        bool hdr = p.Hdr == true;
        int w = p.Width ?? 1280, h = p.Height ?? 720, rot = p.Rotation ?? 0;
        if (!hdr && rot is 90 or 270) (w, h) = (h, w);
        return new EncoderSpec(Codecs.Parse(p.Codec) ?? VideoCodec.H264, w, h, p.Fps ?? 30, hdr, hdr ? rot : 0, hdr && p.Mirror == true);
    }
}

/// <summary>
/// Strumień wideo jednej sesji na osobnym wątku: tempo klatek wg FPS, obraz testowy, kodowanie sprzętowe,
/// ramki VIDEO_CONFIG / VIDEO_KEY / VIDEO_FRAME / HEARTBEAT. Zmiany parametrów (Apply) są podejmowane
/// przed następną klatką: rekonfiguracja = nowy enkoder + nowy VIDEO_CONFIG + klatka kluczowa.
/// </summary>
internal sealed class VideoStreamer
{
    private readonly Stream _out;
    private readonly EncoderSupport _encoders;
    private readonly Func<int> _nextConfigId;
    private readonly Action<string> _onConnectionLost;
    private readonly Action<string> _onEncoderError;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private StreamParams _params;
    private bool _rebuild = true;
    private bool _bitrateChanged;
    private bool _forceKey;
    private long _pauseUntilUs;
    private double _focusX = -1, _focusY = -1;
    private long _focusUntilUs;
    private volatile bool _stop;
    private volatile bool _sendEos;

    public VideoStreamer(Stream output, StreamParams initial, EncoderSupport encoders, Func<int> nextConfigId,
        Action<string> onConnectionLost, Action<string> onEncoderError)
    {
        _out = output;
        _params = initial;
        _encoders = encoders;
        _nextConfigId = nextConfigId;
        _onConnectionLost = onConnectionLost;
        _onEncoderError = onEncoderError;
        _thread = new Thread(Run) { IsBackground = true, Name = "FakePhone.Video", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    /// <summary>Nowe parametry. <paramref name="reconfigure"/> wymusza przebudowę enkodera i nowy VIDEO_CONFIG.</summary>
    public void Apply(StreamParams p, bool reconfigure)
    {
        lock (_gate)
        {
            if (p.Bitrate != _params.Bitrate) _bitrateChanged = true;
            if (reconfigure) _rebuild = true;
            _params = p;
        }
    }

    public void RequestKeyframe()
    {
        lock (_gate) _forceKey = true;
    }

    /// <summary>Przerwa w strumieniu (np. błąd kamery): tylko HEARTBEAT, potem nowy enkoder i VIDEO_CONFIG.</summary>
    public void Pause(TimeSpan duration)
    {
        lock (_gate)
        {
            _pauseUntilUs = PhoneClock.NowUs + (long)duration.TotalMicroseconds;
            _rebuild = true;
        }
    }

    /// <summary>Pokazuje punkt ostrości (tap_focus) na obrazie przez 1,5 s.</summary>
    public void ShowFocus(double x, double y)
    {
        lock (_gate)
        {
            _focusX = x;
            _focusY = y;
            _focusUntilUs = PhoneClock.NowUs + 1_500_000;
        }
    }

    /// <summary>Zatrzymuje wątek. <paramref name="endOfStream"/> – wyślij jeszcze END_OF_STREAM.</summary>
    public void Stop(bool endOfStream)
    {
        _sendEos = endOfStream;
        _stop = true;
        if (Thread.CurrentThread != _thread && _thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        TestPatternEncoder? enc = null;
        PatternRenderer? renderer = null;
        EncoderSpec spec = default;
        bool needRebuild = true, configPending = false, wasPaused = false;
        long frameIndex = 0, gopCounter = 0, next = 0;
        long streamStartUs = PhoneClock.NowUs, lastSendUs = PhoneClock.NowUs;
        long statsStartUs = PhoneClock.NowUs, statsFrames = 0, statsBytes = 0;
        int configId = 0;
        try
        {
            while (!_stop)
            {
                StreamParams p;
                bool forceKey, bitrateChanged;
                long pauseUntil;
                double fx, fy;
                long focusUntil;
                lock (_gate)
                {
                    p = _params;
                    needRebuild |= _rebuild;
                    _rebuild = false;
                    bitrateChanged = _bitrateChanged;
                    _bitrateChanged = false;
                    forceKey = _forceKey;
                    _forceKey = false;
                    pauseUntil = _pauseUntilUs;
                    fx = _focusX; fy = _focusY; focusUntil = _focusUntilUs;
                }

                long now = PhoneClock.NowUs;
                if (now < pauseUntil)
                {
                    if (!wasPaused)
                    {
                        enc?.Dispose();
                        enc = null;
                        wasPaused = true;
                    }
                    if (now - lastSendUs >= 1_000_000)
                    {
                        Write(VideoFrameType.Heartbeat, now, ReadOnlySpan<byte>.Empty);
                        lastSendUs = now;
                    }
                    Thread.Sleep(20);
                    continue;
                }
                wasPaused = false;

                int bitrate = p.Bitrate ?? Options.DefaultBitrate(p.Width ?? 1280, p.Height ?? 720);
                int gopFrames = Math.Max(1, (int)Math.Round((p.Fps ?? 30) * (p.KeyframeInterval ?? 1.0)));
                var want = EncoderSpec.From(p);
                if (enc == null || needRebuild || want != spec)
                {
                    enc?.Dispose();
                    enc = null;
                    var log = new List<string>();
                    string? preferred = want.Codec == VideoCodec.H264 ? _encoders.H264 : want.TenBit ? _encoders.H265Main10 : _encoders.H265;
                    enc = TestPatternEncoder.TryCreate(want.Codec, want.Width, want.Height, want.Fps, bitrate, gopFrames, want.TenBit, log, preferred);
                    if (enc == null)
                    {
                        var why = string.Join("; ", log);
                        Out.Error($"Nie da się uruchomić enkodera {Codecs.ToWire(want.Codec)} {want.Width}x{want.Height}@{want.Fps}: {why}");
                        _onEncoderError($"Nie udało się uruchomić enkodera {Codecs.ToWire(want.Codec)} {want.Width}x{want.Height}");
                        lock (_gate) _pauseUntilUs = PhoneClock.NowUs + 3_000_000;
                        needRebuild = true;
                        continue;
                    }
                    spec = want;
                    needRebuild = false;
                    configPending = true;
                    configId = _nextConfigId();
                    gopCounter = 0;
                    next = 0;
                    if (renderer == null || renderer.Width != spec.Width || renderer.Height != spec.Height)
                        renderer = new PatternRenderer(spec.Width, spec.Height);
                    Out.Info($"Enkoder {enc.Name}: {Codecs.ToWire(spec.Codec)} {spec.Width}x{spec.Height}@{spec.Fps} FPS, " +
                             $"{bitrate / 1000} kb/s{(spec.TenBit ? ", HDR (HLG, Main10)" : "")}, config_id {configId}");
                }
                else if (bitrateChanged && enc.Bitrate != bitrate)
                {
                    if (enc.TrySetBitrateLive(bitrate))
                    {
                        Out.Info($"Bitrate zmieniony na żywo: {bitrate / 1000} kb/s");
                    }
                    else
                    {
                        // Enkoder bez dynamicznej zmiany bitrate – nowy enkoder; VIDEO_CONFIG tylko gdy zmieniła się CSD.
                        var log = new List<string>();
                        var replacement = TestPatternEncoder.TryCreate(spec.Codec, spec.Width, spec.Height, spec.Fps, bitrate, gopFrames, spec.TenBit, log, enc.Name);
                        if (replacement != null)
                        {
                            bool sameCsd = enc.CodecConfig.Length > 0 && enc.CodecConfig.AsSpan().SequenceEqual(replacement.CodecConfig);
                            enc.Dispose();
                            enc = replacement;
                            if (!sameCsd)
                            {
                                configPending = true;
                                configId = _nextConfigId();
                            }
                            gopCounter = 0;
                            Out.Info($"Bitrate zmieniony (nowy enkoder {enc.Name}): {bitrate / 1000} kb/s{(sameCsd ? "" : $", nowy config_id {configId}")}");
                        }
                        else Out.Warn($"Nie udało się zmienić bitrate: {string.Join("; ", log)}");
                    }
                }

                // Tempo klatek.
                long period = 1_000_000 / Math.Max(1, spec.Fps);
                now = PhoneClock.NowUs;
                if (next == 0) next = now;
                long wait = next - now;
                if (wait > 0) SleepPrecise(next);
                else if (-wait > 3 * period) next = now; // za bardzo w tyle (np. przebudowa enkodera) – bez nadrabiania
                long ts = PhoneClock.NowUs; // "moment naświetlenia" w zegarze telefonu
                next += period;

                bool key = forceKey || configPending && gopCounter == 0 || gopCounter % gopFrames == 0;
                bool focusVisible = ts < focusUntil && fx >= 0;
                renderer!.Render(new PatternFrame(
                    frameIndex, (ts - streamStartUs) / 1e6, DateTime.Now, key, p.CameraId ?? "0", p.Ev ?? 0, p.Night == true,
                    p.Torch == true, p.Awb ?? AwbModes.Auto, p.Zoom ?? 1.0, !spec.TenBit && p.Mirror == true,
                    spec.Width, spec.Height, spec.Fps,
                    focusVisible ? fx : -1, focusVisible ? fy : -1));
                enc.Upload(renderer);
                var units = enc.Encode(ts, key);
                gopCounter = key ? 1 : gopCounter + 1;
                frameIndex++;

                foreach (var u in units)
                {
                    if (configPending)
                    {
                        if (!u.IsKey)
                        {
                            lock (_gate) _forceKey = true;
                            continue;
                        }
                        var cfg = new VideoStreamConfig(configId, spec.Codec, spec.Width, spec.Height, spec.Fps, bitrate,
                            spec.TenBit, spec.TenBit ? "hlg" : "sdr", spec.TenBit ? "bt2020" : "bt709", "limited",
                            spec.ConfigRotation, spec.ConfigMirror, enc.CodecConfigFrom(u.Data));
                        Write(VideoFrameType.VideoConfig, u.TimestampUs, VideoFrameWriter.BuildVideoConfigPayload(cfg));
                        configPending = false;
                    }
                    Write(u.IsKey ? VideoFrameType.VideoKey : VideoFrameType.VideoFrame, u.TimestampUs, u.Data);
                    lastSendUs = PhoneClock.NowUs;
                    statsFrames++;
                    statsBytes += u.Data.Length;
                }

                now = PhoneClock.NowUs;
                if (now - lastSendUs >= 1_000_000)
                {
                    Write(VideoFrameType.Heartbeat, now, ReadOnlySpan<byte>.Empty);
                    lastSendUs = now;
                }
                if (now - statsStartUs >= 15_000_000)
                {
                    double secs = (now - statsStartUs) / 1e6;
                    Out.Info($"Wideo: {statsFrames / secs:0.0} FPS, {statsBytes * 8 / secs / 1e6:0.00} Mb/s ({enc.Name} {spec.Width}x{spec.Height})");
                    statsStartUs = now;
                    statsFrames = 0;
                    statsBytes = 0;
                }
            }
            if (_sendEos) Write(VideoFrameType.EndOfStream, PhoneClock.NowUs, ReadOnlySpan<byte>.Empty);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException && _stop)
        {
            // Gniazdo zamknięte przy zatrzymaniu sesji.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _onConnectionLost($"kanał wideo zamknięty ({ex.GetType().Name})");
        }
        catch (Exception ex)
        {
            Out.Error($"Błąd strumienia wideo: {ex.GetType().Name}: {ex.Message}");
            _onConnectionLost("błąd strumienia wideo");
        }
        finally
        {
            enc?.Dispose();
        }
    }

    private void Write(VideoFrameType type, long ts, ReadOnlySpan<byte> payload)
    {
        _out.Write(VideoFrameWriter.Encode(type, ts, payload));
        _out.Flush();
    }

    private static void SleepPrecise(long targetUs)
    {
        long remaining = targetUs - PhoneClock.NowUs;
        if (remaining > 2500) Thread.Sleep((int)((remaining - 1500) / 1000));
        while (PhoneClock.NowUs < targetUs) Thread.SpinWait(64);
    }
}
