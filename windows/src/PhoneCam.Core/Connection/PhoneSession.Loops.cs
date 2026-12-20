using System.Net.Sockets;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

public sealed partial class PhoneSession
{
    private long _lastControlRxUs;
    private long _lastVideoRxUs;

    // Liczniki (Interlocked) – całkowite i do statystyk sekundowych.
    private long _videoChannelBytes;
    private long _videoPackets;
    private long _keyframes;
    private long _audioPackets;
    private long _latencySumUs;
    private long _latencyCount;
    private int _outstandingPings;
    private int _currentConfigId;

    // ---------------- Kanał kontrolny ----------------

    private async Task ControlLoopAsync()
    {
        var stream = _control!;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var env = await ControlFrameCodec.ReadEnvelopeAsync(stream, _cts.Token).ConfigureAwait(false);
                if (env == null)
                {
                    CloseInternal(new SessionClosedInfo(SessionCloseReason.ConnectionLost, ErrorMessages.PhoneClosedConnection));
                    return;
                }
                Volatile.Write(ref _lastControlRxUs, env.ReceivedAtUs);
                HandleControl(env);
            }
        }
        catch (ProtocolFormatException ex)
        {
            Log.Error(Tag, "Błędna ramka kontrolna", ex);
            CloseInternal(new SessionClosedInfo(SessionCloseReason.ProtocolError, $"Telefon przysłał nieprawidłowe dane: {ex.Message}"));
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsClosed)
        {
            // Zamknięcie lokalne.
        }
        catch (Exception ex)
        {
            Log.Debug(Tag, $"Kanał kontrolny przerwany: {ex.GetType().Name}: {ex.Message}");
            CloseInternal(new SessionClosedInfo(SessionCloseReason.ConnectionLost, ErrorMessages.NetworkError));
        }
    }

    private void HandleControl(ControlEnvelope env)
    {
        if (env.Re is { } re && _pending.TryGetValue(re, out var tcs))
        {
            tcs.TrySetResult(env);
            return;
        }
        try
        {
            switch (env.Type)
            {
                case MessageTypes.Event:
                    HandleEvent(env.As<EventMessage>());
                    break;
                case MessageTypes.Bye:
                    var bye = env.As<ByeMessage>();
                    CloseInternal(new SessionClosedInfo(SessionCloseReason.PhoneBye, ByeText(bye.Reason), bye.Reason));
                    break;
                case MessageTypes.Error:
                    var err = env.As<ErrorMessage>();
                    Log.Warn(Tag, $"Błąd od telefonu bez żądania: {err.Code} {err.Message}");
                    break;
                case MessageTypes.Pong:
                    break; // spóźniony pong po timeoucie żądania
                default:
                    if (env.Id is { } id)
                    {
                        // 2.1: nieznany type z id → error unknown_type.
                        _ = SendUnknownTypeAsync(id, env.Type);
                    }
                    break;
            }
        }
        catch (ProtocolFormatException ex)
        {
            Log.Warn(Tag, $"Pominięto nieprawidłową wiadomość '{env.Type}': {ex.Message}");
        }
    }

    private async Task SendUnknownTypeAsync(int id, string type)
    {
        try
        {
            await WriteAsync(new ErrorMessage { Re = id, Code = "unknown_type", Message = $"Nieznany typ wiadomości: {type}" }, _cts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Debug(Tag, $"Odpowiedź unknown_type nie wysłana: {ex.Message}"); }
    }

    private void HandleEvent(EventMessage m)
    {
        var ev = PhoneEvent.From(m);
        switch (ev)
        {
            case ParamsChangedEvent pc:
                Log.Info(Tag, $"Telefon zmienił parametry (powód: {pc.Reason})");
                UpdateParams(CurrentParams.Merge(pc.Params));
                break;
            case ThermalEvent te:
                Log.Warn(Tag, $"Termika: {te.Status}, akcja {te.Action}, bateria {te.BatteryTempC} °C");
                break;
            case CameraErrorEvent ce:
                Log.Warn(Tag, $"Błąd kamery: {ce.RawCode} {ce.Message} (recoverable={ce.Recoverable})");
                break;
            case UnknownPhoneEvent u:
                Log.Debug(Tag, $"Nieznane zdarzenie: {u.RawName}");
                return;
        }
        Dispatch(() => Raise(EventReceived, ev, nameof(EventReceived)));
    }

    private static string ByeText(string? reason) => reason switch
    {
        ByeReasons.UserStop => "Przesyłanie obrazu zostało zatrzymane na telefonie.",
        ByeReasons.Replaced => "Połączenie przejął inny klient.",
        ByeReasons.Shutdown => "Aplikacja na telefonie została zamknięta.",
        ByeReasons.Unpaired => "Telefon usunął ten komputer z zaufanych urządzeń.",
        _ => "Telefon zakończył połączenie.",
    };

    // ---------------- Ping, watchdog, statystyki ----------------

    private async Task PingLoopAsync()
    {
        long lastBytes = 0, lastPackets = 0;
        long lastTick = PcClock.NowUs;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                long now = PcClock.NowUs;
                if (CheckDead(now)) return;

                _ = PingOnceAsync();

                // Statystyki sekundowe.
                long bytes = Interlocked.Read(ref _videoChannelBytes);
                long packets = Interlocked.Read(ref _videoPackets);
                double dt = Math.Max(1, now - lastTick) / 1_000_000.0;
                long latSum = Interlocked.Exchange(ref _latencySumUs, 0);
                long latCount = Interlocked.Exchange(ref _latencyCount, 0);
                int queue = 0;
                try { queue = _videoClient?.Client?.Available ?? 0; } catch (ObjectDisposedException) { }
                var stats = new SessionStats
                {
                    VideoBytesTotal = bytes,
                    VideoPacketsTotal = packets,
                    KeyframesTotal = Interlocked.Read(ref _keyframes),
                    AudioPacketsTotal = Interlocked.Read(ref _audioPackets),
                    VideoBytesPerSecond = (long)((bytes - lastBytes) / dt),
                    VideoPacketsPerSecond = (packets - lastPackets) / dt,
                    LastRttMs = Clock.LastRttUs >= 0 ? Clock.LastRttUs / 1000.0 : -1,
                    MinRttMs = Clock.MinRttUs is var m and >= 0 ? m / 1000.0 : -1,
                    FrameLatencyMs = latCount > 0 ? latSum / (double)latCount / 1000.0 : -1,
                    ReceiveQueueBytes = queue,
                    MissedPongs = Math.Max(0, Volatile.Read(ref _outstandingPings) - 1),
                };
                lastBytes = bytes;
                lastPackets = packets;
                lastTick = now;
                Stats = stats;
                Dispatch(() => Raise(StatsUpdated, stats, nameof(StatsUpdated)));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd pętli ping", ex);
        }
    }

    /// <summary>Sprawdza martwe kanały. True = sesja zamknięta.</summary>
    private bool CheckDead(long now)
    {
        long limit = (long)DeadTimeout.TotalMicroseconds;
        if (now - Volatile.Read(ref _lastControlRxUs) > limit)
        {
            CloseInternal(new SessionClosedInfo(SessionCloseReason.Timeout,
                $"Brak odpowiedzi od telefonu przez {DeadTimeout.TotalSeconds:0} s – połączenie zerwane."));
            return true;
        }
        if (_video != null && now - Volatile.Read(ref _lastVideoRxUs) > limit)
        {
            CloseInternal(new SessionClosedInfo(SessionCloseReason.Timeout,
                $"Brak danych wideo przez {DeadTimeout.TotalSeconds:0} s – połączenie zerwane."));
            return true;
        }
        return false;
    }

    private async Task PingOnceAsync()
    {
        Interlocked.Increment(ref _outstandingPings);
        try
        {
            long sent = PcClock.NowUs;
            var env = await RequestAsync(new PingMessage { TPc = sent }, RequestTimeout, _cts.Token).ConfigureAwait(false);
            if (env.Type != MessageTypes.Pong) return;
            var pong = env.As<PongMessage>();
            Clock.AddSample(sent, env.ReceivedAtUs, pong.TPhone);
        }
        catch (PhoneCamException ex) when (ex.Kind is ErrorKind.SessionClosed or ErrorKind.Cancelled)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(Tag, $"ping: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _outstandingPings);
        }
    }

    // ---------------- Kanał wideo ----------------

    private void VideoLoop()
    {
        var reader = new VideoFrameReader(_video!);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = reader.Read();
                long now = PcClock.NowUs;
                if (frame == null)
                {
                    CloseAfterGrace(new SessionClosedInfo(SessionCloseReason.ConnectionLost, "Telefon zamknął kanał wideo."));
                    return;
                }
                var f = frame.Value;
                Volatile.Write(ref _lastVideoRxUs, now);
                Interlocked.Add(ref _videoChannelBytes, ProtocolConstants.VideoHeaderSize + f.Payload.Length);
                HandleVideoFrame(f, now);
            }
        }
        catch (ProtocolFormatException ex)
        {
            Log.Error(Tag, "Błędna ramka wideo", ex);
            CloseInternal(new SessionClosedInfo(SessionCloseReason.ProtocolError, $"Telefon przysłał nieprawidłowe dane wideo: {ex.Message}"));
        }
        catch (Exception ex) when (IsClosed || ex is ObjectDisposedException)
        {
            // Zamknięcie lokalne.
        }
        catch (Exception ex)
        {
            Log.Debug(Tag, $"Kanał wideo przerwany: {ex.GetType().Name}: {ex.Message}");
            CloseAfterGrace(new SessionClosedInfo(SessionCloseReason.ConnectionLost, ErrorMessages.NetworkError));
        }
    }

    /// <summary>
    /// Koniec kanału wideo zwykle oznacza, że telefon zamyka sesję – dajemy kanałowi kontrolnemu chwilę
    /// na dostarczenie bye (z właściwym powodem), zanim zgłosimy zwykłe zerwanie.
    /// </summary>
    private void CloseAfterGrace(SessionClosedInfo info)
    {
        if (IsClosed) return;
        _cts.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(300));
        CloseInternal(info);
    }

    private void HandleVideoFrame(VideoChannelFrame f, long now)
    {
        switch (f.Type)
        {
            case VideoFrameType.VideoConfig:
                var cfg = VideoFrameReader.ParseVideoConfig(f.Payload);
                _currentConfigId = cfg.ConfigId;
                VideoConfig = cfg;
                Log.Info(Tag, $"VIDEO_CONFIG #{cfg.ConfigId}: {cfg.Codec} {cfg.Width}x{cfg.Height} {cfg.Fps} FPS {cfg.Bitrate / 1000} kb/s{(cfg.Hdr ? " HDR" : "")}");
                SinkCall(s => s.OnVideoConfig(cfg));
                Dispatch(() => Raise(VideoConfigReceived, cfg, nameof(VideoConfigReceived)));
                break;
            case VideoFrameType.VideoKey:
            case VideoFrameType.VideoFrame:
                bool key = f.Type == VideoFrameType.VideoKey;
                Interlocked.Increment(ref _videoPackets);
                if (key) Interlocked.Increment(ref _keyframes);
                if (Clock.IsSynced)
                {
                    long lat = now - Clock.PhoneToPcUs(f.TimestampUs);
                    if (lat is >= 0 and < 10_000_000)
                    {
                        Interlocked.Add(ref _latencySumUs, lat);
                        Interlocked.Increment(ref _latencyCount);
                    }
                }
                var packet = new VideoPacket(f.TimestampUs, key, f.Payload, now, _currentConfigId);
                try { _sink.OnVideoPacket(packet); }
                catch (Exception ex) { Log.Error(Tag, "Odbiorca rzucił wyjątek w OnVideoPacket", ex); }
                break;
            case VideoFrameType.AudioConfig:
                var acfg = VideoFrameReader.ParseAudioConfig(f.Payload);
                Log.Info(Tag, $"AUDIO_CONFIG: {acfg.Codec} {acfg.SampleRate} Hz, {acfg.Channels} kan.");
                SinkCall(s => s.OnAudioConfig(acfg));
                break;
            case VideoFrameType.AudioFrame:
                Interlocked.Increment(ref _audioPackets);
                var ap = new AudioPacket(f.TimestampUs, f.Payload, now);
                try { _sink.OnAudioPacket(ap); }
                catch (Exception ex) { Log.Error(Tag, "Odbiorca rzucił wyjątek w OnAudioPacket", ex); }
                break;
            case VideoFrameType.EndOfStream:
                Log.Info(Tag, "END_OF_STREAM – strumień zatrzymany przez telefon");
                SinkCall(s => s.OnStreamReset());
                break;
            case VideoFrameType.Heartbeat:
                break;
        }
    }

    private void SinkCall(Action<IMediaPacketSink> a)
    {
        try { a(_sink); }
        catch (Exception ex) { Log.Error(Tag, "Odbiorca mediów rzucił wyjątek", ex); }
    }
}
