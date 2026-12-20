using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhoneCam.Core;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Audio;

/// <summary>Urządzenie wyjściowe audio (głośniki, słuchawki).</summary>
public sealed record AudioOutputDevice(string Id, string Name, bool IsDefault)
{
    public override string ToString() => IsDefault ? $"{Name} (domyślne)" : Name;
}

/// <summary>
/// Odsłuch dźwięku z telefonu na PC: WASAPI shared (~50 ms), bufor z ograniczeniem narastania
/// opóźnienia (powyżej <see cref="MaxBufferedMs"/> przycina do <see cref="TargetBufferedMs"/>).
/// Podpinany do pipeline jako <see cref="IDecodedAudioSink"/>.
/// </summary>
public sealed class AudioMonitor : IDecodedAudioSink, IDisposable
{
    private const string Tag = "Odsłuch";
    public const int LatencyMs = 50;
    public const int MaxBufferedMs = 200;
    public const int TargetBufferedMs = 80;

    private readonly object _gate = new();
    private WasapiOut? _output;
    private BufferedWaveProvider? _buffer;
    private int _rate, _channels;
    private byte[] _bytes = Array.Empty<byte>();
    private byte[] _discard = Array.Empty<byte>();
    private bool _enabled;
    private string? _deviceId;
    private float _volume = 1f;
    private long _retryAfterUs;
    private bool _disposed;
    private long _trimmed;

    /// <summary>Błąd urządzenia wyjściowego (np. odłączone słuchawki). Wołane z wątku audio.</summary>
    public event Action<string>? Error;

    /// <summary>Włącza/wyłącza odsłuch (domyślnie wyłączony).</summary>
    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                if (_enabled == value) return;
                _enabled = value;
                if (!value) CloseOutput();
                _retryAfterUs = 0;
            }
        }
    }

    /// <summary>Głośność 0..1.</summary>
    public float Volume
    {
        get { lock (_gate) return _volume; }
        set { lock (_gate) _volume = Math.Clamp(value, 0f, 1f); }
    }

    /// <summary>Id urządzenia z <see cref="GetOutputDevices"/>; null = domyślne urządzenie systemu.</summary>
    public string? DeviceId
    {
        get { lock (_gate) return _deviceId; }
        set
        {
            lock (_gate)
            {
                if (_deviceId == value) return;
                _deviceId = value;
                CloseOutput();
                _retryAfterUs = 0;
            }
        }
    }

    /// <summary>Ile razy przycięto bufor z powodu narastającego opóźnienia.</summary>
    public long TrimCount => Interlocked.Read(ref _trimmed);

    /// <summary>Aktualnie zbuforowane audio (ms).</summary>
    public double BufferedMs { get { lock (_gate) return _buffer?.BufferedDuration.TotalMilliseconds ?? 0; } }

    public static IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        var list = new List<AudioOutputDevice>();
        try
        {
            using var en = new MMDeviceEnumerator();
            string? defId = null;
            try
            {
                if (en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                    using (var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) defId = def.ID;
            }
            catch (COMException) { }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d) list.Add(new AudioOutputDevice(d.ID, d.FriendlyName, d.ID == defId));
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Nie udało się pobrać listy urządzeń audio", ex);
        }
        return list;
    }

    public void OnAudioSamples(ReadOnlySpan<float> interleaved, int channels, int sampleRate, long timestampUs)
    {
        lock (_gate)
        {
            if (!_enabled || _disposed || channels <= 0 || sampleRate <= 0) return;
            if (_output == null || _rate != sampleRate || _channels != channels)
            {
                if (PcClock.NowUs < _retryAfterUs) return;
                if (!OpenOutput(sampleRate, channels)) return;
            }

            int bytes = interleaved.Length * sizeof(float);
            if (_bytes.Length < bytes) _bytes = new byte[bytes];
            var dst = MemoryMarshal.Cast<byte, float>(_bytes.AsSpan(0, bytes));
            float vol = _volume;
            if (vol >= 0.999f) interleaved.CopyTo(dst);
            else for (int i = 0; i < interleaved.Length; i++) dst[i] = interleaved[i] * vol;

            var buf = _buffer!;
            buf.AddSamples(_bytes, 0, bytes);

            // Ograniczenie narastania opóźnienia: zegar telefonu i karty dźwiękowej nie są zsynchronizowane.
            if (buf.BufferedDuration.TotalMilliseconds > MaxBufferedMs)
            {
                int bytesPerMs = sampleRate * channels * sizeof(float) / 1000;
                int excess = (int)(buf.BufferedDuration.TotalMilliseconds - TargetBufferedMs) * bytesPerMs;
                excess -= excess % (channels * sizeof(float));
                if (excess > 0)
                {
                    if (_discard.Length < excess) _discard = new byte[excess];
                    buf.Read(_discard, 0, excess);
                    Interlocked.Increment(ref _trimmed);
                }
            }
        }
    }

    private bool OpenOutput(int rate, int channels)
    {
        CloseOutput();
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice device = _deviceId != null
                ? en.GetDevice(_deviceId)
                : en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromSeconds(1),
                DiscardOnBufferOverflow = true,
                ReadFully = true,
            };
            var output = new WasapiOut(device, AudioClientShareMode.Shared, true, LatencyMs);
            output.Init(buffer);
            output.PlaybackStopped += OnPlaybackStopped;
            output.Play();
            _output = output;
            _buffer = buffer;
            _rate = rate;
            _channels = channels;
            Log.Info(Tag, $"Odsłuch na \"{device.FriendlyName}\": {rate} Hz, kanały {channels}, opóźnienie {LatencyMs} ms");
            return true;
        }
        catch (Exception ex)
        {
            _retryAfterUs = PcClock.NowUs + 3_000_000;
            var msg = $"Nie udało się uruchomić odsłuchu: {ex.Message}";
            Log.Warn(Tag, msg, ex);
            RaiseError(msg);
            return false;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null) return;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _output)) return;
            CloseOutput();
            _retryAfterUs = PcClock.NowUs + 2_000_000;
        }
        var msg = $"Urządzenie odsłuchu przestało działać: {e.Exception.Message}";
        Log.Warn(Tag, msg);
        RaiseError(msg);
    }

    private void RaiseError(string msg)
    {
        var h = Error;
        if (h == null) return;
        ThreadPool.QueueUserWorkItem(_ => { try { h(msg); } catch (Exception ex) { Log.Warn(Tag, "Obsługa błędu odsłuchu zgłosiła wyjątek", ex); } });
    }

    private void CloseOutput()
    {
        var output = _output;
        _output = null;
        _buffer = null;
        _rate = _channels = 0;
        if (output == null) return;
        output.PlaybackStopped -= OnPlaybackStopped;
        // WASAPI zatrzymujemy poza wątkiem UI (STA) i poza blokadą.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { output.Stop(); output.Dispose(); }
            catch (Exception ex) { Log.Warn(Tag, "Błąd przy zamykaniu odsłuchu", ex); }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseOutput();
        }
    }
}
