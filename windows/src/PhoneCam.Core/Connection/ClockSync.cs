using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>
/// Synchronizacja zegarów telefon-PC z ping/pong (PROTOCOL.md 2.8), jak w NTP:
/// offset = t_phone - (t_pc_send + t_pc_recv)/2. Wynik: mediana offsetów z 8 próbek o najmniejszym RTT
/// spośród ostatnich <see cref="WindowSize"/> próbek. Bezpieczna wątkowo.
/// </summary>
public sealed class ClockSync : IClockMapper
{
    public const int WindowSize = 32;
    public const int BestSamples = 8;

    private readonly object _gate = new();
    private readonly Queue<(long rtt, long offset)> _samples = new();
    private long _offsetUs;
    private bool _synced;

    public bool IsSynced { get { lock (_gate) return _synced; } }

    /// <summary>Aktualne przesunięcie: zegar telefonu minus zegar PC (µs).</summary>
    public long OffsetUs { get { lock (_gate) return _offsetUs; } }

    /// <summary>RTT ostatniej próbki (µs), -1 gdy brak.</summary>
    public long LastRttUs { get; private set; } = -1;

    /// <summary>Najmniejsze RTT w oknie (µs), -1 gdy brak.</summary>
    public long MinRttUs { get { lock (_gate) return _samples.Count == 0 ? -1 : _samples.Min(s => s.rtt); } }

    public int SampleCount { get { lock (_gate) return _samples.Count; } }

    /// <summary>Dodaje próbkę. Próbki z ujemnym RTT są odrzucane.</summary>
    public void AddSample(long pcSendUs, long pcRecvUs, long phoneUs)
    {
        long rtt = pcRecvUs - pcSendUs;
        if (rtt < 0) return;
        long offset = phoneUs - (pcSendUs + pcRecvUs) / 2;
        lock (_gate)
        {
            LastRttUs = rtt;
            _samples.Enqueue((rtt, offset));
            while (_samples.Count > WindowSize) _samples.Dequeue();
            var best = _samples.OrderBy(s => s.rtt).Take(BestSamples).Select(s => s.offset).OrderBy(o => o).ToArray();
            // Mediana; przy parzystej liczbie – średnia dwóch środkowych.
            int n = best.Length;
            _offsetUs = n % 2 == 1 ? best[n / 2] : (best[n / 2 - 1] + best[n / 2]) / 2;
            _synced = true;
        }
    }

    public long PhoneToPcUs(long phoneUs) => phoneUs - OffsetUs;

    /// <summary>Zamienia czas PC na zegar telefonu.</summary>
    public long PcToPhoneUs(long pcUs) => pcUs + OffsetUs;

    public void Reset()
    {
        lock (_gate)
        {
            _samples.Clear();
            _offsetUs = 0;
            _synced = false;
            LastRttUs = -1;
        }
    }
}
