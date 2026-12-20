namespace PhoneCam.Outputs.Common;

/// <summary>Element kolejki wysyłkowej: rozmiar i to, czy jest klatką kluczową wideo.</summary>
public interface IQueuedUnit
{
    bool IsVideo { get; }
    bool IsKeyFrame { get; }
    int Size { get; }
}

/// <summary>
/// Ograniczona kolejka jednego odbiorcy. Po przepełnieniu (albo po <see cref="Reset"/>) odrzuca
/// wszystko do następnej klatki kluczowej wideo – odbiorca dostaje wtedy dekodowalny strumień,
/// a wolny klient nie wpływa na pozostałych. Enqueue nigdy nie blokuje.
/// </summary>
public sealed class DropToKeyQueue<T> where T : class, IQueuedUnit
{
    private readonly object _gate = new();
    private readonly Queue<T> _queue = new();
    private readonly long _maxBytes;
    private readonly int _maxCount;
    private long _bytes;
    private bool _waitForKey = true;
    private bool _completed;

    public DropToKeyQueue(long maxBytes, int maxCount)
    {
        _maxBytes = maxBytes;
        _maxCount = maxCount;
    }

    /// <summary>Liczba elementów odrzuconych od utworzenia.</summary>
    public long Dropped { get; private set; }

    /// <summary>Liczba przepełnień (każde oznacza odrzucenie do klatki kluczowej).</summary>
    public long Overflows { get; private set; }

    public int Count { get { lock (_gate) return _queue.Count; } }

    public bool IsWaitingForKey { get { lock (_gate) return _waitForKey; } }

    /// <summary>Dodaje element. Zwraca false, gdy element odrzucono (czekanie na klatkę kluczową lub przepełnienie).</summary>
    public bool Enqueue(T item)
    {
        lock (_gate)
        {
            if (_completed) return false;
            bool key = item.IsVideo && item.IsKeyFrame;
            if (_queue.Count >= _maxCount || _bytes + item.Size > _maxBytes)
            {
                Dropped += _queue.Count;
                _queue.Clear();
                _bytes = 0;
                _waitForKey = true;
                Overflows++;
            }
            if (_waitForKey)
            {
                if (!key) { Dropped++; return false; }
                _waitForKey = false;
            }
            _queue.Enqueue(item);
            _bytes += item.Size;
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>Pobiera element, czekając najwyżej <paramref name="timeoutMs"/>. False po czasie albo po Complete.</summary>
    public bool TryDequeue(out T? item, int timeoutMs)
    {
        lock (_gate)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (_queue.Count == 0)
            {
                if (_completed) { item = null; return false; }
                long left = deadline - Environment.TickCount64;
                if (left <= 0 || !Monitor.Wait(_gate, (int)left))
                {
                    if (_queue.Count > 0) break;
                    item = null;
                    return false;
                }
            }
            item = _queue.Dequeue();
            _bytes -= item.Size;
            return true;
        }
    }

    /// <summary>Czyści kolejkę i każe czekać na następną klatkę kluczową.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _queue.Clear();
            _bytes = 0;
            _waitForKey = true;
        }
    }

    /// <summary>Kończy kolejkę – budzi czekających, kolejne Enqueue są ignorowane.</summary>
    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _queue.Clear();
            _bytes = 0;
            Monitor.PulseAll(_gate);
        }
    }
}
