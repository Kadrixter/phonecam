using System.Net.Sockets;
using System.Security.Cryptography;
using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>
/// Jedno połączenie PC (kanał kontrolny + po otwarciu kanał wideo). Obsługa wiadomości wg PROTOCOL.md 2:
/// hello / parowanie PIN-em / capabilities / set_params / request_keyframe / tap_focus / ping / unpair / bye.
/// Na podstawie FakePhoneServer z PhoneCam.Core.Tests.
/// </summary>
internal sealed class ClientSession
{
    private static int _seq;

    private readonly PhoneServer _server;
    private readonly TcpClient _client;
    private readonly Stream _control;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private byte[]? _nonce;
    private TcpClient? _videoClient;
    private VideoStreamer? _streamer;
    private int _closed;
    private Task _closeTask = Task.CompletedTask;

    public ClientSession(PhoneServer server, TcpClient client, Stream control, byte[] clientFingerprint, string remote)
    {
        _server = server;
        _client = client;
        _control = control;
        ClientFingerprint = clientFingerprint;
        ClientFingerprintHex = PairingCrypto.ToHex(clientFingerprint);
        Remote = remote;
        Number = Interlocked.Increment(ref _seq);
    }

    public int Number { get; }
    public string Remote { get; }
    public byte[] ClientFingerprint { get; }
    public string ClientFingerprintHex { get; }
    public ClientInfo Client { get; private set; } = new();
    public byte[]? Token { get; private set; }
    public bool Authenticated { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public bool HasVideo { get { lock (_gate) return _streamer != null; } }
    /// <summary>Sprzątanie po zamknięciu (zatrzymanie wątku wideo, zamknięcie gniazd).</summary>
    public Task CloseTask => Volatile.Read(ref _closeTask);
    public string Label => string.IsNullOrEmpty(Client.Name) ? Remote : $"{Client.Name} ({Remote})";

    // ---------------- Wysyłanie ----------------

    public async Task SendAsync(ControlMessage m)
    {
        await SendRawAsync(ProtocolJson.SerializeToUtf8(m)).ConfigureAwait(false);
    }

    public async Task SendRawAsync(byte[] json)
    {
        if (IsClosed) return;
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ControlFrameCodec.WriteAsync(_control, json, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            Close($"nie da się wysłać wiadomości ({ex.GetType().Name})");
        }
        finally
        {
            _write.Release();
        }
    }

    public Task SendEventAsync(EventMessage ev) => Authenticated ? SendAsync(ev) : Task.CompletedTask;

    // ---------------- Kanał kontrolny ----------------

    public async Task RunAsync(CancellationToken serverCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCt, _cts.Token);
        try
        {
            while (!IsClosed)
            {
                ControlEnvelope? env;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                {
                    // 2.12: telefon zamyka sesję po 10 s bez żadnej wiadomości kontrolnej.
                    idle.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        env = await ControlFrameCodec.ReadEnvelopeAsync(_control, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                    {
                        Close("brak wiadomości od PC przez 10 s");
                        return;
                    }
                }
                if (env == null)
                {
                    Close("PC zamknął połączenie");
                    return;
                }
                if (!await HandleAsync(env).ConfigureAwait(false)) return;
            }
        }
        catch (ProtocolFormatException ex)
        {
            Close($"błąd protokołu: {ex.Message}");
        }
        catch (Exception) when (IsClosed || linked.IsCancellationRequested)
        {
            // Zamknięcie lokalne.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            Close("połączenie zerwane");
        }
        catch (Exception ex)
        {
            Out.Error($"Sesja #{Number}: nieoczekiwany błąd {ex.GetType().Name}: {ex.Message}");
            Close("błąd wewnętrzny");
        }
        finally
        {
            Close(null);
        }
    }

    private async Task<bool> HandleAsync(ControlEnvelope env)
    {
        switch (env.Type)
        {
            case MessageTypes.Hello:
                return await HandleHelloAsync(env).ConfigureAwait(false);
            case MessageTypes.Pair:
                return await HandlePairAsync(env).ConfigureAwait(false);
            case MessageTypes.Ping:
                var ping = env.As<PingMessage>();
                await SendAsync(new PongMessage { Re = env.Id, TPc = ping.TPc, TPhone = PhoneClock.NowUs }).ConfigureAwait(false);
                return true;
            case MessageTypes.Bye:
                var bye = env.As<ByeMessage>();
                Close($"PC wysłał bye ({bye.Reason ?? "bez powodu"})");
                return false;
        }
        if (!Authenticated)
        {
            if (env.Id != null)
                await SendAsync(new ErrorMessage { Re = env.Id, Code = "not_authenticated", Message = "Najpierw hello i parowanie." }).ConfigureAwait(false);
            return true;
        }
        switch (env.Type)
        {
            case MessageTypes.GetCapabilities:
                await SendRawAsync(ProtocolJson.BuildMessage(MessageTypes.Capabilities, _server.Caps, re: env.Id)).ConfigureAwait(false);
                return true;
            case MessageTypes.SetParams:
                await HandleSetParamsAsync(env).ConfigureAwait(false);
                return true;
            case MessageTypes.RequestKeyframe:
                Streamer?.RequestKeyframe();
                await SendAsync(new OkMessage { Re = env.Id }).ConfigureAwait(false);
                return true;
            case MessageTypes.TapFocus:
                var tf = env.As<TapFocusMessage>();
                if (double.IsNaN(tf.X) || double.IsNaN(tf.Y) || tf.X < 0 || tf.X > 1 || tf.Y < 0 || tf.Y > 1)
                {
                    await SendAsync(new ErrorMessage { Re = env.Id, Code = "bad_request", Message = "Współrzędne muszą być w zakresie 0..1", Param = "x" }).ConfigureAwait(false);
                    return true;
                }
                Out.Info($"tap_focus: x={tf.X:0.000} y={tf.Y:0.000}");
                Streamer?.ShowFocus(tf.X, tf.Y);
                await SendAsync(new OkMessage { Re = env.Id }).ConfigureAwait(false);
                return true;
            case MessageTypes.Unpair:
                _server.Trust.Remove(ClientFingerprintHex);
                Out.Warn($"PC {Label} odwołał parowanie (unpair) – usunięty z zaufanych.");
                await SendAsync(new OkMessage { Re = env.Id }).ConfigureAwait(false);
                Close("unpair");
                return false;
            default:
                if (env.Id != null)
                    await SendAsync(new ErrorMessage { Re = env.Id, Code = "unknown_type", Message = $"Nieznany typ wiadomości: {env.Type}" }).ConfigureAwait(false);
                return true;
        }
    }

    private async Task<bool> HandleHelloAsync(ControlEnvelope env)
    {
        var hello = env.As<HelloMessage>();
        Client = hello.Client ?? new ClientInfo();
        if (hello.MaxV < ProtocolConstants.Version || hello.MinV > ProtocolConstants.Version)
        {
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "version_unsupported", Message = $"Telefon obsługuje tylko wersję protokołu {ProtocolConstants.Version}" }).ConfigureAwait(false);
            Close("niezgodna wersja protokołu");
            return false;
        }
        if (_server.IsBusyFor(this))
        {
            Out.Warn($"PC {Label} odrzucony: telefon jest zajęty przez inny komputer.");
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "busy", Message = "Telefon jest już połączony z innym komputerem." }).ConfigureAwait(false);
            Close("busy");
            return false;
        }
        if (_server.Trust.Get(ClientFingerprintHex) != null)
        {
            _server.Trust.MarkConnected(ClientFingerprintHex, Client);
            await AcceptAsync(env.Id, AuthModes.Trusted, null).ConfigureAwait(false);
            return true;
        }
        _nonce = RandomNumberGenerator.GetBytes(ProtocolConstants.PairingNonceLength);
        Out.Note($"PC {Label} chce się sparować. PIN: {_server.Pin}");
        await SendAsync(new PairingRequiredMessage { Re = env.Id, Nonce = Convert.ToBase64String(_nonce), Server = _server.Info }).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandlePairAsync(ControlEnvelope env)
    {
        if (_nonce == null || Authenticated)
        {
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "bad_request", Message = "Parowanie nie było wymagane." }).ConfigureAwait(false);
            return true;
        }
        if (_server.PinLockRemaining is { } lockLeft)
        {
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "pin_locked", Message = $"Za dużo błędnych prób. Spróbuj za {lockLeft.TotalSeconds:0} s." }).ConfigureAwait(false);
            Close("PIN zablokowany");
            return false;
        }
        byte[] proof;
        try { proof = Convert.FromBase64String(env.As<PairMessage>().Proof); }
        catch (FormatException) { proof = Array.Empty<byte>(); }
        var pin = _server.Pin;
        var expected = PairingCrypto.ComputeProof(pin, _nonce, _server.Identity.Fingerprint, ClientFingerprint);
        if (proof.Length != expected.Length || !PairingCrypto.FixedTimeEquals(proof, expected))
        {
            if (_server.RegisterPinFailure())
            {
                await SendAsync(new ErrorMessage { Re = env.Id, Code = "pin_locked", Message = "Za dużo błędnych prób. Telefon wylosował nowy PIN – spróbuj za 30 s." }).ConfigureAwait(false);
                Close("5 błędnych PIN-ów");
                return false;
            }
            Out.Warn($"PC {Label}: zły PIN.");
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "pin_invalid", Message = "Nieprawidłowy PIN." }).ConfigureAwait(false);
            return true;
        }
        _server.ResetPinFailures();
        _server.Trust.Add(ClientFingerprintHex, Client);
        Out.Good($"Sparowano z PC {Label}, odcisk {PairingCrypto.ToDisplay(ClientFingerprint)[..23]}...");
        var serverProof = PairingCrypto.ComputeServerProof(pin, _nonce, _server.Identity.Fingerprint, ClientFingerprint);
        await AcceptAsync(env.Id, AuthModes.Paired, Convert.ToBase64String(serverProof)).ConfigureAwait(false);
        return true;
    }

    private async Task AcceptAsync(int? re, string auth, string? serverProof)
    {
        Token = RandomNumberGenerator.GetBytes(ProtocolConstants.SessionTokenLength);
        Authenticated = true;
        _server.Activate(this);
        await SendAsync(new HelloOkMessage
        {
            Re = re, Server = _server.Info, Auth = auth, SessionToken = Convert.ToBase64String(Token),
            Params = _server.Params, ServerProof = serverProof,
        }).ConfigureAwait(false);
        Out.Good($"Połączono z PC {Label} (auth: {auth}).");
        _ = Task.Run(BatteryLoopAsync);
    }

    private async Task HandleSetParamsAsync(ControlEnvelope env)
    {
        var sp = env.As<SetParamsMessage>();
        var (result, old, reconfigured) = _server.ApplyParams(sp.Params ?? StreamParams.Empty);
        if (!result.IsOk)
        {
            Out.Warn($"set_params odrzucone ({result.ErrorParam}): {result.ErrorMessage}");
            await SendAsync(new ErrorMessage { Re = env.Id, Code = "unsupported_param", Message = result.ErrorMessage, Param = result.ErrorParam }).ConfigureAwait(false);
            return;
        }
        var applied = result.Params!;
        await SendAsync(new ParamsOkMessage
        {
            Re = env.Id, Applied = applied, Reconfigured = reconfigured,
            Warnings = result.Warnings.Count > 0 ? result.Warnings : null,
        }).ConfigureAwait(false);
        var diff = ParamText.Diff(old, applied);
        Out.Info($"set_params ({sp.Source}): {(diff.Length > 0 ? diff : "bez zmian")}{(reconfigured ? " [rekonfiguracja]" : "")}");
        foreach (var w in result.Warnings) Out.Warn($"  ostrzeżenie: {w}");
        Streamer?.Apply(applied, reconfigured);
    }

    private async Task BatteryLoopAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false);
            while (!IsClosed)
            {
                var (level, charging, temp) = _server.NextBattery();
                await SendEventAsync(new EventMessage { Event = "battery", Level = level, Charging = charging, TempC = temp }).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------------- Kanał wideo ----------------

    public VideoStreamer? Streamer { get { lock (_gate) return _streamer; } }

    /// <summary>Podłącza kanał wideo (po poprawnym "PCV1"+token) i uruchamia strumień.</summary>
    public void AttachVideo(TcpClient client, Stream stream)
    {
        VideoStreamer? old;
        VideoStreamer streamer;
        lock (_gate)
        {
            if (IsClosed)
            {
                client.Dispose();
                return;
            }
            old = _streamer;
            var oldClient = _videoClient;
            _videoClient = client;
            streamer = new VideoStreamer(stream, _server.Params, _server.Encoders, _server.NextConfigId,
                why => Close(why), msg => _ = SendEventAsync(new EventMessage
                {
                    Event = "camera_error", Code = "encoder_error", Message = msg, Recoverable = true,
                }));
            _streamer = streamer;
            if (old != null) Task.Run(() => { old.Stop(false); oldClient?.Dispose(); });
        }
        Out.Info($"Kanał wideo otwarty ({Remote}).");
        streamer.Start();
        _ = SendEventAsync(new EventMessage { Event = "stream_state", State = "streaming" });
    }

    // ---------------- Zamykanie ----------------

    /// <summary>Wysyła bye i zamyka sesję (z END_OF_STREAM na kanale wideo).</summary>
    public async Task ByeAsync(string reason)
    {
        if (IsClosed) return;
        await SendAsync(new ByeMessage { Reason = reason }).ConfigureAwait(false);
        Close($"wysłano bye ({reason})", endOfStream: true);
    }

    /// <summary>Zamyka sesję; <paramref name="why"/> null = bez komunikatu (sprzątanie).</summary>
    public void Close(string? why, bool endOfStream = false)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (why != null)
        {
            if (Authenticated) Out.Warn($"Rozłączono PC {Label}: {why}.");
            else Out.Info($"Połączenie {Remote} zamknięte: {why}.");
        }
        _cts.Cancel();
        VideoStreamer? s;
        TcpClient? vc;
        lock (_gate)
        {
            s = _streamer;
            vc = _videoClient;
            _streamer = null;
            _videoClient = null;
        }
        _server.Deactivate(this);
        // Zatrzymanie wątku wideo może chwilę potrwać – nie blokujemy wątku wywołującego.
        Volatile.Write(ref _closeTask, Task.Run(() =>
        {
            try { s?.Stop(endOfStream); } catch { }
            try { vc?.Dispose(); } catch { }
            try { _control.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }));
    }
}
