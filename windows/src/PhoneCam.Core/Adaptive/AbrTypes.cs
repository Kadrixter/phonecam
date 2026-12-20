using System.Globalization;

namespace PhoneCam.Core.Adaptive;

/// <summary>Tryb obrazu: rozdzielczość i FPS.</summary>
public sealed record AbrMode(int Width, int Height, int Fps)
{
    public long PixelRate => (long)Width * Height * Fps;

    public override string ToString() => $"{Width}x{Height}@{Fps}";
}

/// <summary>Pomiar stanu łącza i odbioru, zwykle raz na sekundę.</summary>
public sealed record AbrSample
{
    /// <summary>Monotoniczny czas próbki.</summary>
    public TimeSpan Time { get; init; }
    /// <summary>Średnie opóźnienie end-to-end (null bez synchronizacji zegara).</summary>
    public double? LatencyAvgMs { get; init; }
    public double? LatencyP95Ms { get; init; }
    /// <summary>Zgubione klatki w ostatniej sekundzie.</summary>
    public int FramesDropped { get; init; }
    public int DecoderQueueDepth { get; init; }
    /// <summary>Bajty czekające w gnieździe wideo.</summary>
    public int ReceiveQueueBytes { get; init; }
    /// <summary>Ostatni RTT ping/pong, -1 = brak.</summary>
    public double RttMs { get; init; } = -1;
    public double MinRttMs { get; init; } = -1;
    public int MissedPongs { get; init; }
    /// <summary>Informacyjnie (log/UI); nie wpływa na wykrywanie przeciążenia.</summary>
    public double ReceivedKbps { get; init; }
    /// <summary>Informacyjnie; telefon sam obniża FPS przy słabym świetle, więc to nie jest sygnał przeciążenia.</summary>
    public double ReceivedFps { get; init; }
    public int ConfiguredFps { get; init; }
}

public enum AbrDirection { Down, Up }

/// <summary>Decyzja adaptacji. <see cref="Mode"/> != null tylko przy zmianie rozdzielczości/FPS.</summary>
public sealed record AbrDecision(int Bitrate, AbrMode? Mode, AbrDirection Direction, string Reason);

public enum AbrState { Idle, Stable, Congested, Recovering }

/// <summary>Progi i czasy algorytmu adaptacji (AIMD z histerezą).</summary>
public sealed class AbrOptions
{
    // --- Granice bitrate ---
    /// <summary>Bezwzględne minimum bitrate (bit/s).</summary>
    public int MinBitrate { get; set; } = 500_000;
    /// <summary>Minimum per tryb: bity na piksel (W·H·FPS). Poniżej tego progu zamiast obniżać bitrate zmienia się tryb.</summary>
    public double MinBitsPerPixel { get; set; } = 0.02;
    /// <summary>Minimum per tryb nie przekracza tej części sufitu trybu.</summary>
    public double MaxModeFloorFraction { get; set; } = 0.5;

    // --- Kroki ---
    /// <summary>Mnożnik przy przeciążeniu.</summary>
    public double DecreaseFactor { get; set; } = 0.7;
    /// <summary>Krok wzrostu jako część sufitu bieżącego trybu (addytywnie).</summary>
    public double IncreaseStepFraction { get; set; } = 0.08;
    /// <summary>Najmniejszy krok wzrostu (bit/s).</summary>
    public int MinIncreaseStep { get; set; } = 100_000;
    /// <summary>Powrót do wyższego trybu tylko, gdy bitrate ≥ tej części sufitu bieżącego trybu.</summary>
    public double ModeUpThreshold { get; set; } = 0.95;

    // --- Czasy ---
    /// <summary>Minimalny odstęp między obniżeniami.</summary>
    public TimeSpan MinIntervalDown { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Minimalny odstęp od ostatniej zmiany do wzrostu.</summary>
    public TimeSpan MinIntervalUp { get; set; } = TimeSpan.FromSeconds(4);
    /// <summary>Wymagana stabilność przed pierwszym wzrostem (wartość bazowa backoffu).</summary>
    public TimeSpan StableBeforeUp { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>Górna granica backoffu dla wzrostów powyżej bezpiecznego pułapu.</summary>
    public TimeSpan MaxStableBeforeUp { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>Wymagana stabilność przed powrotem do wyższego trybu (wartość bazowa backoffu).</summary>
    public TimeSpan StableBeforeModeUp { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Górna granica backoffu powrotu trybu.</summary>
    public TimeSpan MaxStableBeforeModeUp { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Okres ochronny po zmianie trybu: próbki są ignorowane (telefon rekonfiguruje enkoder).</summary>
    public TimeSpan ModeChangeGuard { get; set; } = TimeSpan.FromSeconds(6);
    /// <summary>Przeciążenie w tym czasie po wzroście = nieudana próba (powrót + backoff).</summary>
    public TimeSpan OscillationWindow { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>
    /// Przez tyle czasu po obniżeniu opadające opóźnienie/kolejka nie liczą się jako przeciążenie
    /// (zalegające dane dopiero się opróżniają – bez tego algorytm obniżałby za mocno).
    /// </summary>
    public TimeSpan DrainGrace { get; set; } = TimeSpan.FromSeconds(4);
    /// <summary>Okno, z którego liczona jest bazowa (minimalna) latencja.</summary>
    public TimeSpan LatencyBaselineWindow { get; set; } = TimeSpan.FromSeconds(60);

    // --- Wykrywanie przeciążenia ---
    /// <summary>Ile kolejnych złych próbek potrzeba do reakcji (pojedyncza szpilka nie obniża).</summary>
    public int CongestedSamplesToAct { get; set; } = 2;
    /// <summary>Średnia latencja ponad bazę o tyle ms = źle.</summary>
    public double LatencyRiseMs { get; set; } = 150;
    /// <summary>p95 latencji powyżej = źle.</summary>
    public double LatencyP95LimitMs { get; set; } = 400;
    /// <summary>RTT ponad minimalny o tyle ms = źle.</summary>
    public double RttRiseMs { get; set; } = 150;
    /// <summary>Bajty w gnieździe powyżej = źle.</summary>
    public int ReceiveQueueLimitBytes { get; set; } = 256 * 1024;
    /// <summary>Kolejka dekodera powyżej = źle.</summary>
    public int DecoderQueueLimit { get; set; } = 6;
    /// <summary>Zgubione klatki na sekundę powyżej = źle.</summary>
    public int DroppedFramesLimit { get; set; } = 2;
    /// <summary>Brakujące pongi powyżej = źle.</summary>
    public int MissedPongsLimit { get; set; } = 0;
}

internal static class AbrFormat
{
    private static readonly NumberFormatInfo Pl = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = " " };

    /// <summary>"8,0 Mb/s".</summary>
    public static string Mbps(int bitrate) => (bitrate / 1_000_000.0).ToString("0.0", Pl) + " Mb/s";

    public static string Ms(double ms) => Math.Round(ms).ToString("0", Pl) + " ms";
}
