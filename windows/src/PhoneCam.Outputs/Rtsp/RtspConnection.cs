using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Rtsp;

/// <summary>
/// Jedno połączenie TCP klienta RTSP (z jedną sesją). Wątek czytający obsługuje żądania
/// (i pomija ramki '$' – RTCP od klienta w trybie interleaved), wątek wysyłający opróżnia
/// prywatną kolejkę RTP tego klienta.
/// </summary>
internal sealed partial class RtspConnection
{
    private const int SessionTimeoutSeconds = 60;
    private const long QueueMaxBytes = 16L * 1024 * 1024;
    private const int QueueMaxUnits = 1000;
    private const int DescribeWaitMs = 5000;

    private readonly RtspServerOutput _server;
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();
    private readonly DropToKeyQueue<RtpMediaUnit> _queue = new(QueueMaxBytes, QueueMaxUnits);
    private readonly TrackState?[] _tracks = new TrackState?[2];
    private readonly string _sessionId;
    private readonly string _basePath;
    private volatile bool _playing;
    private volatile int _negotiatedCodec = -1;
    private int _closed;
    private bool _authenticated;
    private long _lastActivity = Environment.TickCount64;
    private long _lastOverflows;

    public RtspConnection(RtspServerOutput server, Socket socket)
    {
        _server = server;
        _socket = socket;
        _socket.NoDelay = true;
        _socket.SendTimeout = 10_000;
        _stream = new NetworkStream(socket, ownsSocket: false);
        Remote = socket.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        _sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        _basePath = server.Options.NormalizedPath;
    }

    public IPEndPoint Remote { get; }

    public bool IsPlaying => _playing && Volatile.Read(ref _closed) == 0;

    public bool HasAudioTrack => Volatile.Read(ref _tracks[SdpBuilder.AudioTrack]) != null;

    /// <summary>Kodek z DESCRIBE/SETUP – przy zmianie kodeka na telefonie klient jest rozłączany.</summary>
    public VideoCodec? NegotiatedCodec => _negotiatedCodec < 0 ? null : (VideoCodec)_negotiatedCodec;

    public void Start()
    {
        new Thread(ReadLoop) { IsBackground = true, Name = $"RTSP-read {Remote}" }.Start();
        new Thread(SendLoop) { IsBackground = true, Name = $"RTSP-send {Remote}" }.Start();
    }

    public void Enqueue(RtpMediaUnit unit)
    {
        if (!_queue.Enqueue(unit)) _server.CountDropped(1);
        long overflows = _queue.Overflows;
        if (overflows != _lastOverflows)
        {
            // Klient nie nadąża: kolejka wyczyszczona, czeka na klatkę kluczową – poprośmy o nią.
            _lastOverflows = overflows;
            Log.Warn("RTSP", $"Klient {Remote} nie nadąża – odrzucono klatki do następnej kluczowej");
            _server.OnClientNeedsKeyFrame();
        }
    }

    public void ResetQueue() => _queue.Reset();

    private void Touch() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

    private void ReadLoop()
    {
        var buf = new byte[160 * 1024];
        int len = 0;
        string reason = "klient rozłączył się";
        try
        {
            while (Volatile.Read(ref _closed) == 0)
            {
                int n = _stream.Read(buf, len, buf.Length - len);
                if (n <= 0) break;
                len += n;
                Touch();
                int pos = 0;
                while (pos < len)
                {
                    if (buf[pos] == (byte)'$')
                    {
                        // Ramka interleaved od klienta (zwykle RTCP Receiver Report) – pomijamy.
                        if (len - pos < 4) break;
                        int frameLen = 4 + ((buf[pos + 2] << 8) | buf[pos + 3]);
                        if (len - pos < frameLen) break;
                        pos += frameLen;
                        continue;
                    }
                    var res = RtspRequest.TryParse(buf.AsSpan(pos, len - pos), out var req, out int consumed);
                    if (res == RtspParseResult.Incomplete) break;
                    if (res == RtspParseResult.Invalid)
                    {
                        Send(new RtspResponse(400), -1);
                        reason = "niepoprawne żądanie RTSP";
                        return;
                    }
                    pos += consumed;
                    Handle(req!);
                }
                if (pos > 0)
                {
                    Buffer.BlockCopy(buf, pos, buf, 0, len - pos);
                    len -= pos;
                }
                if (len == buf.Length)
                {
                    reason = "zbyt duże żądanie RTSP";
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // Zerwane połączenie.
        }
        catch (Exception ex)
        {
            Log.Error("RTSP", $"Błąd obsługi klienta {Remote}", ex);
            reason = "błąd wewnętrzny";
        }
        finally
        {
            Close(reason);
        }
    }

    private void Handle(RtspRequest req)
    {
        int cseq = req.CSeq;
        if (req.Version != "RTSP/1.0")
        {
            Send(new RtspResponse(505), cseq);
            return;
        }
        if (req.GetHeader("Require") is { Length: > 0 } require)
        {
            Send(new RtspResponse(551).With("Unsupported", require), cseq);
            return;
        }
        if (req.Method == "OPTIONS")
        {
            Send(new RtspResponse(200).With("Public", "OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, TEARDOWN, GET_PARAMETER, SET_PARAMETER"), cseq);
            return;
        }
        if (req.Method is not ("DESCRIBE" or "SETUP" or "PLAY" or "PAUSE" or "TEARDOWN" or "GET_PARAMETER" or "SET_PARAMETER"))
        {
            Send(new RtspResponse(501), cseq);
            return;
        }
        var auth = _server.Authenticator;
        if (auth != null && !_authenticated)
        {
            if (!auth.Verify(req.Method, req.GetHeader("Authorization")))
            {
                Send(new RtspResponse(401).With("WWW-Authenticate", auth.CreateChallenge()), cseq);
                return;
            }
            _authenticated = true;
        }
        switch (req.Method)
        {
            case "DESCRIBE": HandleDescribe(req, cseq); break;
            case "SETUP": HandleSetup(req, cseq); break;
            case "PLAY": HandlePlay(req, cseq); break;
            case "PAUSE": HandlePause(req, cseq); break;
            case "TEARDOWN": HandleTeardown(req, cseq); break;
            default:
                if (req.SessionId != null && req.SessionId != _sessionId) Send(new RtspResponse(454), cseq);
                else Send(WithSession(new RtspResponse(200)), cseq);
                break;
        }
    }

    private void HandleDescribe(RtspRequest req, int cseq)
    {
        if (!MatchPath(req.Uri, out int? track) || track != null)
        {
            Send(new RtspResponse(404), cseq);
            return;
        }
        if (!_server.TryGetStreamInfo(DescribeWaitMs, out var video, out var audio) || video == null)
        {
            Send(new RtspResponse(503).With("Retry-After", "5"), cseq);
            return;
        }
        _negotiatedCodec = (int)video.Codec;
        var local = (_socket.LocalEndPoint as IPEndPoint)?.Address;
        if (local != null && local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        var sdp = SdpBuilder.Build(video, audio, local?.ToString() ?? "0.0.0.0", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var resp = new RtspResponse(200)
        {
            ContentType = "application/sdp",
            Body = Encoding.UTF8.GetBytes(sdp),
        };
        resp.With("Content-Base", BaseUrl(req.Uri) + "/");
        Send(resp, cseq);
    }

    private void HandleSetup(RtspRequest req, int cseq)
    {
        if (!MatchPath(req.Uri, out int? track))
        {
            Send(new RtspResponse(404), cseq);
            return;
        }
        if (track == null)
        {
            Send(new RtspResponse(459), cseq);
            return;
        }
        if (req.SessionId != null && req.SessionId != _sessionId)
        {
            Send(new RtspResponse(454), cseq);
            return;
        }
        if (_playing)
        {
            Send(new RtspResponse(455).With("Allow", "PLAY, PAUSE, TEARDOWN, GET_PARAMETER"), cseq);
            return;
        }
        if (!_server.TryGetStreamInfo(_negotiatedCodec < 0 ? DescribeWaitMs : 0, out var video, out var audio) || video == null)
        {
            Send(new RtspResponse(503).With("Retry-After", "5"), cseq);
            return;
        }
        if (track is not (SdpBuilder.VideoTrack or SdpBuilder.AudioTrack) || (track == SdpBuilder.AudioTrack && audio == null))
        {
            Send(new RtspResponse(404), cseq);
            return;
        }
        if (_negotiatedCodec < 0) _negotiatedCodec = (int)video.Codec;

        var specs = RtspTransportSpec.ParseList(req.GetHeader("Transport") ?? "");
        var tcp = specs.FirstOrDefault(s => s.IsRtp && s.IsTcp);
        var udp = specs.FirstOrDefault(s => s.IsRtp && !s.IsTcp && !s.Multicast && s.ClientPort != null);
        TrackState state;
        string transport;
        int t = track.Value;
        if (tcp != null)
        {
            var ch = tcp.Interleaved ?? (2 * t, 2 * t + 1);
            state = TrackState.CreateTcp(t, ch.First, ch.Second);
            transport = $"RTP/AVP/TCP;unicast;interleaved={ch.First}-{ch.Second};ssrc={state.Ssrc:X8}";
        }
        else if (udp != null && _server.Options.AllowUdp)
        {
            var cp = udp.ClientPort!.Value;
            var remoteIp = Remote.Address.IsIPv4MappedToIPv6 ? Remote.Address.MapToIPv4() : Remote.Address;
            try { state = TrackState.CreateUdp(t, new IPEndPoint(remoteIp, cp.First), new IPEndPoint(remoteIp, cp.Second)); }
            catch (IOException ex)
            {
                Log.Warn("RTSP", ex.Message);
                Send(new RtspResponse(500), cseq);
                return;
            }
            transport = $"RTP/AVP;unicast;client_port={cp.First}-{cp.Second};server_port={state.ServerRtpPort}-{state.ServerRtpPort + 1};ssrc={state.Ssrc:X8}";
            StartRtcpReceive(state);
        }
        else
        {
            Send(new RtspResponse(461), cseq);
            return;
        }
        var old = Interlocked.Exchange(ref _tracks[t], state);
        old?.Dispose();
        Log.Info("RTSP", $"SETUP {Remote} ścieżka {t}: {transport}");
        Send(new RtspResponse(200)
            .With("Transport", transport)
            .With("Session", $"{_sessionId};timeout={SessionTimeoutSeconds}"), cseq);
    }

    private void HandlePlay(RtspRequest req, int cseq)
    {
        if (req.SessionId != _sessionId)
        {
            Send(new RtspResponse(454), cseq);
            return;
        }
        if (_tracks.All(t => t == null))
        {
            Send(new RtspResponse(455).With("Allow", "SETUP, TEARDOWN"), cseq);
            return;
        }
        _queue.Reset();
        var baseUrl = BaseUrl(req.Uri);
        var info = new List<string>();
        foreach (var tr in _tracks)
        {
            if (tr == null) continue;
            info.Add(string.Create(CultureInfo.InvariantCulture,
                $"url={baseUrl}/{SdpBuilder.TrackControl(tr.Track)};seq={tr.NextSequence};rtptime={_server.CurrentRtpTime(tr.Track)}"));
        }
        // Odpowiedź musi wyjść przed pierwszym pakietem RTP, dlatego flaga dopiero po wysłaniu.
        Send(WithSession(new RtspResponse(200))
            .With("Range", "npt=0.000-")
            .With("RTP-Info", string.Join(",", info)), cseq);
        _playing = true;
        Log.Info("RTSP", $"PLAY {Remote}");
        _server.OnConnectionStateChanged(true);
    }

    private void HandlePause(RtspRequest req, int cseq)
    {
        if (req.SessionId != _sessionId)
        {
            Send(new RtspResponse(454), cseq);
            return;
        }
        _playing = false;
        _queue.Reset();
        Send(WithSession(new RtspResponse(200)), cseq);
        _server.OnConnectionStateChanged(false);
    }

    private void HandleTeardown(RtspRequest req, int cseq)
    {
        if (req.SessionId != null && req.SessionId != _sessionId)
        {
            Send(new RtspResponse(454), cseq);
            return;
        }
        MatchPath(req.Uri, out int? track);
        for (int i = 0; i < _tracks.Length; i++)
        {
            if (track != null && track != i) continue;
            Interlocked.Exchange(ref _tracks[i], null)?.Dispose();
        }
        if (_tracks.All(t => t == null))
        {
            _playing = false;
            _queue.Reset();
        }
        Send(new RtspResponse(200).With("Session", _sessionId), cseq);
        _server.OnConnectionStateChanged(false);
    }

    private RtspResponse WithSession(RtspResponse r) => r.With("Session", $"{_sessionId};timeout={SessionTimeoutSeconds}");

    /// <summary>Sprawdza ścieżkę z URI; <paramref name="track"/> = numer ścieżki z "trackID=N" albo null (agregat).</summary>
    private bool MatchPath(string uri, out int? track)
    {
        track = null;
        string path;
        if (uri.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
            path = Uri.UnescapeDataString(u.AbsolutePath);
        }
        else if (uri.StartsWith('/')) path = uri;
        else return false;
        path = path.Trim('/');
        if (path.Equals(_basePath, StringComparison.OrdinalIgnoreCase)) return true;
        if (!path.StartsWith(_basePath + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = path[(_basePath.Length + 1)..];
        if (rest.StartsWith("trackID=", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(rest.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int t))
        {
            track = t;
            return true;
        }
        return false;
    }

    /// <summary>URL agregatu (bez "/trackID=N" i końcowego ukośnika) z URI żądania.</summary>
    private static string BaseUrl(string uri)
    {
        var u = uri.TrimEnd('/');
        int idx = u.LastIndexOf("/trackID=", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? u[..idx] : u;
    }

    private void Send(RtspResponse response, int cseq)
    {
        var bytes = response.ToBytes(cseq);
        lock (_writeLock) _stream.Write(bytes, 0, bytes.Length);
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _playing = false;
        _queue.Complete();
        try { _socket.Shutdown(SocketShutdown.Both); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        try { _socket.Close(); } catch (SocketException) { }
        for (int i = 0; i < _tracks.Length; i++) Interlocked.Exchange(ref _tracks[i], null)?.Dispose();
        Log.Info("RTSP", $"Rozłączono {Remote}: {reason}");
        _server.OnConnectionClosed(this);
    }
}
