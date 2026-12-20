namespace PhoneCam.Core.Adaptive;

/// <summary>
/// Adaptacyjny bitrate: AIMD z histerezą. Klasa czysta i deterministyczna – bez timerów i wątków,
/// czas pochodzi z próbek (<see cref="AbrSample.Time"/>). Nie jest bezpieczna wątkowo: wołać z jednego wątku.
/// <para>
/// Przeciążenie (kilka kolejnych złych próbek) obniża bitrate mnożnikowo do minimum trybu; dopiero gdy dalej
/// źle, w ostateczności schodzi o szczebel drabinki trybów (rozdzielczość/FPS), skalując bitrate proporcjonalnie.
/// Po długiej stabilności bitrate rośnie addytywnie, nigdy powyżej sufitu trybu (dla trybu docelowego – celu
/// użytkownika); powrót do wyższego trybu po bardzo długiej stabilności, gdy bitrate jest blisko sufitu.
/// Przeciążenie tuż po wzroście = nieudana próba: powrót do poprzedniego poziomu, zapamiętanie bezpiecznego
/// pułapu i podwojenie wymaganego czasu stabilności przed kolejną próbą (backoff).
/// </para>
/// </summary>
public sealed partial class AdaptiveBitrateController
{
    private sealed record Probe(TimeSpan Time, int BitrateBefore, int ModeIndexBefore, bool ModeUp, bool AboveSafe);

    private readonly List<AbrMode> _ladder = new();
    private readonly LinkedList<(TimeSpan Time, double Ms)> _latencyMin = new();
    private int _targetBitrate;
    private AbrMode? _targetMode;
    private int _bitrate;
    /// <summary>-1 = tryb docelowy, 0.. = indeks w drabince.</summary>
    private int _modeIndex = -1;
    private int _badStreak;
    private TimeSpan? _stableSince, _lastChange, _lastDecrease, _lastModeChange;
    private TimeSpan _upStable, _modeUpStable;
    private int? _safeCeiling;
    private Probe? _probe;
    private AbrSample? _prev;

    public AdaptiveBitrateController(AbrOptions? options = null)
    {
        Options = options ?? new AbrOptions();
        _upStable = Options.StableBeforeUp;
        _modeUpStable = Options.StableBeforeModeUp;
    }

    public AbrOptions Options { get; }

    /// <summary>Czy wolno schodzić z rozdzielczością/FPS. Powrót w górę do celu jest dozwolony zawsze.</summary>
    public bool AllowModeChanges { get; set; } = true;

    public int TargetBitrate => _targetBitrate;
    public AbrMode? TargetMode => _targetMode;
    public int CurrentBitrate => _bitrate;
    public AbrMode? CurrentMode => _targetMode is null ? null : _modeIndex < 0 ? _targetMode : _ladder[_modeIndex];

    /// <summary>Drabinka trybów zastępczych (bez celu), malejąco po <see cref="AbrMode.PixelRate"/>.</summary>
    public IReadOnlyList<AbrMode> Ladder => _ladder;

    /// <summary>Bitrate, przy którym ostatnio było stabilnie po nieudanej próbie wzrostu (null = brak).</summary>
    public int? SafeCeiling => _safeCeiling;

    /// <summary>Bieżący wymagany czas stabilności przed wzrostem powyżej bezpiecznego pułapu (rośnie przy oscylacjach).</summary>
    public TimeSpan RequiredStableBeforeUp => _upStable;

    /// <summary>Bieżący wymagany czas stabilności przed powrotem do wyższego trybu.</summary>
    public TimeSpan RequiredStableBeforeModeUp => _modeUpStable;

    /// <summary>Bazowa (minimalna w oknie) latencja end-to-end albo null, gdy brak pomiarów.</summary>
    public double? LatencyBaselineMs => _latencyMin.First?.Value.Ms;

    public AbrState State =>
        _targetMode is null ? AbrState.Idle
        : _badStreak >= Options.CongestedSamplesToAct ? AbrState.Congested
        : _modeIndex < 0 && _bitrate >= _targetBitrate ? AbrState.Stable
        : AbrState.Recovering;

    /// <summary>Krótki opis po polsku do UI.</summary>
    public string StatusText
    {
        get
        {
            if (_targetMode is null) return "Adaptacja nieaktywna";
            var suffix = _modeIndex >= 0 ? $", {CurrentMode}" : "";
            var rate = AbrFormat.Mbps(_bitrate);
            return State switch
            {
                AbrState.Congested when _modeIndex < 0 && _bitrate >= _targetBitrate => $"Przeciążenie – {rate}",
                AbrState.Congested when IsAtAbsoluteMinimum => $"Przeciążenie – {rate} (minimum){suffix}",
                AbrState.Congested => $"Przeciążenie – obniżono do {rate}{suffix}",
                AbrState.Recovering => $"Odzyskiwanie – {rate} z {AbrFormat.Mbps(_targetBitrate)}{suffix}",
                _ => $"Stabilnie – {rate}",
            };
        }
    }

    private bool IsAtAbsoluteMinimum =>
        _bitrate <= Options.MinBitrate && (!AllowModeChanges || _modeIndex + 1 >= _ladder.Count);

    /// <summary>
    /// Ustawia cel użytkownika i drabinkę trybów zastępczych. Drabinka NIE zawiera celu: elementy o
    /// PixelRate ≥ celu (w tym sam cel na początku) są pomijane, reszta sortowana malejąco i bez duplikatów.
    /// Resetuje stan do celu.
    /// </summary>
    public void Configure(int targetBitrate, AbrMode targetMode, IReadOnlyList<AbrMode> ladder)
    {
        ArgumentNullException.ThrowIfNull(targetMode);
        if (targetBitrate <= 0) throw new ArgumentOutOfRangeException(nameof(targetBitrate), "Bitrate musi być dodatni.");
        if (targetMode.Width <= 0 || targetMode.Height <= 0 || targetMode.Fps <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetMode), "Tryb musi mieć dodatnie wymiary i FPS.");

        _targetBitrate = targetBitrate;
        _targetMode = targetMode;
        _ladder.Clear();
        if (ladder != null)
        {
            _ladder.AddRange(ladder
                .Where(m => m is { Width: > 0, Height: > 0, Fps: > 0 } && m.PixelRate < targetMode.PixelRate)
                .Distinct()
                .OrderByDescending(m => m.PixelRate));
        }
        Reset();
    }

    /// <summary>Powrót do celu i wyczyszczenie historii (np. nowa sesja).</summary>
    public void Reset()
    {
        _bitrate = _targetBitrate;
        _modeIndex = -1;
        _badStreak = 0;
        _stableSince = _lastChange = _lastDecrease = _lastModeChange = null;
        _upStable = Options.StableBeforeUp;
        _modeUpStable = Options.StableBeforeModeUp;
        _safeCeiling = null;
        _probe = null;
        _prev = null;
        _latencyMin.Clear();
    }

    /// <summary>Przetwarza próbkę. Zwraca decyzję albo null (bez zmian).</summary>
    public AbrDecision? Update(AbrSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (_targetMode is null) return null;
        var now = sample.Time;

        // Okres ochronny po zmianie trybu: telefon rekonfiguruje kamerę i enkoder, próbki są niemiarodajne.
        if (_lastModeChange is { } mc && now - mc < Options.ModeChangeGuard) return null;

        var problems = Detect(sample, now);
        _prev = sample;
        var bad = problems.Count > 0;
        if (bad)
        {
            _badStreak++;
            _stableSince = null;
        }
        else
        {
            _badStreak = 0;
            _stableSince ??= now;
        }

        ExpireProbe(now, bad);

        if (bad)
            return _badStreak >= Options.CongestedSamplesToAct ? TryDecrease(now, string.Join("; ", problems)) : null;
        return TryIncrease(now);
    }

    private TimeSpan ProbeWindow(Probe p) =>
        p.ModeUp ? Options.OscillationWindow + Options.ModeChangeGuard : Options.OscillationWindow;

    /// <summary>Próba wzrostu przetrwała okno oscylacji – uznajemy ją za udaną i łagodzimy backoff.</summary>
    private void ExpireProbe(TimeSpan now, bool bad)
    {
        if (_probe is not { } p || now - p.Time <= ProbeWindow(p)) return;
        _probe = null;
        if (bad) return;
        if (p.ModeUp)
        {
            _modeUpStable = Max(Options.StableBeforeModeUp, _modeUpStable / 2);
        }
        else if (p.AboveSafe)
        {
            _upStable = Max(Options.StableBeforeUp, _upStable / 2);
            if (_safeCeiling.HasValue) _safeCeiling = Math.Max(_safeCeiling.Value, _bitrate);
        }
    }

    private AbrDecision? TryDecrease(TimeSpan now, string why)
    {
        if (_lastDecrease is { } ld && now - ld < Options.MinIntervalDown) return null;
        var mode = CurrentMode!;

        if (_probe is { } p && now - p.Time <= ProbeWindow(p))
        {
            _probe = null;
            if (p.ModeUp)
            {
                _modeUpStable = Min(Options.MaxStableBeforeModeUp, _modeUpStable * 2);
                var back = ModeAt(p.ModeIndexBefore);
                var br = ClampToMode(p.BitrateBefore, back);
                return ApplyMode(p.ModeIndexBefore, br, AbrDirection.Down, now,
                    $"Nieudany powrót do trybu {mode} ({why}) – z powrotem {back}, {AbrFormat.Mbps(br)}; " +
                    $"następna próba po {Secs(_modeUpStable)} s stabilności");
            }
            _upStable = Min(Options.MaxStableBeforeUp, _upStable * 2);
            _safeCeiling = p.BitrateBefore;
            if (p.BitrateBefore < _bitrate)
            {
                return ApplyBitrate(p.BitrateBefore, AbrDirection.Down, now,
                    $"Nieudana próba zwiększenia ({why}) – powrót do {AbrFormat.Mbps(p.BitrateBefore)}; " +
                    $"następna próba po {Secs(_upStable)} s stabilności");
            }
        }
        _probe = null;

        var canModeDown = AllowModeChanges && _modeIndex + 1 < _ladder.Count;
        var floor = canModeDown ? ModeFloor(mode) : Options.MinBitrate;
        var proposed = Math.Max(floor, RoundBitrate(_bitrate * Options.DecreaseFactor));
        if (proposed < _bitrate)
        {
            return ApplyBitrate(proposed, AbrDirection.Down, now,
                $"Przeciążenie ({why}) – bitrate {AbrFormat.Mbps(_bitrate)} → {AbrFormat.Mbps(proposed)}");
        }
        if (!canModeDown) return null;

        var nextIndex = _modeIndex + 1;
        var next = _ladder[nextIndex];
        var scaled = RoundBitrate(_bitrate * (double)next.PixelRate / mode.PixelRate);
        var bitrate = ClampToMode(scaled, next);
        return ApplyMode(nextIndex, bitrate, AbrDirection.Down, now,
            $"Przeciążenie przy minimalnym bitrate ({why}) – zmiana trybu {mode} → {next}, {AbrFormat.Mbps(bitrate)}");
    }

    private AbrDecision? TryIncrease(TimeSpan now)
    {
        if (_stableSince is not { } since) return null;
        if (_lastChange is { } lc && now - lc < Options.MinIntervalUp) return null;
        var stable = now - since;
        var mode = CurrentMode!;
        var ceiling = ModeCeiling(mode);

        if (_modeIndex >= 0 && _bitrate >= ceiling * Options.ModeUpThreshold && stable >= _modeUpStable
            && (_lastModeChange is not { } lm || now - lm >= _modeUpStable))
        {
            var upIndex = _modeIndex - 1;
            var up = ModeAt(upIndex);
            var br = ClampToMode(_bitrate, up);
            _probe = new Probe(now, _bitrate, _modeIndex, ModeUp: true, AboveSafe: true);
            return ApplyMode(upIndex, br, AbrDirection.Up, now,
                $"Stabilnie od {Secs(stable)} s – powrót do trybu {up}, {AbrFormat.Mbps(br)}");
        }

        if (_bitrate >= ceiling) return null;
        var belowSafe = _safeCeiling is { } s && _bitrate < s;
        var required = belowSafe ? Options.StableBeforeUp : Max(_upStable, Options.StableBeforeUp);
        if (stable < required) return null;

        var step = Math.Max(Options.MinIncreaseStep, RoundBitrate(ceiling * Options.IncreaseStepFraction));
        var nextRate = Math.Min(ceiling, _bitrate + step);
        if (belowSafe) nextRate = Math.Min(nextRate, _safeCeiling!.Value);
        if (nextRate <= _bitrate) return null;

        _probe = new Probe(now, _bitrate, _modeIndex, ModeUp: false, AboveSafe: !belowSafe);
        return ApplyBitrate(nextRate, AbrDirection.Up, now,
            $"Stabilnie od {Secs(stable)} s – bitrate {AbrFormat.Mbps(_bitrate)} → {AbrFormat.Mbps(nextRate)}");
    }

    private AbrDecision ApplyBitrate(int bitrate, AbrDirection dir, TimeSpan now, string reason)
    {
        _bitrate = bitrate;
        _lastChange = now;
        if (dir == AbrDirection.Down) _lastDecrease = now;
        return new AbrDecision(bitrate, null, dir, reason);
    }

    private AbrDecision ApplyMode(int index, int bitrate, AbrDirection dir, TimeSpan now, string reason)
    {
        _modeIndex = index;
        _bitrate = bitrate;
        _lastChange = now;
        _lastModeChange = now;
        if (dir == AbrDirection.Down) _lastDecrease = now;
        _stableSince = null;
        _badStreak = 0;
        _safeCeiling = null;
        _prev = null;
        _latencyMin.Clear();
        return new AbrDecision(bitrate, CurrentMode, dir, reason);
    }

    private AbrMode ModeAt(int index) => index < 0 ? _targetMode! : _ladder[index];

    /// <summary>Sufit trybu: cel użytkownika dla trybu docelowego, dla niższych – cel skalowany liczbą pikseli/s.</summary>
    internal int ModeCeiling(AbrMode mode)
    {
        if (mode == _targetMode || _targetMode is null) return _targetBitrate;
        var scaled = RoundBitrate(_targetBitrate * (double)mode.PixelRate / _targetMode.PixelRate);
        return Math.Min(_targetBitrate, Math.Max(Options.MinBitrate, scaled));
    }

    /// <summary>Minimum trybu: MinBitsPerPixel·PixelRate, ograniczone do [MinBitrate, MaxModeFloorFraction·sufit].</summary>
    internal int ModeFloor(AbrMode mode)
    {
        var ceiling = ModeCeiling(mode);
        var byPixels = RoundBitrate(mode.PixelRate * Options.MinBitsPerPixel);
        var cap = RoundBitrate(ceiling * Options.MaxModeFloorFraction);
        return Math.Min(ceiling, Math.Max(Options.MinBitrate, Math.Min(byPixels, cap)));
    }

    private int ClampToMode(int bitrate, AbrMode mode) =>
        Math.Min(ModeCeiling(mode), Math.Max(ModeFloor(mode), bitrate));

    private static int RoundBitrate(double v) =>
        (int)Math.Clamp(Math.Round(v / 10_000.0) * 10_000.0, 10_000.0, int.MaxValue);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static string Secs(TimeSpan t) => ((int)Math.Round(t.TotalSeconds)).ToString();
}
