using PhoneCam.Core.Security;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

public enum ConnectionState { Disconnected, Connecting, PairingRequired, Connected, Reconnecting, Failed }

/// <summary>Stan połączenia z tekstem po polsku do paska statusu.</summary>
public sealed record ConnectionStatus(ConnectionState State, string Text, PhoneCamException? Error = null);

/// <summary>
/// Połączenie z telefonem na wysokim poziomie, dla UI: USB (adb forward) albo LAN, parowanie,
/// auto-reconnect (1, 2, 4... max 10 s), przywracanie parametrów użytkownika po ponownym połączeniu.
/// Odbiorców mediów rejestruje się raz (<see cref="AddSink"/>) – dostają dane z każdej kolejnej sesji.
/// Metody Connect*/Disconnect nigdy nie rzucają (wynik i błąd w <see cref="Status"/>); pozostałe rzucają
/// tylko <see cref="PhoneCamException"/>. Zdarzenia są wołane z wątków tła – UI musi przejść na Dispatcher.
/// </summary>
public sealed partial class ConnectionManager : IAsyncDisposable
{
    private const string Tag = "Connection";
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(10);

    private readonly bool _ownsServices;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _stateGate = new();
    private int _generation;
    private ConnectPlan? _plan;
    private PhoneSession? _session;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _reconnectCts;
    private (string serial, int control, int video)? _forwards;
    private StreamParams _userPatch = StreamParams.Empty;
    private ConnectionStatus _status = new(ConnectionState.Disconnected, "Nie połączono");
    private bool _disposed;

    /// <summary>Tworzy menedżera z domyślnymi usługami (pliki w %APPDATA%\PhoneCam, adb obok aplikacji).</summary>
    public ConnectionManager() : this(new IdentityStore(), new TrustStore(), new AdbClient(), null)
    {
        _ownsServices = true;
    }

    public ConnectionManager(IdentityStore identity, TrustStore trust, AdbClient adb, LanDiscovery? discovery)
    {
        Identity = identity;
        Trust = trust;
        Adb = adb;
        Discovery = discovery ?? new LanDiscovery(trust);
    }

    public IdentityStore Identity { get; }
    public TrustStore Trust { get; }
    public AdbClient Adb { get; }
    public LanDiscovery Discovery { get; }

    /// <summary>Rozgałęźnik mediów (dekoder, RTSP, SRT, wirtualna kamera...).</summary>
    public MediaSinkHub Media { get; } = new();

    public void AddSink(IMediaPacketSink sink) => Media.Add(sink);
    public bool RemoveSink(IMediaPacketSink sink) => Media.Remove(sink);

    /// <summary>Callback UI pytający o PIN (null z callbacku = anuluj). Bez callbacku parowanie kończy się błędem.</summary>
    public Func<PairingPrompt, CancellationToken, Task<string?>>? PinPrompt { get; set; }

    /// <summary>"Szyfruj też przez USB": forward na 47100/47101 z TLS i parowaniem.</summary>
    public bool EncryptUsb { get; set; }

    public bool AutoReconnect { get; set; } = true;

    public ConnectionStatus Status { get { lock (_stateGate) return _status; } }
    public ConnectionState State => Status.State;
    public string StatusText => Status.Text;

    /// <summary>Bieżąca sesja (null, gdy nie połączono).</summary>
    public PhoneSession? Session { get { lock (_stateGate) return _session; } }

    public bool IsConnected => Session is { IsClosed: false };

    /// <summary>Telefon bieżącej sesji.</summary>
    public ServerInfo? Phone => Session?.Phone;

    public ConnectionTarget? Target => Session?.Target;

    public Capabilities? Capabilities { get; private set; }

    /// <summary>Aktualne parametry telefonu (ostatnio znane, także w trakcie ponownego łączenia).</summary>
    public StreamParams? CurrentParams { get; private set; }

    public SessionStats? Stats => Session?.Stats;

    /// <summary>Parametry ustawione przez użytkownika w tej sesji – wysyłane ponownie po reconnect.</summary>
    public StreamParams UserParams { get { lock (_stateGate) return _userPatch; } }

    public event EventHandler<ConnectionStatus>? StateChanged;
    public event EventHandler<PhoneEvent>? EventReceived;
    public event EventHandler<StreamParams>? ParamsChanged;
    public event EventHandler<Capabilities>? CapabilitiesChanged;
    public event EventHandler<VideoStreamConfig>? VideoConfigChanged;
    public event EventHandler<SessionStats>? StatsUpdated;
    /// <summary>Nowa sesja gotowa (po połączeniu i po każdym reconnect).</summary>
    public event EventHandler<PhoneSession>? SessionStarted;
    /// <summary>Sesja zakończona (zerwanie albo rozłączenie).</summary>
    public event EventHandler<SessionClosedInfo>? SessionEnded;

    // ---------------- Łączenie ----------------

    /// <summary>Łączy przez USB (adb forward). Zwraca true przy sukcesie; błąd w <see cref="Status"/>.</summary>
    public Task<bool> ConnectUsbAsync(string serial, CancellationToken ct = default) =>
        ConnectCoreAsync(new ConnectPlan(TransportKind.Usb, serial, "127.0.0.1", 0, 0, EncryptUsb, null, serial), ct);

    /// <summary>Łączy przez LAN (zawsze TLS). <paramref name="expectedPhoneId"/> – jeśli znany (z discovery).</summary>
    public Task<bool> ConnectLanAsync(string host, int controlPort = ProtocolConstants.ControlTlsPort,
        int videoPort = ProtocolConstants.VideoTlsPort, string? expectedPhoneId = null, CancellationToken ct = default) =>
        ConnectCoreAsync(new ConnectPlan(TransportKind.Lan, null, host.Trim(), controlPort, videoPort, true, expectedPhoneId, host.Trim()), ct);

    /// <summary>Łączy z telefonem znalezionym przez discovery.</summary>
    public Task<bool> ConnectAsync(DiscoveredPhone phone, CancellationToken ct = default) =>
        ConnectCoreAsync(new ConnectPlan(TransportKind.Lan, null, phone.Address.ToString(), phone.ControlPort, phone.VideoPort,
            true, phone.Id, phone.DisplayName), ct);

    private async Task<bool> ConnectCoreAsync(ConnectPlan plan, CancellationToken ct)
    {
        int generation;
        CancellationTokenSource cts;
        lock (_stateGate)
        {
            if (_disposed) return false;
            generation = ++_generation;
            CancelAndClear(ref _connectCts);
            CancelAndClear(ref _reconnectCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _connectCts = cts;
        }
        await _opLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _generation)) return false;
            await StopSessionAsync().ConfigureAwait(false);
            lock (_stateGate)
            {
                _plan = plan;
                _userPatch = StreamParams.Empty;
            }
            SetStatus(ConnectionState.Connecting, plan.Transport == TransportKind.Usb
                ? "Łączenie z telefonem przez USB..."
                : $"Łączenie z {plan.Label}...");

            PhoneSession session;
            try
            {
                session = await EstablishWithRetryAsync(plan, cts.Token).ConfigureAwait(false);
            }
            catch (PhoneCamException ex)
            {
                await RemoveForwardsAsync().ConfigureAwait(false);
                if (generation != Volatile.Read(ref _generation)) return false;
                if (ex.Kind == ErrorKind.Cancelled)
                    SetStatus(ConnectionState.Disconnected, "Rozłączono");
                else
                    SetStatus(ConnectionState.Failed, ex.UserMessage, ex);
                lock (_stateGate) _plan = null;
                return false;
            }
            return await AttachAsync(session, plan, generation, isReconnect: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Ostatnia linia obrony – UI nie może dostać nieobsłużonego wyjątku.
            Log.Error(Tag, "Nieoczekiwany błąd łączenia", ex);
            SetStatus(ConnectionState.Failed, $"Nieoczekiwany błąd: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_connectCts, cts)) _connectCts = null;
            }
            cts.Dispose();
            _opLock.Release();
        }
    }

    /// <summary>Rozłącza (bye do telefonu), zatrzymuje auto-reconnect. Nie rzuca.</summary>
    public async Task DisconnectAsync()
    {
        lock (_stateGate)
        {
            _generation++;
            CancelAndClear(ref _connectCts);
            CancelAndClear(ref _reconnectCts);
        }
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateGate) _plan = null;
            await StopSessionAsync().ConfigureAwait(false);
            await RemoveForwardsAsync().ConfigureAwait(false);
            SetStatus(ConnectionState.Disconnected, "Rozłączono");
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd przy rozłączaniu", ex);
            SetStatus(ConnectionState.Disconnected, "Rozłączono");
        }
        finally
        {
            _opLock.Release();
        }
    }

    // ---------------- Polecenia ----------------

    /// <summary>
    /// Zmienia parametry na telefonie. Zmiany z source "user"/"preset" są zapamiętywane i wysyłane ponownie
    /// po reconnect. W trakcie ponownego łączenia zmiana jest tylko zapamiętywana (ostrzeżenie w wyniku).
    /// Rzuca <see cref="PhoneCamException"/> (np. <see cref="PhoneCamProtocolException"/> przy unsupported_param).
    /// </summary>
    public async Task<SetParamsResult> SetParamsAsync(StreamParams patch, string source = ParamSources.User, CancellationToken ct = default)
    {
        var s = Session;
        if (s == null || s.IsClosed)
        {
            if (State == ConnectionState.Reconnecting && source != ParamSources.Abr)
            {
                lock (_stateGate) _userPatch = _userPatch.Merge(patch);
                var pending = (CurrentParams ?? StreamParams.Default).Merge(patch);
                return new SetParamsResult(pending, false, new[] { "Zmiana zostanie wysłana do telefonu po ponownym połączeniu." });
            }
            throw NotConnected();
        }
        var result = await s.SetParamsAsync(patch, source, ct).ConfigureAwait(false);
        if (source != ParamSources.Abr)
            lock (_stateGate) _userPatch = _userPatch.Merge(patch);
        return result;
    }

    public Task RequestKeyframeAsync(CancellationToken ct = default) => (Session ?? throw NotConnected()).RequestKeyframeAsync(ct);

    /// <summary>Tap-to-focus; x, y w zakresie 0..1 względem wyświetlanego obrazu.</summary>
    public Task TapFocusAsync(double x, double y, CancellationToken ct = default) => (Session ?? throw NotConnected()).TapFocusAsync(x, y, ct);

    /// <summary>Pobiera capabilities ponownie.</summary>
    public async Task<Capabilities> RefreshCapabilitiesAsync(CancellationToken ct = default)
    {
        var caps = await (Session ?? throw NotConnected()).GetCapabilitiesAsync(ct).ConfigureAwait(false);
        Capabilities = caps;
        Raise(CapabilitiesChanged, caps, nameof(CapabilitiesChanged));
        return caps;
    }

    /// <summary>Odwołuje parowanie z bieżącym telefonem (obie strony zapominają) i rozłącza.</summary>
    public async Task UnpairAsync(CancellationToken ct = default)
    {
        var s = Session ?? throw NotConnected();
        lock (_stateGate)
        {
            _generation++;
            _plan = null;
        }
        await s.UnpairAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Usuwa telefon z listy zaufanych. Gdy to telefon bieżącej sesji szyfrowanej – wysyła też unpair i rozłącza.
    /// </summary>
    public async Task RemoveTrustedPhoneAsync(string phoneId, CancellationToken ct = default)
    {
        var s = Session;
        if (s != null && !s.IsClosed && s.IsEncrypted && s.Phone.Id == phoneId)
        {
            try { await UnpairAsync(ct).ConfigureAwait(false); }
            catch (PhoneCamException ex) { Log.Warn(Tag, $"unpair nieudany: {ex.Message}"); }
        }
        Trust.Remove(phoneId);
    }

    private static PhoneCamException NotConnected() =>
        new(ErrorKind.SessionClosed, "Brak połączenia z telefonem.");

    public async ValueTask DisposeAsync()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await DisconnectAsync().ConfigureAwait(false);
        if (_ownsServices)
        {
            Discovery.Dispose();
            Adb.Dispose();
            Identity.Dispose();
        }
    }
}
