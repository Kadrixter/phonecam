using PhoneCam.Core;
using PhoneCam.Media.Decoding;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Cpu;

/// <summary>
/// Osobny wątek wyjścia CPU (wirtualna kamera, NDI): pobranie klatki z GPU, tone mapping,
/// rotation/mirror i rozesłanie do odbiorców. Trzyma tylko najnowszą klatkę – jeśli nie nadąża,
/// pomija pośrednie, więc nigdy nie spowalnia dekodowania ani podglądu.
/// </summary>
internal sealed class DecodedSinkWorker : IDisposable
{
    private const string Tag = "WyjścieCPU";

    private readonly object _gate = new();
    private IDecodedVideoSink[] _sinks = Array.Empty<IDecodedVideoSink>();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private readonly CpuFrameConverter _converter = new();
    private VideoFrame? _pending;
    private volatile bool _stop;
    private long _delivered, _skipped;

    public DecodedSinkWorker()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "PhoneCam.DecodedSinks", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public bool HasSinks => Volatile.Read(ref _sinks).Length > 0;
    public long FramesDelivered => Interlocked.Read(ref _delivered);
    public long FramesSkipped => Interlocked.Read(ref _skipped);

    public void Add(IDecodedVideoSink sink)
    {
        lock (_gate)
        {
            if (Array.IndexOf(_sinks, sink) >= 0) return;
            _sinks = _sinks.Append(sink).ToArray();
        }
    }

    public void Remove(IDecodedVideoSink sink)
    {
        lock (_gate) _sinks = _sinks.Where(s => !ReferenceEquals(s, sink)).ToArray();
    }

    /// <summary>Wołane z wątku dekodera.</summary>
    public void Offer(VideoFrame frame)
    {
        if (_stop || !HasSinks) return;
        var old = Interlocked.Exchange(ref _pending, frame.AddRef());
        if (old != null)
        {
            old.Release();
            Interlocked.Increment(ref _skipped);
        }
        _signal.Set();
    }

    /// <summary>Porzuca oczekującą klatkę (np. przy resecie strumienia).</summary>
    public void Clear() => Interlocked.Exchange(ref _pending, null)?.Release();

    private void Run()
    {
        while (!_stop)
        {
            _signal.WaitOne(500);
            var frame = Interlocked.Exchange(ref _pending, null);
            if (frame == null) continue;
            try
            {
                var sinks = Volatile.Read(ref _sinks);
                if (sinks.Length == 0) continue;
                var decoded = _converter.Convert(frame);
                if (decoded == null) continue;
                foreach (var sink in sinks)
                {
                    try { sink.OnDecodedFrame(decoded); }
                    catch (Exception ex) { Log.Warn(Tag, $"Odbiorca klatek {sink.GetType().Name} zgłosił wyjątek", ex); }
                }
                Interlocked.Increment(ref _delivered);
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "Błąd konwersji klatki dla wyjścia CPU", ex);
            }
            finally
            {
                frame.Release();
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        _signal.Set();
        Clear();
        if (_thread.Join(3000))
        {
            _converter.Dispose();
            _signal.Dispose();
        }
        else Log.Warn(Tag, "Wątek wyjścia CPU nie zakończył się w 3 s");
    }
}
