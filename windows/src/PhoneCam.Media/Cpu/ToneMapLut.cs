namespace PhoneCam.Media.Cpu;

/// <summary>Opis kolorów źródła (z VIDEO_CONFIG i formatu klatki).</summary>
public readonly record struct SourceColor(int BitDepth, bool Hlg, bool Bt2020, bool FullRange)
{
    public static SourceColor Sdr8 => new(8, false, false, false);
}

/// <summary>
/// Tablice konwersji dowolnego wejścia (NV12/P010, SDR/HLG, BT.709/BT.2020, limited/full)
/// na NV12 8 bit BT.709 limited.
///
/// Luma (LUT na kod wejściowy): HLG odwrotny OETF -> światło sceny -> OOTF (gamma 1.2, 1000 nit)
/// -> EETF BT.2390 (kompresja świateł do szczytu SDR = 203 nit, czyli bieli odniesienia HDR)
/// -> kodowanie dla wyświetlacza SDR (odwrotność BT.1886, 1/2.4) -> kod 16..235.
///
/// Chroma (aproksymacja w YUV): macierz 2x2 na (Cb, Cr) wyprowadzona z
/// YCbCr709 &lt;- RGB709 &lt;- RGB2020 &lt;- YCbCr2020 (bez niej obraz BT.2020 wygląda na wyblakły)
/// razy wzmocnienie zależne od lumy (Y'out / Y'in), żeby nasycenie względem jasności
/// zostało zachowane po kompresji tonów.
/// </summary>
public sealed class ToneMapLut
{
    public const int GainShift = 12;   // ChromaGain w Q12
    public const int MatrixShift = 14; // M00..M11 w Q14 (z przeskalowaniem zakresu)

    /// <summary>Szczyt luminancji wyświetlacza HLG przyjęty do OOTF (nit).</summary>
    public const double HlgPeakNits = 1000.0;
    /// <summary>Biel odniesienia HDR (BT.2408) – mapowana na szczyt SDR.</summary>
    public const double SdrPeakNits = 203.0;

    public SourceColor Source { get; }
    public int Bits { get; }
    public int ChromaCenter { get; }
    public bool IsIdentity { get; }
    /// <summary>Kod wejściowy lumy (0..2^Bits-1) -> Y 8 bit limited.</summary>
    public byte[] Luma { get; }
    /// <summary>Średni kod lumy bloku 2x2 -> wzmocnienie chromy Q12.</summary>
    public int[] ChromaGain { get; }
    public int M00 { get; }
    public int M01 { get; }
    public int M10 { get; }
    public int M11 { get; }

    private ToneMapLut(SourceColor src)
    {
        Source = src;
        Bits = src.BitDepth > 8 ? 10 : 8;
        int size = 1 << Bits;
        ChromaCenter = 1 << (Bits - 1);
        Luma = new byte[size];
        ChromaGain = new int[size];
        IsIdentity = Bits == 8 && !src.Hlg && !src.Bt2020 && !src.FullRange;

        double maxCode = size - 1;
        double scale = 1 << (Bits - 8);
        // Normalizacja wejścia: limited 16..235 (x2^(n-8)), full 0..2^n-1.
        double yLo = src.FullRange ? 0 : 16 * scale;
        double yRange = src.FullRange ? maxCode : 219 * scale;
        double cRange = src.FullRange ? maxCode : 224 * scale;

        for (int code = 0; code < size; code++)
        {
            double e = Math.Clamp((code - yLo) / yRange, 0.0, 1.0);
            double outN = src.Hlg ? HlgToSdrSignal(e) : e;
            Luma[code] = (byte)Math.Clamp((int)Math.Round(16 + outN * 219), 16, 235);

            double gain = 1.0;
            if (src.Hlg)
            {
                // Poniżej ~2% sygnału stosunek jest niestabilny – bierzemy wartość z progu.
                double eRef = Math.Max(e, 0.02);
                gain = Math.Clamp(HlgToSdrSignal(eRef) / eRef, 0.25, 2.0);
            }
            ChromaGain[code] = (int)Math.Round(gain * (1 << GainShift));
        }

        // Macierz chromy: znormalizowane Cb/Cr (-0.5..0.5) wejścia -> wyjścia, razy skala zakresu (224 / cRange).
        var m = src.Bt2020 ? ChromaMatrix2020To709() : new[,] { { 1.0, 0.0 }, { 0.0, 1.0 } };
        double rangeScale = 224.0 / cRange;
        M00 = (int)Math.Round(m[0, 0] * rangeScale * (1 << MatrixShift));
        M01 = (int)Math.Round(m[0, 1] * rangeScale * (1 << MatrixShift));
        M10 = (int)Math.Round(m[1, 0] * rangeScale * (1 << MatrixShift));
        M11 = (int)Math.Round(m[1, 1] * rangeScale * (1 << MatrixShift));
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<SourceColor, ToneMapLut> Cache = new();

    /// <summary>Zwraca (zbudowaną raz i zapamiętaną) tablicę dla danego źródła.</summary>
    public static ToneMapLut Get(SourceColor src)
    {
        lock (CacheGate)
        {
            if (!Cache.TryGetValue(src, out var lut))
            {
                lut = new ToneMapLut(src);
                Cache[src] = lut;
            }
            return lut;
        }
    }

    // ---------------------------------------------------------------- krzywe

    /// <summary>Sygnał HLG (0..1) -> znormalizowany sygnał SDR (0..1, przed kodowaniem 16..235).</summary>
    public static double HlgToSdrSignal(double hlgSignal)
    {
        double scene = HlgInverseOetf(hlgSignal);                  // światło sceny 0..1
        double displayNits = HlgPeakNits * Math.Pow(scene, 1.2);   // OOTF (luminancja, gamma 1.2 dla 1000 nit)
        double mapped = Bt2390Eetf(displayNits, HlgPeakNits, SdrPeakNits);
        double linear = Math.Clamp(mapped / SdrPeakNits, 0.0, 1.0);
        return Math.Pow(linear, 1.0 / 2.4);                        // odwrotność BT.1886
    }

    /// <summary>Odwrotny OETF HLG (ARIB STD-B67 / BT.2100): sygnał 0..1 -> światło sceny 0..1.</summary>
    public static double HlgInverseOetf(double e)
    {
        const double a = 0.17883277, b = 0.28466892, c = 0.55991073;
        e = Math.Clamp(e, 0.0, 1.0);
        return e <= 0.5 ? e * e / 3.0 : (Math.Exp((e - c) / a) + b) / 12.0;
    }

    /// <summary>OETF HLG: światło sceny 0..1 -> sygnał 0..1 (do testów i generowania danych).</summary>
    public static double HlgOetf(double l)
    {
        const double a = 0.17883277, b = 0.28466892, c = 0.55991073;
        l = Math.Clamp(l, 0.0, 1.0);
        return l <= 1.0 / 12.0 ? Math.Sqrt(3 * l) : a * Math.Log(12 * l - b) + c;
    }

    private const double PqM1 = 2610.0 / 16384, PqM2 = 2523.0 / 4096 * 128;
    private const double PqC1 = 3424.0 / 4096, PqC2 = 2413.0 / 4096 * 32, PqC3 = 2392.0 / 4096 * 32;

    public static double PqEncode(double nits)
    {
        double y = Math.Clamp(nits / 10000.0, 0.0, 1.0);
        double p = Math.Pow(y, PqM1);
        return Math.Pow((PqC1 + PqC2 * p) / (1 + PqC3 * p), PqM2);
    }

    public static double PqDecode(double e)
    {
        double p = Math.Pow(Math.Clamp(e, 0.0, 1.0), 1.0 / PqM2);
        double y = Math.Pow(Math.Max(p - PqC1, 0) / (PqC2 - PqC3 * p), 1.0 / PqM1);
        return y * 10000.0;
    }

    /// <summary>EETF z ITU-R BT.2390 (kolano Hermite'a w dziedzinie PQ), czerń źródła i celu = 0.</summary>
    public static double Bt2390Eetf(double nits, double sourcePeakNits, double targetPeakNits)
    {
        double srcMax = PqEncode(sourcePeakNits);
        double e1 = PqEncode(nits) / srcMax;
        double maxLum = PqEncode(targetPeakNits) / srcMax;
        double ks = 1.5 * maxLum - 0.5;
        double e2;
        if (e1 < ks) e2 = e1;
        else
        {
            double t = (e1 - ks) / (1 - ks);
            double t2 = t * t, t3 = t2 * t;
            e2 = (2 * t3 - 3 * t2 + 1) * ks + (t3 - 2 * t2 + t) * (1 - ks) + (-2 * t3 + 3 * t2) * maxLum;
        }
        return PqDecode(Math.Min(e2, maxLum) * srcMax);
    }

    /// <summary>
    /// Macierz 2x2 dla (Cb, Cr) z kompozycji YCbCr709 &lt;- RGB709 &lt;- RGB2020 &lt;- YCbCr2020
    /// zastosowanej (w przybliżeniu) do wartości nieliniowych.
    /// </summary>
    public static double[,] ChromaMatrix2020To709()
    {
        var rgbFromYcc2020 = RgbFromYcc(0.2627, 0.0593);
        var ycc709FromRgb = YccFromRgb(0.2126, 0.0722);
        var rgb709From2020 = new[,]
        {
            { 1.660491, -0.587641, -0.072850 },
            { -0.124550, 1.132900, -0.008349 },
            { -0.018151, -0.100579, 1.118730 },
        };
        var a = Mul(ycc709FromRgb, Mul(rgb709From2020, rgbFromYcc2020));
        return new[,] { { a[1, 1], a[1, 2] }, { a[2, 1], a[2, 2] } };
    }

    private static double[,] YccFromRgb(double kr, double kb)
    {
        double kg = 1 - kr - kb;
        return new[,]
        {
            { kr, kg, kb },
            { -kr / (2 * (1 - kb)), -kg / (2 * (1 - kb)), 0.5 },
            { 0.5, -kg / (2 * (1 - kr)), -kb / (2 * (1 - kr)) },
        };
    }

    private static double[,] RgbFromYcc(double kr, double kb)
    {
        double kg = 1 - kr - kb;
        return new[,]
        {
            { 1, 0, 2 * (1 - kr) },
            { 1, -2 * (1 - kb) * kb / kg, -2 * (1 - kr) * kr / kg },
            { 1, 2 * (1 - kb), 0 },
        };
    }

    private static double[,] Mul(double[,] x, double[,] y)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int k = 0; k < 3; k++)
                    r[i, j] += x[i, k] * y[k, j];
        return r;
    }
}
