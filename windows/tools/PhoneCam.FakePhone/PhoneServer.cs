using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>
/// Udawany telefon: nasłuch TLS na porcie kontrolnym i wideo, jedna aktywna sesja naraz (ten sam PC
/// przejmuje sesję, inny dostaje <c>busy</c>), PIN parowania z blokadą po 5 błędach, zapamiętane
/// parametry strumienia, symulacje zdarzeń (termika, błąd kamery, bye).
/// </summary>
internal sealed class PhoneServer : IAsyncDisposable
{
    private readonly Options _options;
    private readonly TcpListener _controlListener;
    private readonly TcpListener _videoListener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly object _paramGate = new();
    private readonly List<ClientSession> _all = new();
    private Task? _acceptControl;
    private Task? _acceptVideo;
    private ClientSession? _current;
    private string _pin;
    private int _pinFailures;
    private long _pinLockedUntilMs;
    private StreamParams _params;
    private StreamParams? _thermalSaved;
    private int _configIdSeq;
    private int _batteryLevel = 87;
    private int _batteryTicks;

    public PhoneServer(Options options, PhoneIdentity identity, TrustedClients trust, Capabilities caps, EncoderSupport encoders, StreamParams initial)
    {
        _options = options;
        Identity = identity;
        Trust = trust;
        Caps = caps;
        Encoders = encoders;
        _params = initial;
        _pin = options.Pin ?? RandomPin();
        _controlListener = new TcpListener(options.Bind, options.ControlPort);
        _videoListener = new TcpListener(options.Bind, options.VideoPort);
    }

    public PhoneIdentity Identity { get; }
    public TrustedClients Trust { get; }
    public Capabilities Caps { get; }
    public EncoderSupport Encoders { get; }

    public string Pin { get { lock (_gate) return _pin; } }

    public ServerInfo Info => new()
    {
        Name = _options.Name, Model = "FakePhone", Manufacturer = "PhoneCam", Android = "15", Sdk = 35,
        AppVersion = "1.0.0", Id = Identity.PhoneId,
    };

    public StreamParams Params { get { lock (_paramGate) return _params; } }

    public ClientSession? Current { get { lock (_gate) return _current; } }

    /// <summary>Telefon ma aktywną sesję (dla flagi busy w discovery).</summary>
    public bool Busy => Current is { IsClosed: false };

    public int NextConfigId() => Interlocked.Increment(ref _configIdSeq);

    public void Start()
    {
        _controlListener.Start();
        _videoListener.Start();
        _acceptControl = Task.Run(() => AcceptLoopAsync(_controlListener, HandleControlAsync));
        _acceptVideo = Task.Run(() => AcceptLoopAsync(_videoListener, HandleVideoAsync));
    }

    private static string RandomPin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    // ---------------- PIN ----------------

    /// <summary>Pozostały czas blokady PIN-u albo null.</summary>
    public TimeSpan? PinLockRemaining
    {
        get
        {
            long left = Volatile.Read(ref _pinLockedUntilMs) - Environment.TickCount64;
            return left > 0 ? TimeSpan.FromMilliseconds(left) : null;
        }
    }

    /// <summary>Liczy błędny PIN. True = piąty błąd: nowy PIN i blokada 30 s.</summary>
    public bool RegisterPinFailure()
    {
        lock (_gate)
        {
            if (++_pinFailures < 5) return false;
            _pinFailures = 0;
            _pinLockedUntilMs = Environment.TickCount64 + 30_000;
            if (_options.Pin == null) _pin = RandomPin();
        }
        Out.Warn(_options.Pin == null
            ? $"5 błędnych PIN-ów – blokada 30 s, nowy PIN: {Pin}"
            : $"5 błędnych PIN-ów – blokada 30 s (PIN stały z --pin: {Pin})");
        return true;
    }

    public void ResetPinFailures()
    {
        lock (_gate) _pinFailures = 0;
    }

    // ---------------- Sesje ----------------

    /// <summary>True, gdy aktywna jest sesja innego PC (inny odcisk certyfikatu).</summary>
    public bool IsBusyFor(ClientSession s)
    {
        lock (_gate)
            return _current is { IsClosed: false } c && c != s && c.ClientFingerprintHex != s.ClientFingerprintHex;
    }

    /// <summary>Ustawia sesję jako bieżącą; poprzednią sesję tego samego PC zamyka z bye "replaced".</summary>
    public void Activate(ClientSession s)
    {
        ClientSession? old;
        lock (_gate)
        {
            old = _current;
            _current = s;
        }
        if (old != null && old != s && !old.IsClosed)
            _ = Task.Run(async () =>
            {
                try { await old.SendAsync(new ByeMessage { Reason = ByeReasons.Replaced }).ConfigureAwait(false); } catch { }
                old.Close("sesję przejęło nowe połączenie tego samego PC");
            });
    }

    public void Deactivate(ClientSession s)
    {
        lock (_gate)
        {
            if (_current == s) _current = null;
            _all.Remove(s);
        }
    }

    private static async Task AcceptLoopAsync(TcpListener listener, Func<TcpClient, Task> handler)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { return; }
            catch (SocketException) { continue; }
            catch (InvalidOperationException) { return; }
            client.NoDelay = true;
            _ = Task.Run(() => handler(client));
        }
    }

    private async Task<(SslStream ssl, byte[] clientFp)?> AuthenticateAsync(TcpClient client, string what)
    {
        var ssl = new SslStream(client.GetStream(), false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = Identity.Certificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Certyfikat PC jest samopodpisany – akceptujemy dowolny, tożsamość sprawdza parowanie/pinning.
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            }, timeout.Token).ConfigureAwait(false);
            if (ssl.RemoteCertificate == null) throw new AuthenticationException("PC nie przedstawił certyfikatu klienta");
            return (ssl, PairingCrypto.Fingerprint(ssl.RemoteCertificate.GetRawCertData()));
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
                Out.Warn($"{what}: nieudany TLS z {client.Client.RemoteEndPoint}: {ex.GetType().Name}: {ex.Message}");
            ssl.Dispose();
            client.Dispose();
            return null;
        }
    }

    private async Task HandleControlAsync(TcpClient client)
    {
        string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        var auth = await AuthenticateAsync(client, "Kanał kontrolny").ConfigureAwait(false);
        if (auth == null) return;
        var session = new ClientSession(this, client, auth.Value.ssl, auth.Value.clientFp, remote);
        lock (_gate) _all.Add(session);
        Out.Info($"Nowe połączenie TLS od {remote} (sesja #{session.Number}).");
        await session.RunAsync(_cts.Token).ConfigureAwait(false);
    }

    private async Task HandleVideoAsync(TcpClient client)
    {
        var auth = await AuthenticateAsync(client, "Kanał wideo").ConfigureAwait(false);
        if (auth == null) return;
        var (ssl, fp) = auth.Value;
        try
        {
            var hello = new byte[4 + ProtocolConstants.SessionTokenLength];
            using (var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                t.CancelAfter(TimeSpan.FromSeconds(5));
                await ssl.ReadExactlyAsync(hello, t.Token).ConfigureAwait(false);
            }
            var session = Current;
            if (session?.Token == null || session.IsClosed || !hello.AsSpan(0, 4).SequenceEqual(ProtocolConstants.VideoChannelMagic)
                || !hello.AsSpan(4).SequenceEqual(session.Token) || !fp.AsSpan().SequenceEqual(session.ClientFingerprint))
            {
                Out.Warn("Kanał wideo odrzucony: zły token sesji albo inny certyfikat niż w kanale kontrolnym.");
                ssl.Dispose();
                client.Dispose();
                return;
            }
            session.AttachVideo(client, ssl);
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Out.Warn($"Kanał wideo: {ex.GetType().Name}: {ex.Message}");
            ssl.Dispose();
            client.Dispose();
        }
    }

    // ---------------- Parametry ----------------

    /// <summary>Waliduje i zapamiętuje parametry (atomowo). Zwraca wynik, poprzednie parametry i czy potrzebna rekonfiguracja.</summary>
    public (ValidationResult result, StreamParams old, bool reconfigured) ApplyParams(StreamParams patch)
    {
        lock (_paramGate)
        {
            var old = _params;
            var res = ParamValidator.Validate(old, patch, Caps);
            if (!res.IsOk) return (res, old, false);
            _params = res.Params!;
            if (_thermalSaved != null) _thermalSaved = _thermalSaved.Merge(patch);
            bool reconf = ParamValidator.NeedsReconfigure(old, _params) || EncoderSpec.From(old) != EncoderSpec.From(_params);
            return (res, old, reconf);
        }
    }

    private StreamParams ReplaceParams(StreamParams p, out StreamParams old)
    {
        lock (_paramGate)
        {
            old = _params;
            _params = p;
            return p;
        }
    }

    public (int level, bool charging, double temp) NextBattery()
    {
        lock (_gate)
        {
            if (++_batteryTicks % 2 == 0 && _batteryLevel > 5) _batteryLevel--;
            double temp = 31.0 + (_thermalSaved != null ? 11.5 : 0) + RandomNumberGenerator.GetInt32(0, 10) / 10.0;
            return (_batteryLevel, false, Math.Round(temp, 1));
        }
    }

    // ---------------- Symulacje (klawisze) ----------------

    /// <summary>Przegrzanie (moderate: bitrate -30%, FPS max 30) albo powrót do normy, gdy już przegrzany.</summary>
    public async Task ToggleThermalAsync()
    {
        StreamParams applied, old;
        EventMessage thermal;
        lock (_paramGate)
        {
            if (_thermalSaved == null)
            {
                var cur = _params;
                var cam = Caps.FindCamera(cur.CameraId);
                var size = cam == null ? null : ParamValidator.SizeCaps(cam, cur.Width, cur.Height);
                int fps = Math.Min(cur.Fps ?? 30, 30);
                fps = ParamValidator.FpsAtMost(size, fps) ?? fps;
                int bitrate = Math.Max(ParamValidator.MinBitrate, (int)((cur.Bitrate ?? 4_000_000) * 0.7));
                _thermalSaved = cur;
                applied = cur with { Fps = fps, Bitrate = bitrate };
                thermal = new EventMessage
                {
                    Event = "thermal", Status = "moderate", BatteryTempC = 43.5, Action = "reduced",
                    Message = $"Telefon się nagrzewa – obniżono bitrate o 30% i FPS do {fps} (symulacja).",
                };
            }
            else
            {
                applied = _thermalSaved;
                _thermalSaved = null;
                thermal = new EventMessage
                {
                    Event = "thermal", Status = "none", BatteryTempC = 33.0, Action = "restored",
                    Message = "Temperatura telefonu wróciła do normy – przywrócono parametry (symulacja).",
                };
            }
            ReplaceParams(applied, out old);
        }
        bool reconf = ParamValidator.NeedsReconfigure(old, applied) || EncoderSpec.From(old) != EncoderSpec.From(applied);
        Out.Note($"Termika: {thermal.Status}, akcja {thermal.Action}. Zmiany: {ParamText.Diff(old, applied)}");
        var s = Current;
        if (s == null || !s.Authenticated)
        {
            Out.Info("(brak podłączonego PC – zdarzenia nie wysłane, parametry zapamiętane)");
            return;
        }
        await s.SendEventAsync(thermal).ConfigureAwait(false);
        await s.SendEventAsync(new EventMessage { Event = "params_changed", Params = applied, Reason = "thermal" }).ConfigureAwait(false);
        s.Streamer?.Apply(applied, reconf);
    }

    /// <summary>Błąd kamery (zajęta przez inną aplikację): przerwa 3 s, potem strumień wraca z nowym VIDEO_CONFIG.</summary>
    public async Task SimulateCameraErrorAsync()
    {
        var s = Current;
        if (s == null || !s.Authenticated)
        {
            Out.Info("Brak podłączonego PC – nie ma komu wysłać camera_error.");
            return;
        }
        Out.Note("Symulacja: kamera zajęta przez inną aplikację (camera_error), wznowienie za 3 s.");
        await s.SendEventAsync(new EventMessage
        {
            Event = "camera_error", Code = "camera_in_use", Recoverable = true,
            Message = "Kamera jest używana przez inną aplikację (symulacja). Ponawiam za 3 s.",
        }).ConfigureAwait(false);
        await s.SendEventAsync(new EventMessage { Event = "stream_state", State = "paused" }).ConfigureAwait(false);
        s.Streamer?.Pause(TimeSpan.FromSeconds(3));
        await Task.Delay(3000).ConfigureAwait(false);
        if (!s.IsClosed)
        {
            await s.SendEventAsync(new EventMessage { Event = "stream_state", State = "streaming" }).ConfigureAwait(false);
            Out.Info("Kamera znowu dostępna – strumień wznowiony.");
        }
    }

    public async Task ByeAsync(string reason)
    {
        var s = Current;
        if (s == null)
        {
            Out.Info("Brak podłączonego PC.");
            return;
        }
        await s.ByeAsync(reason).ConfigureAwait(false);
        await s.CloseTask.ConfigureAwait(false);
    }

    public void ForgetClients()
    {
        int n = Trust.Count;
        Trust.Clear();
        Out.Note($"Zapomniano zaufane komputery ({n}). Następne połączenie będzie wymagało PIN-u: {Pin}");
    }

    public void PrintStatus()
    {
        var s = Current;
        var p = Params;
        Out.Plain($"  PIN: {Pin}{(PinLockRemaining is { } l ? $" (zablokowany jeszcze {l.TotalSeconds:0} s)" : "")}");
        Out.Plain($"  PC: {(s is { Authenticated: true } ? s.Label + (s.HasVideo ? ", wideo aktywne" : ", bez wideo") : "brak połączenia")}");
        Out.Plain($"  Parametry: kamera {p.CameraId}, {p.Width}x{p.Height}@{p.Fps}, {p.Codec}, {p.Bitrate / 1000} kb/s" +
                  $"{(p.Hdr == true ? ", HDR" : "")}{(p.Night == true ? ", noc" : "")}{(_thermalSaved != null ? ", PRZEGRZANY" : "")}");
        Out.Plain($"  Zaufane komputery: {Trust.Count} ({Trust.FilePath})");
    }

    public async ValueTask DisposeAsync()
    {
        var s = Current;
        if (s != null && s.Authenticated)
        {
            try { await s.ByeAsync(ByeReasons.Shutdown).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _cts.Cancel();
        _controlListener.Stop();
        _videoListener.Stop();
        List<ClientSession> all;
        lock (_gate) all = _all.ToList();
        foreach (var c in all) c.Close(null);
        if (s != null) all.Add(s);
        try { await Task.WhenAll(all.Select(c => c.CloseTask)).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); } catch { }
        try { await Task.WhenAll(new[] { _acceptControl, _acceptVideo }.Where(t => t != null)!).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }
}

/// <summary>Odpowiadanie na discovery UDP (PROTOCOL.md 4) jak prawdziwy telefon.</summary>
internal sealed class DiscoveryResponder : IDisposable
{
    private readonly PhoneServer _server;
    private readonly Options _options;
    private readonly UdpClient _udp;
    private readonly Dictionary<IPAddress, DateTime> _lastLogged = new();
    private Task? _loop;

    public DiscoveryResponder(PhoneServer server, Options options)
    {
        _server = server;
        _options = options;
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            // Bez tego Windows zgłasza ConnectionReset na gnieździe UDP po odpowiedzi do zamkniętego portu.
            const int SIO_UDP_CONNRESET = -1744830452;
            _udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
        }
        catch { }
        _udp.Client.Bind(new IPEndPoint(options.Bind.AddressFamily == AddressFamily.InterNetwork ? options.Bind : IPAddress.Any, options.DiscoveryPort));
    }

    public void Start() => _loop = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (true)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            catch (SocketException) { return; }
            try
            {
                var q = JsonSerializer.Deserialize<DiscoverMessage>(r.Buffer, ProtocolJson.Options);
                if (q?.Type != MessageTypes.Discover) continue;
            }
            catch (JsonException) { continue; }

            var announce = new AnnounceMessage
            {
                Name = _options.Name, Model = "FakePhone", Id = _server.Identity.PhoneId,
                ControlPort = _options.ControlPort, VideoPort = _options.VideoPort, Tls = true,
                Fingerprint = _server.Identity.FingerprintHex, AppVersion = "1.0.0", Busy = _server.Busy,
            };
            try
            {
                await _udp.SendAsync(ProtocolJson.SerializeToUtf8(announce), r.RemoteEndPoint).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { continue; }
            var from = r.RemoteEndPoint.Address;
            if (!_lastLogged.TryGetValue(from, out var last) || DateTime.Now - last > TimeSpan.FromMinutes(1))
            {
                _lastLogged[from] = DateTime.Now;
                Out.Info($"Discovery: zapytanie od {from} – odpowiadam (kolejne z tego adresu wypiszę najwyżej raz na minutę).");
            }
        }
    }

    public void Dispose()
    {
        _udp.Dispose();
        try { _loop?.Wait(1000); } catch { }
    }
}

/// <summary>Opis zmian parametrów do konsoli.</summary>
internal static class ParamText
{
    private static readonly System.Reflection.PropertyInfo[] Props = typeof(StreamParams).GetProperties()
        .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 &&
                    !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false) &&
                    p.Name != "EqualityContract")
        .ToArray();

    public static string Diff(StreamParams a, StreamParams b)
    {
        var parts = new List<string>();
        foreach (var p in Props)
        {
            var va = p.GetValue(a);
            var vb = p.GetValue(b);
            if (Equals(va, vb)) continue;
            parts.Add($"{JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name)} {Format(va)} -> {Format(vb)}");
        }
        return string.Join(", ", parts);
    }

    private static string Format(object? v) => v switch
    {
        null => "-",
        double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        bool bo => bo ? "tak" : "nie",
        _ => v.ToString() ?? "-",
    };
}
