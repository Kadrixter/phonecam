using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

public sealed partial class ConnectionManager
{
    /// <summary>Jak połączyć się (ponownie) z telefonem.</summary>
    private sealed record ConnectPlan(TransportKind Transport, string? Serial, string Host, int ControlPort, int VideoPort,
        bool UseTls, string? PhoneId, string Label);

    /// <summary>Jak <see cref="EstablishAsync"/>, ale po TrustRevoked od razu próbuje jeszcze raz (już z PIN-em).</summary>
    private async Task<PhoneSession> EstablishWithRetryAsync(ConnectPlan plan, CancellationToken ct)
    {
        try
        {
            return await EstablishAsync(plan, ct).ConfigureAwait(false);
        }
        catch (PhoneCamException ex) when (ex.Kind == ErrorKind.TrustRevoked)
        {
            Log.Info(Tag, "Stare parowanie odwołane – łączę ponownie, żeby sparować PIN-em");
            await Task.Delay(500, ct).ConfigureAwait(false);
            return await EstablishAsync(plan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled);
        }
    }

    /// <summary>Jedna próba: (USB: forward) + PhoneSession.ConnectAsync.</summary>
    private async Task<PhoneSession> EstablishAsync(ConnectPlan plan, CancellationToken ct)
    {
        ConnectionTarget target;
        if (plan.Transport == TransportKind.Usb)
        {
            var serial = plan.Serial!;
            await Adb.GetReadyDeviceAsync(serial, ct).ConfigureAwait(false);
            await RemoveForwardsAsync().ConfigureAwait(false);
            int remoteControl = plan.UseTls ? ProtocolConstants.ControlTlsPort : ProtocolConstants.ControlLocalPort;
            int remoteVideo = plan.UseTls ? ProtocolConstants.VideoTlsPort : ProtocolConstants.VideoLocalPort;
            int lc = await Adb.ForwardAsync(serial, remoteControl, 0, ct).ConfigureAwait(false);
            lock (_stateGate) _forwards = (serial, lc, 0);
            int lv = await Adb.ForwardAsync(serial, remoteVideo, 0, ct).ConfigureAwait(false);
            lock (_stateGate) _forwards = (serial, lc, lv);
            Log.Info(Tag, $"adb forward {serial}: tcp:{lc}->tcp:{remoteControl}, tcp:{lv}->tcp:{remoteVideo}");
            target = new ConnectionTarget
            {
                Transport = TransportKind.Usb,
                Host = "127.0.0.1",
                ControlPort = lc,
                VideoPort = lv,
                UseTls = plan.UseTls,
                UsbSerial = serial,
            };
        }
        else
        {
            target = new ConnectionTarget
            {
                Transport = TransportKind.Lan,
                Host = plan.Host,
                ControlPort = plan.ControlPort,
                VideoPort = plan.VideoPort,
                UseTls = true,
                ExpectedPhoneId = plan.PhoneId,
            };
        }
        var prompt = PinPrompt == null ? null : (Func<PairingPrompt, CancellationToken, Task<string?>>)WrappedPinPromptAsync;
        return await PhoneSession.ConnectAsync(target, Identity, Trust, Media, prompt, ct).ConfigureAwait(false);
    }

    private async Task<string?> WrappedPinPromptAsync(PairingPrompt p, CancellationToken ct)
    {
        var previous = Status;
        SetStatus(ConnectionState.PairingRequired, $"Wpisz PIN widoczny na ekranie telefonu „{p.PhoneName}”.");
        try
        {
            var cb = PinPrompt;
            return cb == null ? null : await cb(p, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd okna PIN-u", ex);
            return null;
        }
        finally
        {
            SetStatus(previous.State == ConnectionState.PairingRequired ? ConnectionState.Connecting : previous.State, "Parowanie...");
        }
    }

    /// <summary>Podpina nową sesję. False, gdy w międzyczasie zmieniło się zamierzenie (np. rozłączenie).</summary>
    private async Task<bool> AttachAsync(PhoneSession s, ConnectPlan plan, int generation, bool isReconnect)
    {
        bool stale;
        lock (_stateGate)
        {
            stale = generation != _generation || _disposed;
            if (!stale)
            {
                _session = s;
                // Zapamiętujemy id telefonu – po zmianie IP znajdziemy go przez discovery.
                _plan = plan with { PhoneId = s.Phone.Id, Label = s.Phone.DisplayName };
                CurrentParams = s.CurrentParams;
            }
        }
        if (stale)
        {
            await s.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        s.EventReceived += OnSessionEvent;
        s.ParamsChanged += OnSessionParams;
        s.VideoConfigReceived += OnSessionVideoConfig;
        s.StatsUpdated += OnSessionStats;
        s.Closed += OnSessionClosed;
        s.Start();
        if (s.IsClosed && s.ClosedInfo is { } early)
        {
            OnSessionClosed(s, early);
            return false;
        }

        try
        {
            var caps = await s.GetCapabilitiesAsync().ConfigureAwait(false);
            Capabilities = caps;
            Raise(CapabilitiesChanged, caps, nameof(CapabilitiesChanged));
        }
        catch (PhoneCamException ex)
        {
            Log.Warn(Tag, $"Nie udało się pobrać capabilities: {ex.UserMessage}");
        }

        var patch = UserParams;
        if (isReconnect && !patch.IsEmpty && !s.IsClosed)
        {
            // Telefon mógł wrócić z innymi parametrami (restart usługi) – przywracamy ustawienia użytkownika.
            var diff = s.CurrentParams.DiffTo(s.CurrentParams.Merge(patch));
            if (!diff.IsEmpty)
            {
                try
                {
                    await s.SetParamsAsync(diff, ParamSources.User).ConfigureAwait(false);
                    Log.Info(Tag, "Przywrócono parametry użytkownika po ponownym połączeniu");
                }
                catch (PhoneCamException ex)
                {
                    Log.Warn(Tag, $"Nie udało się przywrócić parametrów: {ex.UserMessage}");
                }
            }
        }

        if (s.IsClosed) return false;
        Raise(ParamsChanged, s.CurrentParams, nameof(ParamsChanged));
        string how = s.Target.Transport == TransportKind.Usb
            ? (s.IsEncrypted ? "USB, szyfrowane" : "USB")
            : "Wi-Fi, szyfrowane";
        SetStatus(ConnectionState.Connected, $"Połączono z {s.Phone.DisplayName} ({how})");
        Raise(SessionStarted, s, nameof(SessionStarted));
        return true;
    }

    private void OnSessionClosed(object? sender, SessionClosedInfo info)
    {
        var s = (PhoneSession)sender!;
        ConnectPlan? plan;
        int generation;
        bool reconnect;
        lock (_stateGate)
        {
            if (!ReferenceEquals(s, _session)) return;
            _session = null;
            plan = _plan;
            generation = _generation;
            reconnect = AutoReconnect && !_disposed && plan != null && info.ShouldReconnect;
        }
        s.EventReceived -= OnSessionEvent;
        s.ParamsChanged -= OnSessionParams;
        s.VideoConfigReceived -= OnSessionVideoConfig;
        s.StatsUpdated -= OnSessionStats;
        s.Closed -= OnSessionClosed;
        _ = s.DisposeAsync().AsTask();

        Raise(SessionEnded, info, nameof(SessionEnded));
        if (reconnect)
        {
            Log.Info(Tag, $"Połączenie zerwane ({info.Reason}) – automatyczne ponowne łączenie");
            var cts = new CancellationTokenSource();
            lock (_stateGate)
            {
                if (generation != _generation) { cts.Dispose(); return; }
                CancelAndClear(ref _reconnectCts);
                _reconnectCts = cts;
            }
            SetStatus(ConnectionState.Reconnecting, $"{info.Message} Ponowne łączenie...");
            _ = Task.Run(() => ReconnectLoopAsync(plan!, generation, cts.Token));
        }
        else
        {
            _ = RemoveForwardsAsync();
            var state = info.Reason is SessionCloseReason.ProtocolError ? ConnectionState.Failed : ConnectionState.Disconnected;
            SetStatus(state, info.Message);
        }
    }

    private async Task ReconnectLoopAsync(ConnectPlan plan, int generation, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        int lanFailures = 0;
        for (int attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (plan.Transport == TransportKind.Usb)
                {
                    var devices = await Adb.GetDevicesAsync(ct).ConfigureAwait(false);
                    if (!devices.Any(d => d.Serial == plan.Serial && d.IsReady))
                    {
                        var d = devices.FirstOrDefault(x => x.Serial == plan.Serial);
                        SetStatus(ConnectionState.Reconnecting, d != null
                            ? d.StatusMessage
                            : "Czekam na ponowne podłączenie telefonu kablem USB...");
                        await Adb.WaitForDeviceAsync(plan.Serial!, ct).ConfigureAwait(false);
                    }
                }
                SetStatus(ConnectionState.Reconnecting, $"Ponowne łączenie z {plan.Label} (próba {attempt})...");
                var session = await EstablishWithRetryAsync(plan, ct).ConfigureAwait(false);
                if (await AttachAsync(session, plan, generation, isReconnect: true).ConfigureAwait(false))
                {
                    Log.Info(Tag, $"Ponownie połączono po {attempt} próbach");
                }
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (PhoneCamException ex) when (ex.Kind == ErrorKind.Cancelled) { return; }
            catch (PhoneCamException ex) when (!IsRetryable(ex))
            {
                Log.Warn(Tag, $"Ponowne łączenie przerwane: {ex.Kind} {ex.UserMessage}");
                if (generation == Volatile.Read(ref _generation))
                {
                    await RemoveForwardsAsync().ConfigureAwait(false);
                    SetStatus(ConnectionState.Failed, ex.UserMessage, ex);
                }
                return;
            }
            catch (Exception ex)
            {
                var msg = ex is PhoneCamException p ? p.UserMessage : ex.Message;
                Log.Info(Tag, $"Próba {attempt} nieudana: {msg}");
                if (generation != Volatile.Read(ref _generation)) return;
                SetStatus(ConnectionState.Reconnecting, $"{msg} Ponawiam za {Math.Min(delay.TotalSeconds * 2, MaxReconnectDelay.TotalSeconds):0} s...",
                    ex as PhoneCamException);

                if (plan.Transport == TransportKind.Lan && plan.PhoneId != null && ++lanFailures >= 2)
                {
                    // Telefon mógł zmienić adres IP – szukamy go po id.
                    DiscoveredPhone? found;
                    try { found = await Discovery.FindByIdAsync(plan.PhoneId, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    if (found != null && (found.Address.ToString() != plan.Host || found.ControlPort != plan.ControlPort || found.VideoPort != plan.VideoPort))
                    {
                        Log.Info(Tag, $"Telefon {plan.PhoneId} znaleziony pod nowym adresem {found.Address}");
                        plan = plan with { Host = found.Address.ToString(), ControlPort = found.ControlPort, VideoPort = found.VideoPort };
                        lock (_stateGate)
                        {
                            if (generation == _generation) _plan = plan;
                        }
                        lanFailures = 0;
                        delay = TimeSpan.Zero;
                        continue;
                    }
                }
            }
            delay = delay == TimeSpan.Zero ? TimeSpan.FromSeconds(1)
                : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
        }
    }

    private static bool IsRetryable(PhoneCamException ex) =>
        ex.IsTransient || ex.Kind is ErrorKind.DeviceUnauthorized or ErrorKind.WrongPhone or ErrorKind.TrustRevoked
            or ErrorKind.AdbFailed or ErrorKind.Unknown;

    /// <summary>Zamyka bieżącą sesję (bye) bez auto-reconnect.</summary>
    private async Task StopSessionAsync()
    {
        PhoneSession? s;
        lock (_stateGate)
        {
            s = _session;
            _session = null;
        }
        if (s == null) return;
        s.EventReceived -= OnSessionEvent;
        s.ParamsChanged -= OnSessionParams;
        s.VideoConfigReceived -= OnSessionVideoConfig;
        s.StatsUpdated -= OnSessionStats;
        s.Closed -= OnSessionClosed;
        await s.DisposeAsync().ConfigureAwait(false);
        Raise(SessionEnded, s.ClosedInfo ?? new SessionClosedInfo(SessionCloseReason.Local, "Rozłączono."), nameof(SessionEnded));
    }

    private async Task RemoveForwardsAsync()
    {
        (string serial, int control, int video)? f;
        lock (_stateGate)
        {
            f = _forwards;
            _forwards = null;
        }
        if (f is not { } fw) return;
        if (fw.control > 0) await Adb.RemoveForwardAsync(fw.serial, fw.control).ConfigureAwait(false);
        if (fw.video > 0) await Adb.RemoveForwardAsync(fw.serial, fw.video).ConfigureAwait(false);
    }

    // ---------------- Przekazywanie zdarzeń sesji ----------------

    private bool IsCurrent(object? sender) => ReferenceEquals(sender, Session);

    private void OnSessionEvent(object? sender, PhoneEvent e)
    {
        if (IsCurrent(sender)) Raise(EventReceived, e, nameof(EventReceived));
    }

    private void OnSessionParams(object? sender, StreamParams p)
    {
        if (!IsCurrent(sender)) return;
        CurrentParams = p;
        Raise(ParamsChanged, p, nameof(ParamsChanged));
    }

    private void OnSessionVideoConfig(object? sender, VideoStreamConfig c)
    {
        if (IsCurrent(sender)) Raise(VideoConfigChanged, c, nameof(VideoConfigChanged));
    }

    private void OnSessionStats(object? sender, SessionStats st)
    {
        if (IsCurrent(sender)) Raise(StatsUpdated, st, nameof(StatsUpdated));
    }

    // ---------------- Pomocnicze ----------------

    private void SetStatus(ConnectionState state, string text, PhoneCamException? error = null)
    {
        var st = new ConnectionStatus(state, text, error);
        lock (_stateGate)
        {
            if (_status == st) return;
            _status = st;
        }
        Log.Info(Tag, $"Stan: {state} – {text}");
        Raise(StateChanged, st, nameof(StateChanged));
    }

    private void Raise<T>(EventHandler<T>? handler, T arg, string name)
    {
        if (handler == null) return;
        try { handler(this, arg); }
        catch (Exception ex) { Log.Error(Tag, $"Błąd w obsłudze zdarzenia {name}", ex); }
    }

    private static void CancelAndClear(ref CancellationTokenSource? cts)
    {
        var c = cts;
        cts = null;
        if (c == null) return;
        try { c.Cancel(); } catch (ObjectDisposedException) { }
    }
}
