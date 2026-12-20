namespace PhoneCam.Protocol;

// Wspólne typy przepływu mediów między modułami (Core -> Media/Outputs/App).
// UWAGA: to jest kontrakt między modułami. Sygnatur nie zmieniać bez uzgodnienia,
// wolno tylko dodawać nowe składowe.

public enum VideoCodec { H264, H265 }

/// <summary>Konfiguracja strumienia wideo z ramki VIDEO_CONFIG (PROTOCOL.md 3.2).</summary>
public sealed record VideoStreamConfig(
    int ConfigId,
    VideoCodec Codec,
    int Width,
    int Height,
    int Fps,
    int Bitrate,
    bool Hdr,
    string Transfer,     // "sdr" | "hlg"
    string Primaries,    // "bt709" | "bt2020"
    string Range,        // "limited" | "full"
    int Rotation,        // 0/90/180/270 – transformacja do zrobienia po stronie PC
    bool Mirror,
    byte[] CodecConfig); // SPS/PPS (H.264) lub VPS/SPS/PPS (H.265), Annex-B

/// <summary>
/// Jeden zakodowany access unit (Annex-B). Tablica pod <see cref="Data"/> jest świeżo
/// zaalokowana na pakiet i nikt jej nie modyfikuje – odbiorcy mogą ją trzymać.
/// </summary>
public readonly record struct VideoPacket(
    long TimestampUs,      // zegar telefonu (PROTOCOL.md 3.3)
    bool IsKey,
    ReadOnlyMemory<byte> Data,
    long ReceivedAtUs,     // PcClock.NowUs w chwili odebrania
    int ConfigId);

public sealed record AudioStreamConfig(
    string Codec,          // "aac"
    int SampleRate,
    int Channels,
    int Bitrate,
    byte[] AudioSpecificConfig);

public readonly record struct AudioPacket(
    long TimestampUs,
    ReadOnlyMemory<byte> Data,
    long ReceivedAtUs);

/// <summary>Odbiorca zakodowanych pakietów (dekoder, RTSP, SRT...). Wołany z wątku czytającego sieć: nie blokować.</summary>
public interface IMediaPacketSink
{
    void OnVideoConfig(VideoStreamConfig config);
    void OnVideoPacket(in VideoPacket packet);
    void OnAudioConfig(AudioStreamConfig config);
    void OnAudioPacket(in AudioPacket packet);
    /// <summary>Strumień przerwany (rozłączenie). Kolejne dane zaczną się od nowego VIDEO_CONFIG.</summary>
    void OnStreamReset();
}

/// <summary>
/// Zdekodowana klatka w pamięci CPU, NV12 (8 bit, BT.709, zakres limited), już po tone mappingu
/// (HDR->SDR) i po transformacji rotation/mirror. Y: Height wierszy po <see cref="StrideY"/>
/// bajtów, potem UV: Height/2 wierszy po <see cref="StrideUV"/> bajtów.
/// Obiekt jest pożyczony na czas wywołania OnDecodedFrame – kto chce go trzymać, kopiuje.
/// </summary>
public sealed class DecodedFrame
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int StrideY { get; init; }
    public int StrideUV { get; init; }
    public byte[] Buffer { get; init; } = Array.Empty<byte>();
    public int OffsetUV { get; init; }
    public long TimestampUs { get; init; }   // zegar telefonu
    public long PcTimeUs { get; init; }      // PcClock.NowUs po zdekodowaniu
}

public interface IDecodedVideoSink
{
    /// <summary>Wołane z wątku dekodera. Nie blokować dłużej niż kilka ms.</summary>
    void OnDecodedFrame(DecodedFrame frame);
}

public interface IDecodedAudioSink
{
    /// <summary>Próbki float32 przeplecione, wołane z wątku dekodera audio.</summary>
    void OnAudioSamples(ReadOnlySpan<float> interleaved, int channels, int sampleRate, long timestampUs);
}

/// <summary>Zegar PC w µs (monotoniczny, Stopwatch).</summary>
public static class PcClock
{
    private static readonly long Start = System.Diagnostics.Stopwatch.GetTimestamp();
    private static readonly double TicksToUs = 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency;
    public static long NowUs => (long)((System.Diagnostics.Stopwatch.GetTimestamp() - Start) * TicksToUs);
}

/// <summary>Przeliczanie zegara telefonu na zegar PC (z ping/pong, PROTOCOL.md 2.8).</summary>
public interface IClockMapper
{
    bool IsSynced { get; }
    /// <summary>Zamienia timestamp telefonu (µs) na PcClock (µs).</summary>
    long PhoneToPcUs(long phoneUs);
}
