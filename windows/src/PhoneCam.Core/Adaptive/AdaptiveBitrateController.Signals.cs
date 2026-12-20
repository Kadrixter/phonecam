using PhoneCam.Core.Settings;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Adaptive;

public sealed partial class AdaptiveBitrateController
{
    /// <summary>Najmniejsza wysokość szczebla drabinki.</summary>
    public const int MinLadderHeight = 360;
    /// <summary>Preferowana najmniejsza wysokość (360p tylko, gdy kamera nie ma nic między 480 a celem).</summary>
    public const int PreferredMinLadderHeight = 480;
    /// <summary>Maksymalna liczba szczebli drabinki.</summary>
    public const int MaxLadderRungs = 5;
    /// <summary>Kolejny szczebel rozdzielczości ma najwyżej tyle pikseli co poprzedni (sensowny krok).</summary>
    private const double LadderPixelStep = 0.7;
    private const int LadderFpsCap = 30;
    private const int LowFpsMin = 15;
    private const int LowFpsMax = 24;

    /// <summary>
    /// Sygnały przeciążenia w próbce (opisy po polsku); pusta lista = próbka dobra.
    /// Brak latencji (null) nie jest sygnałem. Opadające opóźnienie/kolejka tuż po obniżeniu też nie.
    /// </summary>
    private List<string> Detect(AbrSample s, TimeSpan now)
    {
        var o = Options;
        var problems = new List<string>(2);
        var draining = _lastDecrease is { } ld && now - ld < o.DrainGrace && _prev != null;

        if (s.LatencyAvgMs is { } lat && double.IsFinite(lat) && lat >= 0)
        {
            AddLatency(now, lat);
            var baseMs = _latencyMin.First!.Value.Ms;
            var falling = draining && _prev!.LatencyAvgMs is { } pl && lat < pl;
            if (lat > baseMs + o.LatencyRiseMs && !falling)
                problems.Add($"opóźnienie {AbrFormat.Ms(lat)} (baza {AbrFormat.Ms(baseMs)})");
        }

        if (s.LatencyP95Ms is { } p95 && double.IsFinite(p95) && p95 > o.LatencyP95LimitMs
            && !(draining && _prev!.LatencyP95Ms is { } pp && p95 < pp))
            problems.Add($"p95 opóźnienia {AbrFormat.Ms(p95)}");

        if (s.RttMs >= 0 && s.MinRttMs >= 0 && s.RttMs > s.MinRttMs + o.RttRiseMs
            && !(draining && _prev!.RttMs >= 0 && s.RttMs < _prev.RttMs))
            problems.Add($"RTT {AbrFormat.Ms(s.RttMs)} (min {AbrFormat.Ms(s.MinRttMs)})");

        if (s.ReceiveQueueBytes > o.ReceiveQueueLimitBytes
            && !(draining && s.ReceiveQueueBytes < _prev!.ReceiveQueueBytes))
            problems.Add($"kolejka odbioru {s.ReceiveQueueBytes / 1024} kB");

        if (s.DecoderQueueDepth > o.DecoderQueueLimit)
            problems.Add($"kolejka dekodera {s.DecoderQueueDepth}");

        if (s.FramesDropped > o.DroppedFramesLimit)
            problems.Add($"zgubione klatki: {s.FramesDropped}");

        if (s.MissedPongs > o.MissedPongsLimit)
            problems.Add($"brak odpowiedzi na ping: {s.MissedPongs}");

        return problems;
    }

    /// <summary>Minimum w przesuwnym oknie (kolejka monotoniczna).</summary>
    private void AddLatency(TimeSpan now, double ms)
    {
        while (_latencyMin.Last is { } last && last.Value.Ms >= ms) _latencyMin.RemoveLast();
        _latencyMin.AddLast((now, ms));
        while (_latencyMin.First is { } first && now - first.Value.Time > Options.LatencyBaselineWindow)
            _latencyMin.RemoveFirst();
    }

    /// <summary>
    /// Drabinka trybów zastępczych dla kamery, BEZ celu, malejąco po PixelRate, najwyżej
    /// <see cref="MaxLadderRungs"/> szczebli. Kolejność: ten sam rozmiar przy 30 FPS (gdy cel ma więcej),
    /// mniejsze rozdzielczości (te same proporcje, gdy są; ≥ 480 linii, a 360 tylko gdy nic innego nie ma;
    /// każda co najwyżej 70% pikseli poprzedniej) przy min(FPS celu, 30), na końcu najmniejszy rozmiar przy 15–24 FPS.
    /// Np. 1920x1080@60 → 1920x1080@30 → 1280x720@30 → 960x540@30 → 854x480@24.
    /// </summary>
    public static IReadOnlyList<AbrMode> BuildLadder(CameraCaps camera, AbrMode target)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(target);
        var candidates = new List<AbrMode>();
        var fpsCap = Math.Min(target.Fps, LadderFpsCap);
        long targetPixels = (long)target.Width * target.Height;

        if (target.Fps > LadderFpsCap)
        {
            var avail = camera.FpsFor(target.Width, target.Height);
            var f = avail.Count > 0 ? StreamPresets.NearestFps(avail, LadderFpsCap) : LadderFpsCap;
            candidates.Add(new AbrMode(target.Width, target.Height, f));
        }

        var smaller = camera.Sizes
            .Where(s => s is { W: > 0 } && s.H >= MinLadderHeight && s.H < target.Height
                        && (long)s.W * s.H < targetPixels && s.Fps.Count > 0)
            .ToList();
        var same = smaller.Where(s => StreamPresets.SameAspect(s.W, s.H, target.Width, target.Height)).ToList();
        var pool = same.Count > 0 ? same : smaller;
        var preferred = pool.Where(s => s.H >= PreferredMinLadderHeight).ToList();
        if (preferred.Count > 0) pool = preferred;

        long lastPixels = targetPixels;
        foreach (var s in pool.OrderByDescending(s => (long)s.W * s.H).ThenBy(s => s.W))
        {
            long px = (long)s.W * s.H;
            if (px > lastPixels * LadderPixelStep) continue;
            candidates.Add(new AbrMode(s.W, s.H, StreamPresets.NearestFps(s.Fps, fpsCap)));
            lastPixels = px;
        }

        var low = pool.OrderBy(s => (long)s.W * s.H).FirstOrDefault();
        var (lw, lh) = low != null ? (low.W, low.H) : (target.Width, target.Height);
        var lowFpsList = low?.Fps ?? camera.FpsFor(target.Width, target.Height);
        var lowFps = lowFpsList.Where(f => f is >= LowFpsMin and <= LowFpsMax).DefaultIfEmpty(0).Max();
        if (lowFps > 0) candidates.Add(new AbrMode(lw, lh, lowFps));

        var ladder = new List<AbrMode>();
        long prev = target.PixelRate;
        foreach (var m in candidates)
        {
            if (m.PixelRate >= prev) continue;
            ladder.Add(m);
            prev = m.PixelRate;
        }
        if (ladder.Count > MaxLadderRungs)
            ladder = ladder.Take(MaxLadderRungs - 1).Append(ladder[^1]).ToList();
        return ladder;
    }
}
