using PhoneCam.Protocol;

namespace PhoneCam.Media.Decoding;

internal enum QueueItemKind { Config, Packet, Reset }

internal readonly struct QueueItem
{
    public readonly QueueItemKind Kind;
    public readonly VideoStreamConfig? Config;
    public readonly VideoPacket Packet;

    private QueueItem(QueueItemKind kind, VideoStreamConfig? config, in VideoPacket packet)
    {
        Kind = kind; Config = config; Packet = packet;
    }

    public static QueueItem ForConfig(VideoStreamConfig c) => new(QueueItemKind.Config, c, default);
    public static QueueItem ForPacket(in VideoPacket p) => new(QueueItemKind.Packet, null, p);
    public static QueueItem ForReset() => new(QueueItemKind.Reset, null, default);
}

/// <summary>Wynik dodania pakietu: ile pakietów wyrzucono i czy trzeba poprosić o klatkę kluczową.</summary>
internal readonly record struct EnqueueResult(int Dropped, bool NeedKeyframe);

/// <summary>
/// Ograniczona kolejka pakietów do dekodera (jeden producent – wątek sieci, jeden konsument – dekoder).
/// Gdy dekoder nie nadąża (więcej niż <see cref="MaxQueuedFrames"/> klatek i najstarsza czeka dłużej niż
/// <see cref="MaxQueueDelayUs"/>), kolejka przeskakuje do najnowszej klatki kluczowej w kolejce, a gdy
/// takiej nie ma – wyrzuca wszystko i odrzuca pakiety aż do następnej klatki kluczowej.
/// Warunek czasowy chroni przed fałszywym alarmem, gdy kilka klatek przychodzi naraz (paczki Wi-Fi):
/// sprzętowy dekoder przerabia je w kilka ms, a renderer i tak pokazuje tylko najnowszą.
/// Konfiguracje i resety nigdy nie są wyrzucane.
/// </summary>
internal sealed class VideoPacketQueue
{
    private readonly object _gate = new();
    private readonly List<QueueItem> _items = new(16);
    private int _packetCount;
    private bool _waitForKey;
    private bool _closed;

    public int MaxQueuedFrames { get; set; } = 3;
    public long MaxQueueDelayUs { get; set; } = 100_000;
    /// <summary>Twardy limit niezależny od czasu (ochrona pamięci).</summary>
    public int HardLimit { get; set; } = 60;

    public int PacketCount { get { lock (_gate) return _packetCount; } }
    public bool WaitingForKeyframe { get { lock (_gate) return _waitForKey; } }

    public void EnqueueConfig(VideoStreamConfig config)
    {
        lock (_gate)
        {
            if (_closed) return;
            _items.Add(QueueItem.ForConfig(config));
            // Po nowej konfiguracji dekoder i tak czeka na klatkę kluczową, którą telefon wyśle zaraz po niej.
            _waitForKey = false;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Czyści kolejkę i wstawia znacznik resetu.</summary>
    public int EnqueueReset()
    {
        lock (_gate)
        {
            if (_closed) return 0;
            int dropped = _packetCount;
            _items.Clear();
            _packetCount = 0;
            _waitForKey = false;
            _items.Add(QueueItem.ForReset());
            Monitor.Pulse(_gate);
            return dropped;
        }
    }

    public EnqueueResult EnqueuePacket(in VideoPacket packet, long nowUs)
    {
        lock (_gate)
        {
            if (_closed) return default;
            if (_waitForKey)
            {
                if (!packet.IsKey) return new EnqueueResult(1, false);
                _waitForKey = false;
            }
            _items.Add(QueueItem.ForPacket(packet));
            _packetCount++;
            var result = default(EnqueueResult);
            if (_packetCount > MaxQueuedFrames)
            {
                int first = FirstPacketIndex();
                long age = nowUs - _items[first].Packet.ReceivedAtUs;
                if (age > MaxQueueDelayUs || _packetCount > HardLimit)
                    result = DropBacklog(first);
            }
            Monitor.Pulse(_gate);
            return result;
        }
    }

    private int FirstPacketIndex()
    {
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].Kind == QueueItemKind.Packet) return i;
        return -1;
    }

    private EnqueueResult DropBacklog(int firstPacket)
    {
        int lastKey = -1;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].Kind == QueueItemKind.Packet && _items[i].Packet.IsKey) { lastKey = i; break; }
        }
        if (lastKey == firstPacket) return default; // najstarsza jest kluczowa – nie da się nic pominąć

        int dropped = 0;
        int limit = lastKey >= 0 ? lastKey : _items.Count;
        for (int i = limit - 1; i >= 0; i--)
        {
            if (_items[i].Kind != QueueItemKind.Packet) continue;
            _items.RemoveAt(i);
            dropped++;
        }
        _packetCount -= dropped;
        if (lastKey >= 0) return new EnqueueResult(dropped, false);
        _waitForKey = true;
        return new EnqueueResult(dropped, true);
    }

    public bool TryDequeue(out QueueItem item, int timeoutMs)
    {
        lock (_gate)
        {
            if (_items.Count == 0 && !_closed) Monitor.Wait(_gate, timeoutMs);
            if (_items.Count == 0) { item = default; return false; }
            item = _items[0];
            _items.RemoveAt(0);
            if (item.Kind == QueueItemKind.Packet) _packetCount--;
            return true;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _items.Clear();
            _packetCount = 0;
            Monitor.PulseAll(_gate);
        }
    }
}
