using PhoneCam.Protocol;

namespace PhoneCam.Media;

/// <summary>Liczniki statystyk aktualizowane z różnych wątków; migawka raz na sekundę.</summary>
internal sealed class StatsCollector
{
    private readonly object _gate = new();
    private long _rxFrames, _rxBytes, _decoded, _displayed, _dropped;
    private long _droppedTotal, _keyRequests, _decodeErrors;
    private int _queueMax;
    private readonly List<double> _displayLatency = new(256);
    private readonly List<double> _decodeLatency = new(256);
    private readonly List<double> _networkLatency = new(256);
    private long _lastSnapshotUs = PcClock.NowUs;

    public void OnReceived(int bytes, int queueDepth)
    {
        lock (_gate)
        {
            _rxFrames++;
            _rxBytes += bytes;
            if (queueDepth > _queueMax) _queueMax = queueDepth;
        }
    }

    public void OnNetworkLatency(double ms) { lock (_gate) _networkLatency.Add(ms); }

    public void OnDropped(int count)
    {
        if (count <= 0) return;
        lock (_gate) { _dropped += count; _droppedTotal += count; }
    }

    public void OnDecoded(double? latencyMs)
    {
        lock (_gate)
        {
            _decoded++;
            if (latencyMs is { } l) _decodeLatency.Add(l);
        }
    }

    public void OnDisplayed(double? latencyMs)
    {
        lock (_gate)
        {
            _displayed++;
            if (latencyMs is { } l) _displayLatency.Add(l);
        }
    }

    public void OnKeyframeRequested() { lock (_gate) _keyRequests++; }
    public void OnDecodeError() { lock (_gate) _decodeErrors++; }

    public long DroppedTotal { get { lock (_gate) return _droppedTotal; } }

    /// <summary>Tworzy migawkę i zeruje liczniki okna.</summary>
    public StreamStats Snapshot(Func<StreamStats, StreamStats> fill, bool clockSynced)
        => fill(TakeWindow(clockSynced));

    private StreamStats TakeWindow(bool clockSynced)
    {
        lock (_gate)
        {
            long now = PcClock.NowUs;
            double sec = Math.Max((now - _lastSnapshotUs) / 1_000_000.0, 0.001);
            _lastSnapshotUs = now;

            bool atDisplay = _displayLatency.Count > 0 || _displayed > 0;
            var lat = atDisplay ? _displayLatency : _decodeLatency;
            double? avg = null, p95 = null, net = null;
            if (clockSynced && lat.Count > 0)
            {
                lat.Sort();
                avg = lat.Average();
                p95 = lat[Math.Min(lat.Count - 1, (int)Math.Ceiling(lat.Count * 0.95) - 1)];
            }
            if (clockSynced && _networkLatency.Count > 0) net = _networkLatency.Average();

            var s = new StreamStats
            {
                PcTimeUs = now,
                IntervalSeconds = sec,
                ReceivedFps = _rxFrames / sec,
                DecodedFps = _decoded / sec,
                DisplayedFps = _displayed / sec,
                ReceivedKbps = _rxBytes * 8 / 1000.0 / sec,
                LatencyAvgMs = avg,
                LatencyP95Ms = p95,
                LatencyAtDisplay = atDisplay,
                ClockSynced = clockSynced,
                NetworkLatencyAvgMs = net,
                FramesDroppedTotal = _droppedTotal,
                FramesDroppedLastSecond = (int)_dropped,
                KeyframeRequestsTotal = _keyRequests,
                DecodeErrorsTotal = _decodeErrors,
                DecoderQueueMax = _queueMax,
            };
            _rxFrames = _rxBytes = _decoded = _displayed = _dropped = 0;
            _queueMax = 0;
            _displayLatency.Clear();
            _decodeLatency.Clear();
            _networkLatency.Clear();
            return s;
        }
    }
}
