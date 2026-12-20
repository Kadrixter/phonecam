using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Rtsp;

/// <summary>
/// Serwer RTSP udostępniający strumień z telefonu bez rekompresji (przepakowanie H.264/H.265/AAC do RTP).
/// Każdy klient ma własną kolejkę i wątek wysyłający; wolny klient gubi klatki do następnej kluczowej
/// i nie spowalnia innych. Transport: TCP interleaved albo UDP unicast.
/// Zmiana VIDEO_CONFIG z tym samym kodekiem: klienci zostają, nowe SPS/PPS idą w paśmie przed IDR
/// (dekodery same się przestawiają, także na inną rozdzielczość). Zmiana kodeka (H.264 &lt;-&gt; H.265)
/// albo parametrów audio: serwer rozłącza klientów, którzy muszą zrobić ponowny DESCRIBE
/// (VLC/OBS/ffplay robią to po ponownym otwarciu adresu; OBS z włączonym ponawianiem – sam).
/// </summary>
public sealed class RtspServerOutput : OutputBase, IMediaPacketSink
{
    private readonly object _lifecycleGate = new();
    private readonly object _connGate = new();
    private readonly object _mediaGate = new();
    private readonly ManualResetEventSlim _videoReady = new(false);
    private readonly MediaTimeline _timeline = new();

    private volatile RtspConnection[] _connections = Array.Empty<RtspConnection>();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private volatile bool _running;

    private VideoStreamConfig? _video;
    private IReadOnlyList<byte[]> _parameterSets = Array.Empty<byte[]>();
    private AudioStreamConfig? _audio;
    private uint _videoRtpOffset;
    private uint _audioRtpOffset;
    private uint _lastVideoRtp;
    private uint _lastAudioRtp;
    private DateTime _ntpBase;

    public RtspServerOutput() : base("RTSP") { }

    public override bool IsRunning => _running;

    /// <summary>Ustawienia z ostatniego Start.</summary>
    public RtspServerOptions Options { get; private set; } = new();

    /// <summary>Port, na którym faktycznie nasłuchuje serwer (0, gdy wyłączony).</summary>
    public int BoundPort { get; private set; }

    internal RtspAuthenticator? Authenticator { get; private set; }

    /// <summary>Adresy do pokazania w UI: rtsp://&lt;ip&gt;:&lt;port&gt;/&lt;ścieżka&gt; dla każdego adresu IPv4.</summary>
    public IReadOnlyList<string> GetUrls()
    {
        int port = BoundPort != 0 ? BoundPort : Options.Port;
        var path = Options.NormalizedPath;
        var addrs = Options.LocalhostOnly ? new[] { IPAddress.Loopback } : NetworkAddresses.GetIPv4Addresses();
        return addrs.Select(a => $"rtsp://{a}:{port}/{path}").ToList();
    }

    /// <summary>Uruchamia serwer. Zwraca false przy błędzie (opis w <see cref="OutputBase.Status"/>), nie rzuca.</summary>
    public bool Start(RtspServerOptions options)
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
            Options = options;
            ResetCounters();
            SetStatus(OutputState.Starting, "Uruchamianie serwera RTSP…");
            try
            {
                Authenticator = options.AuthMode == RtspAuthMode.None
                    ? null : new RtspAuthenticator(options.AuthMode, options.Username, options.Password);
                var listener = new TcpListener(options.LocalhostOnly ? IPAddress.Loopback : IPAddress.Any, options.Port);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start(32);
                _listener = listener;
                BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException ex)
            {
                _listener = null;
                string msg = ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                    ? $"Port {options.Port} jest zajęty przez inny program. Wybierz inny port RTSP."
                    : $"Nie udało się uruchomić serwera RTSP na porcie {options.Port}: {ex.Message}";
                SetStatus(OutputState.Error, msg);
                return false;
            }
            _cts = new CancellationTokenSource();
            _running = true;
            var token = _cts.Token;
            var l = _listener;
            _acceptTask = Task.Run(() => AcceptLoopAsync(l, token));
            UpdateStatus();
            return true;
        }
    }

    /// <summary>Zatrzymuje serwer i rozłącza wszystkich klientów.</summary>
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
        _running = false;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _listener?.Stop(); } catch (SocketException) { }
        _listener = null;
        foreach (var c in _connections) c.Close("zatrzymano serwer");
        try { _acceptTask?.Wait(2000); } catch (AggregateException) { }
        _acceptTask = null;
        _cts?.Dispose();
        _cts = null;
        lock (_connGate) _connections = Array.Empty<RtspConnection>();
        BoundPort = 0;
        SetClientCount(0);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested) break;
                Log.Warn(LogTag, "Błąd accept", ex);
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            try
            {
                if (_connections.Length >= Options.MaxClients)
                {
                    Log.Warn(LogTag, $"Odrzucono klienta {socket.RemoteEndPoint}: osiągnięto limit {Options.MaxClients}");
                    socket.Close();
                    continue;
                }
                var conn = new RtspConnection(this, socket);
                lock (_connGate) _connections = _connections.Append(conn).ToArray();
                conn.Start();
                Log.Info(LogTag, $"Nowe połączenie RTSP z {conn.Remote}");
                UpdateStatus();
            }
            catch (Exception ex)
            {
                Log.Error(LogTag, "Nie udało się obsłużyć nowego połączenia", ex);
                try { socket.Close(); } catch (SocketException) { }
            }
        }
    }

    // ---- wywołania od połączeń ----

    internal void OnConnectionClosed(RtspConnection conn)
    {
        lock (_connGate) _connections = _connections.Where(c => c != conn).ToArray();
        if (_running) UpdateStatus();
    }

    internal void OnConnectionStateChanged(bool startedPlaying)
    {
        UpdateStatus();
        if (startedPlaying) RequestKeyFrame();
    }

    internal void OnClientNeedsKeyFrame() => RequestKeyFrame();

    internal void CountBytes(long n) => AddBytes(n);

    internal void CountDropped(long n) => AddDropped(n);

    /// <summary>Konfiguracja do DESCRIBE; czeka do <paramref name="timeoutMs"/> na pierwszy VIDEO_CONFIG.</summary>
    internal bool TryGetStreamInfo(int timeoutMs, out VideoStreamConfig? video, out AudioStreamConfig? audio)
    {
        if (!_videoReady.Wait(timeoutMs)) { video = null; audio = null; return false; }
        lock (_mediaGate)
        {
            video = _video;
            audio = _audio;
            return video != null;
        }
    }

    /// <summary>Bieżące znaczniki RTP (do nagłówka RTP-Info).</summary>
    internal uint CurrentRtpTime(int track)
    {
        lock (_mediaGate) return track == SdpBuilder.VideoTrack ? _lastVideoRtp : _lastAudioRtp;
    }

    /// <summary>Czas zegarowy (NTP w SR) odpowiadający danemu czasowi mediów.</summary>
    internal DateTime WallClockFor(long mediaUs)
    {
        lock (_mediaGate) return _ntpBase.AddTicks(mediaUs * 10);
    }

    private void UpdateStatus()
    {
        if (!_running) return;
        var conns = _connections;
        int playing = conns.Count(c => c.IsPlaying);
        SetClientCount(playing);
        bool hasVideo;
        lock (_mediaGate) hasVideo = _video != null;
        string where = $"Serwer RTSP na porcie {BoundPort}";
        if (!hasVideo) SetStatus(OutputState.Waiting, $"{where} – czekam na obraz z telefonu");
        else if (playing == 0) SetStatus(OutputState.Waiting, $"{where} – brak odbiorców");
        else SetStatus(OutputState.Running, $"{where} – odbiorców: {playing}");
    }

    // ---- IMediaPacketSink ----

    public void OnVideoConfig(VideoStreamConfig config) => Guard(nameof(OnVideoConfig), () =>
    {
        bool codecChanged;
        lock (_mediaGate)
        {
            codecChanged = _video != null && _video.Codec != config.Codec;
            if (_video == null)
            {
                _videoRtpOffset = RandomUInt();
                _audioRtpOffset = RandomUInt();
                _ntpBase = DateTime.UtcNow;
            }
            _video = config;
            _parameterSets = NalTools.ParameterSets(config.Codec, config.CodecConfig);
        }
        _videoReady.Set();
        foreach (var c in _connections)
        {
            if (c.NegotiatedCodec is { } codec && codec != config.Codec)
                c.Close($"zmiana kodeka na {config.Codec} – klient musi połączyć się ponownie");
        }
        if (codecChanged) Log.Info(LogTag, $"Zmiana kodeka na {config.Codec}, rozłączono dotychczasowych klientów");
        UpdateStatus();
    });

    public void OnVideoPacket(in VideoPacket packet)
    {
        try
        {
            VideoStreamConfig? video;
            IReadOnlyList<byte[]> ps;
            uint rtp;
            long mediaUs;
            lock (_mediaGate)
            {
                video = _video;
                if (video == null || packet.ConfigId != video.ConfigId) return;
                ps = _parameterSets;
                mediaUs = _timeline.ToMediaUs(packet.TimestampUs);
                rtp = unchecked(_videoRtpOffset + (uint)(mediaUs * 90 / 1000));
                _lastVideoRtp = rtp;
            }
            var conns = _connections;
            if (!conns.Any(c => c.IsPlaying)) return;
            var au = NalTools.WithParameterSets(video.Codec, packet.Data, packet.IsKey, ps);
            var chunks = RtpPacketizer.PacketizeVideo(video.Codec, au.Span, Options.MaxRtpPayload);
            if (chunks.Count == 0) return;
            var unit = new RtpMediaUnit(SdpBuilder.VideoTrack, packet.IsKey, rtp, mediaUs, chunks);
            foreach (var c in conns) if (c.IsPlaying) c.Enqueue(unit);
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnVideoPacket), ex);
        }
    }

    public void OnAudioConfig(AudioStreamConfig config) => Guard(nameof(OnAudioConfig), () =>
    {
        bool changed;
        lock (_mediaGate)
        {
            changed = _audio != null && (_audio.SampleRate != config.SampleRate || _audio.Channels != config.Channels
                                         || !_audio.AudioSpecificConfig.AsSpan().SequenceEqual(config.AudioSpecificConfig));
            _audio = config;
        }
        if (!changed) return;
        foreach (var c in _connections)
            if (c.HasAudioTrack) c.Close("zmiana parametrów audio – klient musi połączyć się ponownie");
    });

    public void OnAudioPacket(in AudioPacket packet)
    {
        try
        {
            AudioStreamConfig? audio;
            uint rtp;
            long mediaUs;
            lock (_mediaGate)
            {
                audio = _audio;
                if (audio == null || _video == null || audio.SampleRate <= 0) return;
                mediaUs = _timeline.ToMediaUs(packet.TimestampUs);
                rtp = unchecked(_audioRtpOffset + (uint)(mediaUs * audio.SampleRate / 1_000_000));
                _lastAudioRtp = rtp;
            }
            var conns = _connections;
            if (!conns.Any(c => c.IsPlaying && c.HasAudioTrack)) return;
            var chunks = RtpPacketizer.PacketizeAac(packet.Data.Span, Options.MaxRtpPayload);
            if (chunks.Count == 0) return;
            var unit = new RtpMediaUnit(SdpBuilder.AudioTrack, false, rtp, mediaUs, chunks);
            foreach (var c in conns) if (c.IsPlaying && c.HasAudioTrack) c.Enqueue(unit);
        }
        catch (Exception ex)
        {
            ReportSinkError(nameof(OnAudioPacket), ex);
        }
    }

    public void OnStreamReset() => Guard(nameof(OnStreamReset), () =>
    {
        // Klienci zostają podłączeni i czekają na nową klatkę kluczową.
        foreach (var c in _connections) c.ResetQueue();
        if (_running && _connections.Any(c => c.IsPlaying))
            SetStatus(OutputState.Waiting, $"Serwer RTSP na porcie {BoundPort} – telefon rozłączony, odbiorcy czekają");
    });

    private static uint RandomUInt() => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));

    protected override void DisposeCore()
    {
        Stop();
        _videoReady.Dispose();
    }
}
