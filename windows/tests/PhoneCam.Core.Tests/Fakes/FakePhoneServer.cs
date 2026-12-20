using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Tests.Fakes;

/// <summary>
/// Symulator telefonu wg PROTOCOL.md: kanał kontrolny (hello, parowanie PIN-em, capabilities, set_params,
/// ping, unpair, bye), kanał wideo ("PCV1"+token, VIDEO_CONFIG, klatki, HEARTBEAT co 1 s).
/// Obsługuje jedną sesję naraz; nowe połączenie zastępuje starą. Do testów integracyjnych i ręcznych prób UI.
/// </summary>
public sealed class FakePhoneServer : IAsyncDisposable
{
    private readonly TcpListener _controlListener;
    private readonly TcpListener _videoListener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<ControlEnvelope> _received = new();
    private readonly ConcurrentDictionary<string, byte> _trustedClients = new();
    private readonly Task _acceptControl;
    private readonly Task _acceptVideo;
    private readonly object _gate = new();
    private Session? _current;
    private int _pinFailures;

    public FakePhoneServer(bool useTls, X509Certificate2? certificate = null, string phoneId = "fake-phone-1")
    {
        UseTls = useTls;
        PhoneId = phoneId;
        Certificate = certificate ?? CreateCertificate(phoneId);
        CertificateFingerprint = PairingCrypto.Fingerprint(Certificate.RawData);
        _controlListener = new TcpListener(IPAddress.Loopback, 0);
        _videoListener = new TcpListener(IPAddress.Loopback, 0);
        _controlListener.Start();
        _videoListener.Start();
        _acceptControl = Task.Run(AcceptControlLoopAsync);
        _acceptVideo = Task.Run(AcceptVideoLoopAsync);
    }

    public static X509Certificate2 CreateCertificate(string phoneId)
    {
        using var generated = IdentityStore.CreateSelfSigned($"PhoneCam {phoneId}");
        return IdentityStore.MakeTlsUsable(generated);
    }

    public bool UseTls { get; }
    public string PhoneId { get; }
    public string PhoneName { get; set; } = "Fake Pixel";
    public X509Certificate2 Certificate { get; }
    public byte[] CertificateFingerprint { get; }
    public string Pin { get; set; } = "123456";
    public int ControlPort => ((IPEndPoint)_controlListener.LocalEndpoint).Port;
    public int VideoPort => ((IPEndPoint)_videoListener.LocalEndpoint).Port;

    /// <summary>Gdy true, server_proof jest celowo błędny (symulacja MITM).</summary>
    public bool CorruptServerProof { get; set; }
    /// <summary>Gdy false, telefon "zamarza": nie odpowiada na ping i nie wysyła heartbeat.</summary>
    public bool Responsive { get; set; } = true;
    /// <summary>Ile klatek wysłać po otwarciu kanału wideo.</summary>
    public int FramesPerSession { get; set; } = 10;
    /// <summary>Przesunięcie zegara telefonu względem PcClock (µs).</summary>
    public long PhoneClockOffsetUs { get; set; } = 5_000_000_000;

    public StreamParams Params { get; private set; } = StreamParams.Default;
    public int HelloCount;
    public int PairingRequiredCount;
    public int VideoSessions;
    public string? LastAuth { get; private set; }
    public string? LastClientFingerprintHex { get; private set; }

    public IReadOnlyCollection<ControlEnvelope> Received => _received.ToArray();
    public bool IsClientTrusted(string fpHex) => _trustedClients.ContainsKey(fpHex);
    public void TrustClient(string fpHex) => _trustedClients[fpHex] = 1;
    public void ForgetClients() => _trustedClients.Clear();
    /// <summary>Przywraca parametry domyślne (symulacja restartu usługi na telefonie).</summary>
    public void ResetParams() => Params = StreamParams.Default;

    public long PhoneNowUs => PcClock.NowUs + PhoneClockOffsetUs;

    public static Capabilities SampleCapabilities => new()
    {
        Cameras =
        {
            new CameraCaps
            {
                Id = "0", LogicalId = "0", Facing = "back", Lens = "wide", Label = "Tył – szeroki",
                Sizes = { new SizeCaps { W = 1920, H = 1080, Fps = { 15, 24, 30, 60 } }, new SizeCaps { W = 1280, H = 720, Fps = { 15, 24, 30, 60 } } },
                FpsRanges = { new[] { 15, 30 }, new[] { 60, 60 } },
                Zoom = new ZoomRange { Min = 1, Max = 8 },
                AfModes = { "auto", "continuous" },
                AwbModes = { "auto", "daylight" },
                Ois = true, Flash = true,
            },
            new CameraCaps { Id = "1", LogicalId = "1", Facing = "front", Lens = "wide", Label = "Przód" },
        },
        Codecs = { new CodecCaps { Name = "h264", MaxW = 3840, MaxH = 2160, Hw = true } },
        Audio = new AudioCaps { Available = true, Codecs = { "aac" } },
    };

    /// <summary>Zrywa bieżące połączenia (symulacja utraty sieci / odłączenia kabla).</summary>
    public void DropConnections()
    {
        Session? s;
        lock (_gate)
        {
            s = _current;
            _current = null;
        }
        s?.Abort();
    }

    /// <summary>Wysyła zdarzenie do bieżącej sesji.</summary>
    public Task SendEventAsync(EventMessage ev) => _current?.SendAsync(ev) ?? Task.CompletedTask;

    /// <summary>Wysyła bye i zamyka sesję.</summary>
    public async Task SendByeAsync(string reason)
    {
        var s = _current;
        if (s == null) return;
        await s.SendAsync(new ByeMessage { Reason = reason });
        s.Abort();
    }

    public async Task<ControlEnvelope> WaitForMessageAsync(string type, int afterCount = 0, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < until)
        {
            var match = _received.Where(e => e.Type == type).Skip(afterCount).FirstOrDefault();
            if (match != null) return match;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Nie przyszła wiadomość '{type}'");
    }

    public int CountReceived(string type) => _received.Count(e => e.Type == type);

    // ---------------- Kanał kontrolny ----------------

    private async Task AcceptControlLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _controlListener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleControlAsync(client));
        }
    }

    private async Task HandleControlAsync(TcpClient client)
    {
        var session = new Session(this, client);
        try
        {
            Stream stream = client.GetStream();
            if (UseTls)
            {
                var ssl = new SslStream(stream, false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                }, _cts.Token);
                if (ssl.RemoteCertificate == null) throw new AuthenticationException("Brak certyfikatu klienta");
                session.ClientFingerprint = PairingCrypto.Fingerprint(ssl.RemoteCertificate.GetRawCertData());
                LastClientFingerprintHex = PairingCrypto.ToHex(session.ClientFingerprint);
                stream = ssl;
            }
            session.Control = stream;
            await session.RunControlAsync();
        }
        catch (Exception) when (_cts.IsCancellationRequested || session.Aborted) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[FakePhone] kanał kontrolny: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            session.Abort();
        }
    }

    // ---------------- Kanał wideo ----------------

    private async Task AcceptVideoLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _videoListener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleVideoAsync(client));
        }
    }

    private async Task HandleVideoAsync(TcpClient client)
    {
        try
        {
            Stream stream = client.GetStream();
            byte[]? clientFp = null;
            if (UseTls)
            {
                var ssl = new SslStream(stream, false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                }, _cts.Token);
                clientFp = ssl.RemoteCertificate == null ? null : PairingCrypto.Fingerprint(ssl.RemoteCertificate.GetRawCertData());
                stream = ssl;
            }
            var hello = new byte[20];
            using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await stream.ReadExactlyAsync(hello, t.Token);
            var session = _current;
            if (session?.Token == null || !hello.AsSpan(0, 4).SequenceEqual("PCV1"u8) || !hello.AsSpan(4).SequenceEqual(session.Token)
                || (UseTls && (clientFp == null || !clientFp.AsSpan().SequenceEqual(session.ClientFingerprint))))
            {
                client.Dispose();
                return;
            }
            Interlocked.Increment(ref VideoSessions);
            session.Video = stream;
            session.VideoClient = client;
            await session.RunVideoAsync();
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[FakePhone] kanał wideo: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        DropConnections();
        _controlListener.Stop();
        _videoListener.Stop();
        try { await Task.WhenAll(_acceptControl, _acceptVideo); } catch { }
        Certificate.Dispose();
    }

    // ---------------- Sesja ----------------

    private sealed class Session
    {
        private readonly FakePhoneServer _server;
        private readonly TcpClient _client;
        private readonly SemaphoreSlim _write = new(1, 1);
        private byte[]? _nonce;
        private bool _authenticated;

        public Session(FakePhoneServer server, TcpClient client)
        {
            _server = server;
            _client = client;
        }

        public Stream? Control { get; set; }
        public Stream? Video { get; set; }
        public TcpClient? VideoClient { get; set; }
        public byte[] ClientFingerprint { get; set; } = Array.Empty<byte>();
        public byte[]? Token { get; private set; }
        public bool Aborted { get; private set; }

        public void Abort()
        {
            Aborted = true;
            try { _client.Dispose(); } catch { }
            try { VideoClient?.Dispose(); } catch { }
        }

        public async Task SendAsync(ControlMessage m)
        {
            await _write.WaitAsync();
            try { await ControlFrameCodec.WriteAsync(Control!, m); }
            finally { _write.Release(); }
        }

        private async Task SendRawAsync(byte[] json)
        {
            await _write.WaitAsync();
            try { await ControlFrameCodec.WriteAsync(Control!, json); }
            finally { _write.Release(); }
        }

        private ServerInfo Info => new()
        {
            Name = _server.PhoneName, Model = "Pixel Fake", Manufacturer = "Test", Android = "15", Sdk = 35,
            AppVersion = "1.0.0", Id = _server.PhoneId,
        };

        public async Task RunControlAsync()
        {
            while (true)
            {
                var env = await ControlFrameCodec.ReadEnvelopeAsync(Control!);
                if (env == null) return;
                _server._received.Enqueue(env);
                if (!await HandleAsync(env)) return;
            }
        }

        private async Task<bool> HandleAsync(ControlEnvelope env)
        {
            switch (env.Type)
            {
                case MessageTypes.Hello:
                    Interlocked.Increment(ref _server.HelloCount);
                    if (!_server.UseTls)
                        await AcceptAsync(env.Id, AuthModes.Local, null);
                    else if (_server.IsClientTrusted(PairingCrypto.ToHex(ClientFingerprint)))
                        await AcceptAsync(env.Id, AuthModes.Trusted, null);
                    else
                    {
                        Interlocked.Increment(ref _server.PairingRequiredCount);
                        _nonce = RandomNumberGenerator.GetBytes(32);
                        await SendAsync(new PairingRequiredMessage { Re = env.Id, Nonce = Convert.ToBase64String(_nonce), Server = Info });
                    }
                    return true;
                case MessageTypes.Pair:
                    return await HandlePairAsync(env);
                case MessageTypes.Ping:
                    if (!_server.Responsive) return true;
                    var ping = env.As<PingMessage>();
                    await SendAsync(new PongMessage { Re = env.Id, TPc = ping.TPc, TPhone = _server.PhoneNowUs });
                    return true;
                case MessageTypes.Bye:
                    Abort();
                    return false;
            }
            if (!_authenticated)
            {
                await SendAsync(new ErrorMessage { Re = env.Id, Code = "not_authenticated", Message = "Najpierw hello" });
                return true;
            }
            switch (env.Type)
            {
                case MessageTypes.GetCapabilities:
                    await SendRawAsync(ProtocolJson.BuildMessage(MessageTypes.Capabilities, SampleCapabilities, re: env.Id));
                    return true;
                case MessageTypes.SetParams:
                    var sp = env.As<SetParamsMessage>();
                    if (sp.Params.Fps == 120)
                    {
                        await SendAsync(new ErrorMessage { Re = env.Id, Code = "unsupported_param", Message = "Ta kamera nie obsługuje 120 FPS", Param = "fps" });
                        return true;
                    }
                    _server.Params = _server.Params.Merge(sp.Params);
                    await SendAsync(new ParamsOkMessage
                    {
                        Re = env.Id, Applied = _server.Params, Reconfigured = sp.Params.RequiresReconfigure,
                        Warnings = sp.Params.Night == true ? new List<string> { "Tryb nocny: 15 FPS" } : null,
                    });
                    return true;
                case MessageTypes.RequestKeyframe:
                case MessageTypes.TapFocus:
                    await SendAsync(new OkMessage { Re = env.Id });
                    return true;
                case MessageTypes.Unpair:
                    _server._trustedClients.TryRemove(PairingCrypto.ToHex(ClientFingerprint), out _);
                    await SendAsync(new OkMessage { Re = env.Id });
                    Abort();
                    return false;
                default:
                    if (env.Id != null)
                        await SendAsync(new ErrorMessage { Re = env.Id, Code = "unknown_type", Message = "?" });
                    return true;
            }
        }

        private async Task<bool> HandlePairAsync(ControlEnvelope env)
        {
            if (_nonce == null)
            {
                await SendAsync(new ErrorMessage { Re = env.Id, Code = "bad_request" });
                return true;
            }
            var proof = Convert.FromBase64String(env.As<PairMessage>().Proof);
            var expected = PairingCrypto.ComputeProof(_server.Pin, _nonce, _server.CertificateFingerprint, ClientFingerprint);
            if (!PairingCrypto.FixedTimeEquals(proof, expected))
            {
                if (Interlocked.Increment(ref _server._pinFailures) >= 5)
                {
                    _server._pinFailures = 0;
                    await SendAsync(new ErrorMessage { Re = env.Id, Code = "pin_locked", Message = "Za dużo prób" });
                    Abort();
                    return false;
                }
                await SendAsync(new ErrorMessage { Re = env.Id, Code = "pin_invalid", Message = "Zły PIN" });
                return true;
            }
            _server._pinFailures = 0;
            _server.TrustClient(PairingCrypto.ToHex(ClientFingerprint));
            var sp = PairingCrypto.ComputeServerProof(_server.Pin, _nonce, _server.CertificateFingerprint, ClientFingerprint);
            if (_server.CorruptServerProof) sp[0] ^= 0xFF;
            await AcceptAsync(env.Id, AuthModes.Paired, Convert.ToBase64String(sp));
            return true;
        }

        private async Task AcceptAsync(int? re, string auth, string? serverProof)
        {
            Token = RandomNumberGenerator.GetBytes(16);
            _authenticated = true;
            _server.LastAuth = auth;
            FakePhoneServer.Session? old;
            lock (_server._gate)
            {
                old = _server._current;
                _server._current = this;
            }
            if (old != null && old != this)
            {
                try { await old.SendAsync(new ByeMessage { Reason = ByeReasons.Replaced }); } catch { }
                old.Abort();
            }
            await SendAsync(new HelloOkMessage
            {
                Re = re, Server = Info, Auth = auth, SessionToken = Convert.ToBase64String(Token),
                Params = _server.Params, ServerProof = serverProof,
            });
        }

        public async Task RunVideoAsync()
        {
            var cfg = new VideoStreamConfig(1, VideoCodec.H264, 1280, 720, 30, 4_000_000, false, "sdr", "bt709", "limited", 0, false,
                new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0x1F, 0, 0, 0, 1, 0x68, 0xCE, 0x3C, 0x80 });
            await VideoFrameWriter.WriteAsync(Video!, VideoFrameType.VideoConfig, _server.PhoneNowUs, VideoFrameWriter.BuildVideoConfigPayload(cfg));
            for (int i = 0; i < _server.FramesPerSession; i++)
            {
                bool key = i == 0;
                var au = key ? new byte[] { 0, 0, 0, 1, 0x65, 0x88, (byte)i } : new byte[] { 0, 0, 0, 1, 0x41, 0x9A, (byte)i };
                await VideoFrameWriter.WriteAsync(Video!, key ? VideoFrameType.VideoKey : VideoFrameType.VideoFrame, _server.PhoneNowUs - 20_000, au);
            }
            // Nieznany typ ramki – klient ma go pominąć.
            await VideoFrameWriter.WriteAsync(Video!, (VideoFrameType)0x55, _server.PhoneNowUs, new byte[] { 1, 2, 3 });
            while (!Aborted)
            {
                await Task.Delay(500);
                if (_server.Responsive)
                    await VideoFrameWriter.WriteAsync(Video!, VideoFrameType.Heartbeat, _server.PhoneNowUs, ReadOnlyMemory<byte>.Empty);
            }
        }
    }
}
