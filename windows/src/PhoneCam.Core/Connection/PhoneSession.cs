using System.Collections.Concurrent;
using System.Net.Sockets;
using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>
/// Jedna sesja z telefonem: kanał kontrolny (żądania z id/re, zdarzenia, ping co 1 s) i kanał wideo
/// (wątek czytający ramki → <see cref="IMediaPacketSink"/>). Utworzyć przez <see cref="ConnectAsync"/>,
/// podpiąć zdarzenia i wywołać <see cref="Start"/> (do tego czasu zdarzenia są buforowane).
/// Wszystkie metody publiczne rzucają tylko <see cref="PhoneCamException"/> (i pochodne).
/// Zdarzenia są wołane z wątków tła.
/// </summary>
public sealed partial class PhoneSession : IAsyncDisposable
{
    private const string Tag = "Session";

    /// <summary>Wersja aplikacji wysyłana w hello.</summary>
    public static string AppVersion { get; } =
        typeof(PhoneSession).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    private readonly ConnectionTarget _target;
    private readonly IdentityStore _identity;
    private readonly TrustStore _trust;
    private readonly IMediaPacketSink _sink;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<ControlEnvelope>> _pending = new();
    private readonly TaskCompletionSource<SessionClosedInfo> _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _eventGate = new();
    private List<Action>? _bufferedEvents = new();
    private int _nextId;
    private int _closed;
    private SessionClosedInfo? _closeOverride;

    private TcpClient? _controlClient;
    private Stream? _control;
    private TcpClient? _videoClient;
    private Stream? _video;
    private Task? _controlLoop;
    private Task? _pingLoop;
    private Thread? _videoThread;
    private byte[]? _sessionToken;
    private StreamParams _currentParams = StreamParams.Default;

    private PhoneSession(ConnectionTarget target, IdentityStore identity, TrustStore trust, IMediaPacketSink sink)
    {
        _target = target;
        _identity = identity;
        _trust = trust;
        _sink = sink;
    }

    // ---------------- Właściwości ----------------

    public ConnectionTarget Target => _target;

    /// <summary>Opis telefonu z hello_ok.</summary>
    public ServerInfo Phone { get; private set; } = new();

    /// <summary>"trusted", "paired" albo "local".</summary>
    public string Auth { get; private set; } = "";

    public bool IsEncrypted => _target.UseTls;

    /// <summary>SHA-256 certyfikatu telefonu (hex), null bez TLS.</summary>
    public string? PhoneFingerprintHex { get; private set; }

    /// <summary>Aktualne parametry telefonu (z hello_ok, params_ok i params_changed).</summary>
    public StreamParams CurrentParams => Volatile.Read(ref _currentParams);

    /// <summary>Ostatnio pobrane capabilities (null przed <see cref="GetCapabilitiesAsync"/>).</summary>
    public Capabilities? Capabilities { get; private set; }

    /// <summary>Ostatni VIDEO_CONFIG.</summary>
    public VideoStreamConfig? VideoConfig { get; private set; }

    /// <summary>Mapowanie zegara telefonu na PcClock.</summary>
    public ClockSync Clock { get; } = new();

    /// <summary>Statystyki z ostatniej sekundy.</summary>
    public SessionStats Stats { get; private set; } = new();

    /// <summary>Limit czasu odpowiedzi na żądanie (domyślnie 5 s).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Brak danych na którymkolwiek kanale przez ten czas = zerwanie (domyślnie 5 s).</summary>
    public TimeSpan DeadTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public SessionClosedInfo? ClosedInfo { get; private set; }

    /// <summary>Kończy się, gdy sesja zostanie zamknięta.</summary>
    public Task<SessionClosedInfo> Completion => _closedTcs.Task;

    // ---------------- Zdarzenia ----------------

    /// <summary>Zdarzenie od telefonu (thermal, params_changed, camera_error, stream_state, battery, screen...).</summary>
    public event EventHandler<PhoneEvent>? EventReceived;

    /// <summary>Zmieniły się <see cref="CurrentParams"/> (params_ok albo params_changed).</summary>
    public event EventHandler<StreamParams>? ParamsChanged;

    /// <summary>Nowa konfiguracja strumienia wideo (rozdzielczość, kodek...).</summary>
    public event EventHandler<VideoStreamConfig>? VideoConfigReceived;

    /// <summary>Nowe statystyki (co sekundę).</summary>
    public event EventHandler<SessionStats>? StatsUpdated;

    /// <summary>Sesja zamknięta (raz). Wołane z puli wątków.</summary>
    public event EventHandler<SessionClosedInfo>? Closed;

    // ---------------- Tworzenie ----------------

    /// <summary>
    /// Łączy się z telefonem: TCP (+TLS), hello, ewentualne parowanie PIN-em (<paramref name="pinPrompt"/>,
    /// null = anuluj), otwarcie kanału wideo. Rzuca <see cref="PhoneCamException"/>.
    /// </summary>
    public static async Task<PhoneSession> ConnectAsync(ConnectionTarget target, IdentityStore identity, TrustStore trust,
        IMediaPacketSink sink, Func<PairingPrompt, CancellationToken, Task<string?>>? pinPrompt,
        CancellationToken ct = default, TimeSpan? requestTimeout = null)
    {
        var s = new PhoneSession(target, identity, trust, sink)
        {
            RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5),
        };
        try
        {
            Log.Info(Tag, $"Łączenie: {target}");
            await s.HandshakeAsync(pinPrompt, ct).ConfigureAwait(false);
            Log.Info(Tag, $"Połączono z {s.Phone.DisplayName} ({s.Phone.Model}, Android {s.Phone.Android}), auth={s.Auth}");
            return s;
        }
        catch (Exception ex)
        {
            var mapped = ex is PhoneCamException pce ? pce
                : s.IsClosed && s.ClosedInfo is { } info && !ct.IsCancellationRequested
                    ? new PhoneCamException(ErrorKind.SessionClosed, info.Message, ex)
                    : ConnectionErrors.Map(ex, target, ct);
            // Przez USB adb przyjmuje połączenie także wtedy, gdy na telefonie nic nie słucha, i od razu je
            // zamyka – zamknięcie w trakcie powitania oznacza wtedy, że aplikacja/usługa nie działa.
            if (mapped.Kind == ErrorKind.SessionClosed && target.Transport == TransportKind.Usb
                && s.ClosedInfo?.Reason is SessionCloseReason.ConnectionLost)
                mapped = new PhoneCamException(ErrorKind.AppNotRunning, ErrorMessages.AppNotRunning, mapped);
            s.CloseInternal(new SessionClosedInfo(SessionCloseReason.Local, mapped.UserMessage), sendReset: false);
            await s.CleanupAsync().ConfigureAwait(false);
            Log.Warn(Tag, $"Połączenie nieudane ({mapped.Kind}): {mapped.UserMessage}");
            throw mapped;
        }
    }

    /// <summary>Włącza dostarczanie zdarzeń (zdarzenia z czasu przed Start są dostarczane teraz).</summary>
    public void Start()
    {
        List<Action>? buffered;
        lock (_eventGate)
        {
            buffered = _bufferedEvents;
            _bufferedEvents = null;
        }
        if (buffered == null) return;
        foreach (var a in buffered) a();
    }

    private void Dispatch(Action raise)
    {
        lock (_eventGate)
        {
            if (_bufferedEvents != null)
            {
                _bufferedEvents.Add(raise);
                return;
            }
        }
        raise();
    }

    private void Raise<T>(EventHandler<T>? handler, T arg, string name)
    {
        if (handler == null) return;
        try { handler(this, arg); }
        catch (Exception ex) { Log.Error(Tag, $"Błąd w obsłudze zdarzenia {name}", ex); }
    }

    // ---------------- API ----------------

    /// <summary>Pobiera capabilities telefonu (i zapamiętuje w <see cref="Capabilities"/>).</summary>
    public async Task<Capabilities> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var env = await RequestAsync(new GetCapabilitiesMessage(), null, ct).ConfigureAwait(false);
        ExpectType(env, MessageTypes.Capabilities);
        var caps = Wrap(() => env.As<Capabilities>());
        Capabilities = caps;
        return caps;
    }

    /// <summary>
    /// Zmienia parametry (tylko pola różne od null). <paramref name="source"/>: "user", "abr", "preset".
    /// Błąd telefonu (np. unsupported_param) → <see cref="PhoneCamProtocolException"/> z polskim komunikatem.
    /// </summary>
    public async Task<SetParamsResult> SetParamsAsync(StreamParams patch, string source = ParamSources.User, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        // Rekonfiguracja kamery i enkodera może chwilę potrwać – dajemy więcej czasu.
        var timeout = patch.RequiresReconfigure ? RequestTimeout * 2 : RequestTimeout;
        var env = await RequestAsync(new SetParamsMessage { Params = patch, Source = source }, timeout, ct).ConfigureAwait(false);
        ExpectType(env, MessageTypes.ParamsOk);
        var ok = Wrap(() => env.As<ParamsOkMessage>());
        var applied = ok.Applied != null ? CurrentParams.Merge(ok.Applied) : CurrentParams.Merge(patch);
        UpdateParams(applied);
        var warnings = (IReadOnlyList<string>?)ok.Warnings ?? Array.Empty<string>();
        foreach (var w in warnings) Log.Info(Tag, $"Telefon: {w}");
        return new SetParamsResult(applied, ok.Reconfigured, warnings);
    }

    /// <summary>Prosi o klatkę kluczową.</summary>
    public async Task RequestKeyframeAsync(CancellationToken ct = default)
    {
        var env = await RequestAsync(new RequestKeyframeMessage(), null, ct).ConfigureAwait(false);
        ExpectType(env, MessageTypes.Ok);
    }

    /// <summary>Ustawia ostrość w punkcie (x, y w zakresie 0..1, w obrazie po obrocie).</summary>
    public async Task TapFocusAsync(double x, double y, CancellationToken ct = default)
    {
        var env = await RequestAsync(new TapFocusMessage { X = Math.Clamp(x, 0, 1), Y = Math.Clamp(y, 0, 1) }, null, ct).ConfigureAwait(false);
        ExpectType(env, MessageTypes.Ok);
    }

    /// <summary>
    /// Odwołuje parowanie: telefon usuwa PC z zaufanych i kończy sesję; PC usuwa telefon ze swojej listy.
    /// </summary>
    public async Task UnpairAsync(CancellationToken ct = default)
    {
        var unpaired = new SessionClosedInfo(SessionCloseReason.Unpaired, "Parowanie z telefonem zostało odwołane.");
        // Telefon po "ok" zamyka gniazda – takie zamknięcie ma być zgłoszone jako Unpaired, nie zerwanie.
        Volatile.Write(ref _closeOverride, unpaired);
        try
        {
            var env = await RequestAsync(new UnpairMessage(), null, ct).ConfigureAwait(false);
            ExpectType(env, MessageTypes.Ok);
        }
        catch (PhoneCamException ex) when (ex.Kind == ErrorKind.SessionClosed)
        {
            // Telefon mógł zamknąć sesję zanim doszło "ok" – unpair i tak został wykonany.
        }
        finally
        {
            if (!string.IsNullOrEmpty(Phone.Id) && _target.UseTls) _trust.Remove(Phone.Id);
            CloseInternal(unpaired);
        }
    }

    /// <summary>Wysyła bye i zamyka sesję. Nie rzuca.</summary>
    public async Task ByeAsync(string reason = ByeReasons.Disconnect)
    {
        if (IsClosed) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await WriteAsync(new ByeMessage { Reason = reason }, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(Tag, $"bye nie wysłane: {ex.Message}");
        }
        CloseInternal(new SessionClosedInfo(SessionCloseReason.Local, "Rozłączono."));
    }

    /// <summary>Zamyka sesję (z bye, jeśli jeszcze otwarta) i czeka na zakończenie wątków.</summary>
    public async ValueTask DisposeAsync()
    {
        await ByeAsync().ConfigureAwait(false);
        await CleanupAsync().ConfigureAwait(false);
    }

    // ---------------- Żądania ----------------

    private int NextId() => Interlocked.Increment(ref _nextId);

    /// <summary>Wysyła żądanie z nowym id i czeka na odpowiedź z tym re. error → PhoneCamProtocolException.</summary>
    private async Task<ControlEnvelope> RequestAsync(ControlMessage msg, TimeSpan? timeout, CancellationToken ct)
    {
        ThrowIfClosed();
        int id = NextId();
        msg.Id = id;
        var tcs = new TaskCompletionSource<ControlEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            await WriteAsync(msg, linked.Token).ConfigureAwait(false);
            linked.CancelAfter(timeout ?? RequestTimeout);
            var env = await tcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if (env.IsError) throw PhoneCamProtocolException.From(Wrap(() => env.As<ErrorMessage>()));
            return env;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled);
        }
        catch (OperationCanceledException ex) when (IsClosed || _cts.IsCancellationRequested)
        {
            throw new PhoneCamException(ErrorKind.SessionClosed, ClosedInfo?.Message ?? ErrorMessages.SessionClosed, ex);
        }
        catch (OperationCanceledException ex)
        {
            Log.Warn(Tag, $"Brak odpowiedzi na '{msg.Type}' (id {id})");
            throw new PhoneCamException(ErrorKind.Timeout, ErrorMessages.RequestTimeout, ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Zapis wiadomości na kanał kontrolny (serializowany). Błąd zapisu zamyka sesję.</summary>
    private async Task WriteAsync(ControlMessage msg, CancellationToken ct)
    {
        var stream = _control ?? throw new PhoneCamException(ErrorKind.SessionClosed, ErrorMessages.SessionClosed);
        var frame = ControlFrameCodec.Encode(msg);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            CloseInternal(new SessionClosedInfo(SessionCloseReason.ConnectionLost, ErrorMessages.NetworkError));
            throw new PhoneCamException(ErrorKind.SessionClosed, ClosedInfo?.Message ?? ErrorMessages.SessionClosed, ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ThrowIfClosed()
    {
        if (IsClosed) throw new PhoneCamException(ErrorKind.SessionClosed, ClosedInfo?.Message ?? ErrorMessages.SessionClosed);
    }

    private static void ExpectType(ControlEnvelope env, string type)
    {
        if (env.Type != type)
            throw new PhoneCamException(ErrorKind.ProtocolError, $"Nieoczekiwana odpowiedź telefonu: '{env.Type}' zamiast '{type}'.");
    }

    private static T Wrap<T>(Func<T> f)
    {
        try { return f(); }
        catch (ProtocolFormatException ex) { throw new PhoneCamException(ErrorKind.ProtocolError, $"Telefon przysłał nieprawidłowe dane: {ex.Message}", ex); }
    }

    private void UpdateParams(StreamParams p)
    {
        Volatile.Write(ref _currentParams, p);
        Dispatch(() => Raise(ParamsChanged, p, nameof(ParamsChanged)));
    }

    // ---------------- Zamykanie ----------------

    /// <summary>Zamyka sesję (idempotentnie): gniazda, oczekujące żądania, OnStreamReset, zdarzenie Closed.</summary>
    private void CloseInternal(SessionClosedInfo info, bool sendReset = true)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        info = Volatile.Read(ref _closeOverride) ?? info;
        ClosedInfo = info;
        Log.Info(Tag, $"Sesja zamknięta: {info.Reason} – {info.Message}{(info.PhoneReason != null ? $" ({info.PhoneReason})" : "")}");
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        SafeClose(_video, _videoClient);
        SafeClose(_control, _controlClient);
        var ex = new PhoneCamException(ErrorKind.SessionClosed, info.Message);
        foreach (var (_, tcs) in _pending) tcs.TrySetException(ex);
        if (sendReset && _video != null)
        {
            try { _sink.OnStreamReset(); }
            catch (Exception e) { Log.Error(Tag, "Odbiorca rzucił wyjątek w OnStreamReset", e); }
        }
        // Closed zawsze z puli wątków: obsługa może wołać DisposeAsync, które czeka na wątek wideo.
        _ = Task.Run(() =>
        {
            Raise(Closed, info, nameof(Closed));
            _closedTcs.TrySetResult(info);
        });
    }

    private static void SafeClose(Stream? s, TcpClient? c)
    {
        try { s?.Dispose(); } catch { /* już zamknięte */ }
        try { c?.Dispose(); } catch { /* już zamknięte */ }
    }

    private async Task CleanupAsync()
    {
        var tasks = new[] { _controlLoop, _pingLoop }.Where(t => t != null).Cast<Task>().ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception ex) { Log.Debug(Tag, $"Sprzątanie pętli: {ex.Message}"); }
        var vt = _videoThread;
        if (vt != null && vt != Thread.CurrentThread && !vt.Join(TimeSpan.FromSeconds(3)))
            Log.Warn(Tag, "Wątek wideo nie zakończył się w 3 s");
    }
}
