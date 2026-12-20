using PhoneCam.Protocol;

namespace PhoneCam.Core.Settings;

/// <summary>Preset jakości strumienia: rozdzielczość, FPS, bitrate (bit/s) i opcjonalnie kodek.</summary>
public sealed record StreamPreset(string Name, int Width, int Height, int Fps, int Bitrate, string? Codec = null, bool IsBuiltIn = false)
{
    public override string ToString() => Name;
}

/// <summary>Presety wbudowane i dopasowanie presetu do możliwości kamery.</summary>
public static class StreamPresets
{
    /// <summary>Wysokość, poniżej której preset traktujemy jako "oszczędny" (patrz <see cref="NearestSize"/>).</summary>
    public const int MinLowHeight = 480;

    /// <summary>Tolerancja porównania proporcji obrazu (±2%).</summary>
    private const double AspectTolerance = 0.02;

    /// <summary>Najniższy bitrate, do jakiego <see cref="Resolve"/> obniży preset przy mniejszej rozdzielczości.</summary>
    private const int MinResolvedBitrate = 500_000;

    public static StreamPreset Meeting720p30 { get; } = new("Spotkanie 720p30", 1280, 720, 30, 3_000_000, IsBuiltIn: true);
    public static StreamPreset Stream1080p60 { get; } = new("Stream 1080p60", 1920, 1080, 60, 12_000_000, IsBuiltIn: true);
    public static StreamPreset WeakWifi { get; } = new("Słabe Wi-Fi", 854, 480, 24, 1_500_000, IsBuiltIn: true);

    public static IReadOnlyList<StreamPreset> BuiltIn { get; } = new[] { Meeting720p30, Stream1080p60, WeakWifi };

    public static StreamPreset FromCustom(CustomPreset p) =>
        new(p.Name, p.Width, p.Height, p.Fps, p.Bitrate, AppSettings.NormalizeCodec(p.Codec), IsBuiltIn: false);

    public static CustomPreset ToCustom(StreamPreset p) => new()
    {
        Name = p.Name,
        Width = p.Width,
        Height = p.Height,
        Fps = p.Fps,
        Bitrate = p.Bitrate,
        Codec = AppSettings.NormalizeCodec(p.Codec),
    };

    /// <summary>
    /// Dopasowuje preset do kamery: patch <see cref="StreamParams"/> z Width/Height/Fps/Bitrate
    /// (+ Codec tylko, gdy preset go ma i telefon go obsługuje; przy <paramref name="caps"/> == null kodek presetu jest przekazywany).
    /// <paramref name="camera"/> == null albo kamera bez listy rozdzielczości: wartości presetu bez zmian.
    /// Gdy dopasowany tryb ma mniej pikseli na sekundę niż preset, bitrate jest proporcjonalnie obniżany
    /// (najwyżej o połowę, nie poniżej 0,5 Mb/s) – większy tryb nie podnosi bitrate.
    /// </summary>
    public static StreamParams Resolve(StreamPreset preset, CameraCaps? camera, Capabilities? caps)
    {
        ArgumentNullException.ThrowIfNull(preset);
        string? codec = preset.Codec is { } c && (caps is null || caps.SupportsCodec(c)) ? c : null;

        int width = preset.Width, height = preset.Height, fps = preset.Fps, bitrate = preset.Bitrate;
        if (camera != null && NearestSize(camera, preset.Width, preset.Height) is { } size)
        {
            width = size.W;
            height = size.H;
            fps = NearestFps(size.Fps, preset.Fps);
            double presetRate = (double)preset.Width * preset.Height * preset.Fps;
            double resolvedRate = (double)width * height * fps;
            if (presetRate > 0 && resolvedRate < presetRate)
            {
                var ratio = Math.Max(0.5, resolvedRate / presetRate);
                var scaled = (int)(Math.Round(preset.Bitrate * ratio / 10_000.0) * 10_000);
                bitrate = Math.Min(preset.Bitrate, Math.Max(MinResolvedBitrate, scaled));
            }
        }

        return new StreamParams { Width = width, Height = height, Fps = fps, Bitrate = bitrate, Codec = codec };
    }

    /// <summary>
    /// Najbliższa obsługiwana rozdzielczość. Dokładne trafienie wygrywa. Dla żądanej wysokości ≤ 480:
    /// najmniejsza dostępna o wysokości ≥ 480 (przy równej wysokości – ta o tych samych proporcjach, potem mniejsza),
    /// a jeśli takiej brak – największa dostępna. W pozostałych przypadkach: najpierw te same proporcje (±2%),
    /// potem najmniejsza różnica liczby pikseli, przy remisie większa. Null, gdy kamera nie podaje rozdzielczości.
    /// </summary>
    public static SizeCaps? NearestSize(CameraCaps camera, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var sizes = camera.Sizes.Where(s => s is { W: > 0, H: > 0 }).ToList();
        if (sizes.Count == 0) return null;

        var exact = sizes.FirstOrDefault(s => s.W == width && s.H == height);
        if (exact != null) return exact;

        if (height <= MinLowHeight)
        {
            var atLeast = sizes.Where(s => s.H >= MinLowHeight).ToList();
            if (atLeast.Count == 0) return sizes.OrderByDescending(Pixels).First();
            return atLeast
                .OrderBy(s => s.H)
                .ThenBy(s => SameAspect(s.W, s.H, width, height) ? 0 : 1)
                .ThenBy(Pixels)
                .First();
        }

        var sameAspect = sizes.Where(s => SameAspect(s.W, s.H, width, height)).ToList();
        var pool = sameAspect.Count > 0 ? sameAspect : sizes;
        long wanted = (long)width * height;
        return pool
            .OrderBy(s => Math.Abs(Pixels(s) - wanted))
            .ThenByDescending(Pixels)
            .First();
    }

    /// <summary>FPS: żądany, jeśli dostępny; inaczej największy ≤ żądany, a gdy brak – najmniejszy większy. Pusta lista: żądany.</summary>
    public static int NearestFps(IReadOnlyList<int> available, int fps)
    {
        if (available is null || available.Count == 0) return fps;
        if (available.Contains(fps)) return fps;
        var lower = available.Where(f => f <= fps).DefaultIfEmpty(int.MinValue).Max();
        if (lower != int.MinValue) return lower;
        return available.Where(f => f > fps).Min();
    }

    /// <summary>True, gdy proporcje obu rozmiarów różnią się o najwyżej ±2%.</summary>
    public static bool SameAspect(int w1, int h1, int w2, int h2)
    {
        if (w1 <= 0 || h1 <= 0 || w2 <= 0 || h2 <= 0) return false;
        double a = (double)w1 / h1, b = (double)w2 / h2;
        return Math.Abs(a / b - 1.0) <= AspectTolerance;
    }

    private static long Pixels(SizeCaps s) => (long)s.W * s.H;
}
