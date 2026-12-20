using PhoneCam.Protocol;

namespace PhoneCam.Media;

/// <summary>
/// Migawka statystyk strumienia z ostatniej sekundy (podstawa adaptacyjnego bitrate w UI).
/// </summary>
public sealed record StreamStats
{
    /// <summary>PcClock w chwili zrobienia migawki (µs).</summary>
    public long PcTimeUs { get; init; }
    /// <summary>Faktyczna długość okna pomiaru (s), zwykle ~1.</summary>
    public double IntervalSeconds { get; init; }

    public double ReceivedFps { get; init; }
    public double DecodedFps { get; init; }
    /// <summary>Klatki faktycznie pokazane na ekranie (0, gdy nie ma podpiętego VideoView).</summary>
    public double DisplayedFps { get; init; }
    public double ReceivedKbps { get; init; }

    /// <summary>Opóźnienie end-to-end (naświetlenie na telefonie -> ekran PC), średnia z okna; null bez synchronizacji zegara lub bez klatek.</summary>
    public double? LatencyAvgMs { get; init; }
    public double? LatencyP95Ms { get; init; }
    /// <summary>true: mierzone w chwili prezentacji; false: w chwili zdekodowania (brak widoku).</summary>
    public bool LatencyAtDisplay { get; init; }
    public bool ClockSynced { get; init; }

    /// <summary>Opóźnienie przyjścia pakietu (odebrany na PC - naświetlenie), średnia; null bez synchronizacji.</summary>
    public double? NetworkLatencyAvgMs { get; init; }

    public long FramesDroppedTotal { get; init; }
    public int FramesDroppedLastSecond { get; init; }
    public long KeyframeRequestsTotal { get; init; }
    public long DecodeErrorsTotal { get; init; }

    public int DecoderQueueDepth { get; init; }
    /// <summary>Maksymalna głębokość kolejki dekodera w oknie pomiaru.</summary>
    public int DecoderQueueMax { get; init; }

    public string DecoderName { get; init; } = "";
    public bool HardwareDecoding { get; init; }
    public string GpuName { get; init; } = "";

    public int Width { get; init; }
    public int Height { get; init; }
    public VideoCodec? Codec { get; init; }
    public bool Hdr { get; init; }
    public int ConfigFps { get; init; }
    public int ConfigBitrate { get; init; }

    public long AudioPacketsTotal { get; init; }
    public long AudioPacketsDropped { get; init; }

    public override string ToString()
    {
        string lat = LatencyAvgMs is { } a ? $"{a:0} ms (p95 {LatencyP95Ms:0})" : "brak synchronizacji zegara";
        return $"{Width}x{Height} {Codec}{(Hdr ? " HDR" : "")} | odebrane {ReceivedFps:0.#} kl/s, zdekodowane {DecodedFps:0.#}, " +
               $"wyświetlone {DisplayedFps:0.#} | {ReceivedKbps:0} kb/s | opóźnienie {lat} | zgubione {FramesDroppedLastSecond}/s " +
               $"(łącznie {FramesDroppedTotal}) | kolejka {DecoderQueueDepth} (max {DecoderQueueMax}) | {DecoderName}";
    }
}
