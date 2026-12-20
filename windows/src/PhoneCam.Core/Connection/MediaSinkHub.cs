using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>
/// Rozgałęźnik pakietów mediów do wielu odbiorców. Lista jest kopiowana przy zmianie (copy-on-write),
/// więc Add/Remove są bezpieczne z dowolnego wątku, a rozsyłanie nie bierze blokad.
/// Wyjątek jednego odbiorcy jest logowany i nie przerywa strumienia ani pozostałych odbiorców.
/// Zapamiętuje ostatni VIDEO_CONFIG/AUDIO_CONFIG i podaje je odbiorcy dodanemu w trakcie strumienia.
/// </summary>
public sealed class MediaSinkHub : IMediaPacketSink
{
    private const string Tag = "MediaHub";
    private readonly object _gate = new();
    private IMediaPacketSink[] _sinks = Array.Empty<IMediaPacketSink>();
    private readonly Dictionary<IMediaPacketSink, long> _lastErrorLogUs = new(ReferenceEqualityComparer.Instance);
    private VideoStreamConfig? _videoConfig;
    private AudioStreamConfig? _audioConfig;

    public IReadOnlyList<IMediaPacketSink> Sinks => Volatile.Read(ref _sinks);

    /// <summary>Ostatnia konfiguracja wideo w bieżącym strumieniu (null po resecie).</summary>
    public VideoStreamConfig? CurrentVideoConfig => Volatile.Read(ref _videoConfig);

    public AudioStreamConfig? CurrentAudioConfig => Volatile.Read(ref _audioConfig);

    /// <summary>
    /// Dodaje odbiorcę. Jeśli strumień trwa, odbiorca od razu dostaje bieżące konfiguracje
    /// (dane zaczną mu płynąć od następnego pakietu – dekoder powinien poczekać na klatkę kluczową).
    /// </summary>
    public void Add(IMediaPacketSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        VideoStreamConfig? v;
        AudioStreamConfig? a;
        lock (_gate)
        {
            if (Array.IndexOf(_sinks, sink) >= 0) return;
            var copy = new IMediaPacketSink[_sinks.Length + 1];
            _sinks.CopyTo(copy, 0);
            copy[^1] = sink;
            Volatile.Write(ref _sinks, copy);
            v = _videoConfig;
            a = _audioConfig;
        }
        if (v != null) Safe(sink, s => s.OnVideoConfig(v));
        if (a != null) Safe(sink, s => s.OnAudioConfig(a));
    }

    public bool Remove(IMediaPacketSink sink)
    {
        lock (_gate)
        {
            int i = Array.IndexOf(_sinks, sink);
            if (i < 0) return false;
            var copy = _sinks.Where((_, idx) => idx != i).ToArray();
            Volatile.Write(ref _sinks, copy);
            _lastErrorLogUs.Remove(sink);
            return true;
        }
    }

    public void OnVideoConfig(VideoStreamConfig config)
    {
        Volatile.Write(ref _videoConfig, config);
        foreach (var s in Volatile.Read(ref _sinks)) Safe(s, x => x.OnVideoConfig(config));
    }

    public void OnVideoPacket(in VideoPacket packet)
    {
        foreach (var s in Volatile.Read(ref _sinks))
        {
            try { s.OnVideoPacket(packet); }
            catch (Exception ex) { LogSinkError(s, ex); }
        }
    }

    public void OnAudioConfig(AudioStreamConfig config)
    {
        Volatile.Write(ref _audioConfig, config);
        foreach (var s in Volatile.Read(ref _sinks)) Safe(s, x => x.OnAudioConfig(config));
    }

    public void OnAudioPacket(in AudioPacket packet)
    {
        foreach (var s in Volatile.Read(ref _sinks))
        {
            try { s.OnAudioPacket(packet); }
            catch (Exception ex) { LogSinkError(s, ex); }
        }
    }

    public void OnStreamReset()
    {
        Volatile.Write(ref _videoConfig, null);
        Volatile.Write(ref _audioConfig, null);
        foreach (var s in Volatile.Read(ref _sinks)) Safe(s, x => x.OnStreamReset());
    }

    private void Safe(IMediaPacketSink sink, Action<IMediaPacketSink> action)
    {
        try { action(sink); }
        catch (Exception ex) { LogSinkError(sink, ex); }
    }

    /// <summary>Loguje błąd odbiorcy najwyżej raz na 5 s na odbiorcę (żeby nie zalać logu przy 60 FPS).</summary>
    private void LogSinkError(IMediaPacketSink sink, Exception ex)
    {
        long now = PcClock.NowUs;
        lock (_gate)
        {
            if (_lastErrorLogUs.TryGetValue(sink, out var last) && now - last < 5_000_000) return;
            _lastErrorLogUs[sink] = now;
        }
        Log.Error(Tag, $"Odbiorca {sink.GetType().Name} rzucił wyjątek (strumień trwa dalej)", ex);
    }
}
