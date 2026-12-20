using PhoneCam.Core.Adaptive;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Core.Tests;

public class AdaptiveBitrateTests
{
    private static readonly AbrMode Target1080p30 = new(1920, 1080, 30);

    internal static CameraCaps TypicalCamera() => new()
    {
        Id = "0",
        Sizes =
        {
            new SizeCaps { W = 1920, H = 1080, Fps = { 15, 24, 30, 60 } },
            new SizeCaps { W = 1280, H = 720, Fps = { 15, 24, 30, 60 } },
            new SizeCaps { W = 960, H = 540, Fps = { 24, 30 } },
            new SizeCaps { W = 854, H = 480, Fps = { 15, 24, 30 } },
            new SizeCaps { W = 640, H = 480, Fps = { 15, 24, 30 } },
            new SizeCaps { W = 640, H = 360, Fps = { 30 } },
            new SizeCaps { W = 320, H = 240, Fps = { 30 } },
        },
    };

    private static AbrSample Good(double t) => new()
    {
        Time = TimeSpan.FromSeconds(t),
        LatencyAvgMs = 100,
        LatencyP95Ms = 150,
        RttMs = 20,
        MinRttMs = 15,
        ConfiguredFps = 30,
        ReceivedFps = 30,
    };

    private static AbrSample Bad(double t) => Good(t) with { FramesDropped = 10 };

    private static AdaptiveBitrateController Create(int bitrate = 8_000_000, AbrMode? mode = null)
    {
        var target = mode ?? Target1080p30;
        var c = new AdaptiveBitrateController();
        c.Configure(bitrate, target, AdaptiveBitrateController.BuildLadder(TypicalCamera(), target));
        return c;
    }

    /// <summary>Podaje próbki co 1 s od <paramref name="from"/> do <paramref name="to"/> (wyłącznie) i zbiera decyzje.</summary>
    private static List<(double T, AbrDecision D)> Run(AdaptiveBitrateController c, double from, double to, Func<double, AbrSample> sample)
    {
        var list = new List<(double, AbrDecision)>();
        for (var t = from; t < to; t += 1)
            if (c.Update(sample(t)) is { } d) list.Add((t, d));
        return list;
    }

    [Fact]
    public void NotConfigured_IsIdleAndIgnoresSamples()
    {
        var c = new AdaptiveBitrateController();
        Assert.Equal(AbrState.Idle, c.State);
        Assert.Null(c.Update(Bad(0)));
        Assert.Null(c.Update(Bad(1)));
        Assert.Null(c.CurrentMode);
    }

    [Fact]
    public void Congestion_LowersBitrateMultiplicatively()
    {
        var c = Create();
        Assert.Empty(Run(c, 0, 5, Good));
        Assert.Equal(AbrState.Stable, c.State);
        Assert.Equal("Stabilnie – 8,0 Mb/s", c.StatusText);

        Assert.Null(c.Update(Bad(5)));
        var d = c.Update(Bad(6));
        Assert.NotNull(d);
        Assert.Equal(AbrDirection.Down, d!.Direction);
        Assert.Equal(5_600_000, d.Bitrate);
        Assert.Null(d.Mode);
        Assert.Contains("zgubione klatki", d.Reason);
        Assert.Equal(AbrState.Congested, c.State);
        Assert.StartsWith("Przeciążenie – obniżono do 5,6 Mb/s", c.StatusText);

        // Kolejna zła próbka przed upływem MinIntervalDown – bez zmian.
        Assert.Null(c.Update(Bad(7)));
        Assert.Equal(3_920_000, c.Update(Bad(8))!.Bitrate);
    }

    [Fact]
    public void LatencyAboveBaseline_IsCongestion()
    {
        var c = Create();
        Run(c, 0, 10, Good);
        Assert.Equal(100, c.LatencyBaselineMs);
        Assert.Null(c.Update(Good(10) with { LatencyAvgMs = 400, LatencyP95Ms = 300 }));
        var d = c.Update(Good(11) with { LatencyAvgMs = 420, LatencyP95Ms = 300 });
        Assert.NotNull(d);
        Assert.Contains("opóźnienie", d!.Reason);
    }

    [Fact]
    public void SingleSpike_IsIgnored()
    {
        var c = Create();
        var decisions = Run(c, 0, 120, t => t % 10 == 5 ? Bad(t) with { MissedPongs = 2, ReceiveQueueBytes = 1_000_000 } : Good(t));
        Assert.Empty(decisions);
        Assert.Equal(8_000_000, c.CurrentBitrate);
        Assert.Equal(AbrState.Stable, c.State);
    }

    [Fact]
    public void MissingLatency_IsNotCongestion()
    {
        var c = Create();
        var decisions = Run(c, 0, 60, t => Good(t) with { LatencyAvgMs = null, LatencyP95Ms = null, RttMs = -1, MinRttMs = -1 });
        Assert.Empty(decisions);
        Assert.Null(c.LatencyBaselineMs);
        Assert.Equal(AbrState.Stable, c.State);
    }

    [Fact]
    public void SustainedCongestion_LowersToModeFloor_ThenChangesMode_ThenAbsoluteMinimum()
    {
        var c = Create();
        var decisions = Run(c, 0, 300, Bad);

        var firstMode = decisions.FindIndex(x => x.D.Mode != null);
        Assert.True(firstMode > 1, "zmiana trybu powinna nastąpić dopiero po kilku obniżeniach bitrate");
        // Przed zmianą trybu: same obniżenia bitrate, ściśle malejąco, ostatnie do minimum trybu.
        var before = decisions.Take(firstMode).Select(x => x.D).ToList();
        Assert.All(before, d => Assert.Null(d.Mode));
        Assert.True(before.Zip(before.Skip(1)).All(p => p.Second.Bitrate < p.First.Bitrate));
        Assert.Equal(c.ModeFloor(Target1080p30), before[^1].Bitrate);

        var modeDecision = decisions[firstMode].D;
        Assert.Equal(new AbrMode(1280, 720, 30), modeDecision.Mode);
        Assert.Equal(AbrDirection.Down, modeDecision.Direction);

        // Na końcu: ostatni szczebel drabinki i bezwzględne minimum, bez dalszych decyzji.
        Assert.Equal(c.Ladder[^1], c.CurrentMode);
        Assert.Equal(c.Options.MinBitrate, c.CurrentBitrate);
        Assert.All(decisions, x => Assert.Equal(AbrDirection.Down, x.D.Direction));
        Assert.Empty(Run(c, 300, 330, Bad));
        Assert.Contains("(minimum)", c.StatusText);

        // Odstępy: po zmianie trybu okres ochronny, zwykłe obniżenia nie częściej niż MinIntervalDown.
        for (var i = 1; i < decisions.Count; i++)
        {
            var gap = decisions[i].T - decisions[i - 1].T;
            var minGap = decisions[i - 1].D.Mode != null ? c.Options.ModeChangeGuard.TotalSeconds : c.Options.MinIntervalDown.TotalSeconds;
            Assert.True(gap >= minGap, $"odstęp {gap} s < {minGap} s");
        }
    }

    [Fact]
    public void SustainedCongestion_WithoutModeChanges_StopsAtMinBitrate()
    {
        var c = Create();
        c.AllowModeChanges = false;
        var decisions = Run(c, 0, 300, Bad);
        Assert.NotEmpty(decisions);
        Assert.All(decisions, x => Assert.Null(x.D.Mode));
        Assert.Equal(Target1080p30, c.CurrentMode);
        Assert.Equal(c.Options.MinBitrate, c.CurrentBitrate);
    }

    [Fact]
    public void Recovery_IsSlowAdditive_AndNeverAboveTarget()
    {
        var c = Create();
        var down = Run(c, 0, 10, Bad);
        Assert.NotEmpty(down);
        var low = c.CurrentBitrate;
        Assert.True(low < 8_000_000);

        var up = Run(c, 10, 400, Good);
        Assert.NotEmpty(up);
        Assert.All(up, x => Assert.Equal(AbrDirection.Up, x.D.Direction));
        Assert.All(up, x => Assert.True(x.D.Bitrate <= 8_000_000));
        // Pierwszy wzrost dopiero po StableBeforeUp stabilności.
        Assert.True(up[0].T - 10 >= c.Options.StableBeforeUp.TotalSeconds);
        // Wzrost addytywny: krok nie większy niż IncreaseStepFraction celu.
        var prev = low;
        foreach (var (_, d) in up)
        {
            Assert.True(d.Bitrate - prev <= 640_000, $"krok {d.Bitrate - prev}");
            prev = d.Bitrate;
        }
        Assert.Equal(8_000_000, c.CurrentBitrate);
        Assert.Equal(AbrState.Stable, c.State);
        Assert.Empty(Run(c, 400, 500, Good));
    }

    [Fact]
    public void Recovery_AfterModeChange_ReturnsToTargetModeAfterLongStability()
    {
        var c = Create();
        Run(c, 0, 60, Bad);
        Assert.NotEqual(Target1080p30, c.CurrentMode);

        var up = Run(c, 60, 1200, Good);
        var modeUps = up.Where(x => x.D.Mode != null).ToList();
        Assert.NotEmpty(modeUps);
        Assert.All(modeUps, x => Assert.Equal(AbrDirection.Up, x.D.Direction));
        // Powrót trybu nigdy szybciej niż StableBeforeModeUp od poprzedniej zmiany trybu / początku stabilności.
        var lastModeChange = 60.0;
        foreach (var (t, _) in modeUps)
        {
            Assert.True(t - lastModeChange >= c.Options.StableBeforeModeUp.TotalSeconds);
            lastModeChange = t;
        }
        Assert.Equal(Target1080p30, c.CurrentMode);
        Assert.Equal(8_000_000, c.CurrentBitrate);
        Assert.All(up, x => Assert.True(x.D.Bitrate <= 8_000_000));
    }

    [Fact]
    public void Oscillation_IsDamped_WithGrowingBackoff()
    {
        const int capacity = 6_000_000;
        var c = Create();
        var decisions = Run(c, 0, 900, t => c.CurrentBitrate > capacity ? Bad(t) : Good(t));

        Assert.True(decisions.Count <= 30, $"za dużo zmian: {decisions.Count}");
        Assert.All(decisions, x => Assert.Null(x.D.Mode));
        Assert.Equal(c.Options.MaxStableBeforeUp, c.RequiredStableBeforeUp);
        Assert.NotNull(c.SafeCeiling);
        Assert.True(c.SafeCeiling <= capacity);
        // Z czasem coraz rzadziej: druga połowa ma mniej zmian niż pierwsza.
        var firstHalf = decisions.Count(x => x.T < 450);
        var secondHalf = decisions.Count(x => x.T >= 450);
        Assert.True(secondHalf < firstHalf, $"{firstHalf} vs {secondHalf}");
        // Po nieudanej próbie powrót do bezpiecznego pułapu, a nie głębokie cięcie.
        Assert.Contains(decisions, x => x.D.Reason.StartsWith("Nieudana próba zwiększenia"));
        Assert.True(c.CurrentBitrate >= 5_000_000);
    }

    [Fact]
    public void BackoffRelaxes_WhenNetworkImproves()
    {
        const int capacity = 6_000_000;
        var c = Create();
        Run(c, 0, 600, t => c.CurrentBitrate > capacity ? Bad(t) : Good(t));
        Assert.True(c.RequiredStableBeforeUp > c.Options.StableBeforeUp);

        // Sieć się poprawia – brak ograniczenia.
        Run(c, 600, 1500, Good);
        Assert.Equal(8_000_000, c.CurrentBitrate);
        Assert.True(c.RequiredStableBeforeUp < c.Options.MaxStableBeforeUp);
    }

    [Fact]
    public void DrainingQueue_AfterDecrease_DoesNotCauseExtraDecreases()
    {
        var c = Create();
        Run(c, 0, 10, Good);
        Assert.Null(c.Update(Good(10) with { LatencyAvgMs = 900 }));
        Assert.Equal(5_600_000, c.Update(Good(11) with { LatencyAvgMs = 1000 })!.Bitrate);
        // Opóźnienie opada (kolejka się opróżnia) – mimo że wciąż ponad bazą, nie obniżamy dalej.
        var decisions = Run(c, 12, 16, t => Good(t) with { LatencyAvgMs = 1000 - (t - 11) * 180 });
        Assert.Empty(decisions);
        Assert.Equal(5_600_000, c.CurrentBitrate);
    }

    [Fact]
    public void Configure_WithNewTarget_ResetsState()
    {
        var c = Create();
        Run(c, 0, 60, Bad);
        Assert.NotEqual(8_000_000, c.CurrentBitrate);

        var target = new AbrMode(1280, 720, 30);
        c.Configure(4_000_000, target, new[] { new AbrMode(1920, 1080, 30), target, new AbrMode(854, 480, 30), new AbrMode(960, 540, 30), new AbrMode(854, 480, 30) });
        Assert.Equal(4_000_000, c.TargetBitrate);
        Assert.Equal(4_000_000, c.CurrentBitrate);
        Assert.Equal(target, c.TargetMode);
        Assert.Equal(target, c.CurrentMode);
        Assert.Equal(AbrState.Stable, c.State);
        Assert.Equal(new[] { new AbrMode(960, 540, 30), new AbrMode(854, 480, 30) }, c.Ladder);
        Assert.Null(c.SafeCeiling);

        // Po rekonfiguracji wzrost nigdy nie przekracza nowego celu.
        Run(c, 100, 104, Bad);
        Assert.All(Run(c, 104, 400, Good), x => Assert.True(x.D.Bitrate <= 4_000_000));
        Assert.Equal(4_000_000, c.CurrentBitrate);
    }

    [Fact]
    public void Reset_ReturnsToTarget()
    {
        var c = Create();
        Run(c, 0, 60, Bad);
        c.Reset();
        Assert.Equal(8_000_000, c.CurrentBitrate);
        Assert.Equal(Target1080p30, c.CurrentMode);
        Assert.Equal(AbrState.Stable, c.State);
    }

    [Fact]
    public void BuildLadder_1080p60_TypicalCamera()
    {
        var ladder = AdaptiveBitrateController.BuildLadder(TypicalCamera(), new AbrMode(1920, 1080, 60));
        Assert.Equal(new[]
        {
            new AbrMode(1920, 1080, 30),
            new AbrMode(1280, 720, 30),
            new AbrMode(960, 540, 30),
            new AbrMode(854, 480, 24),
        }, ladder);
    }

    [Fact]
    public void BuildLadder_720p30()
    {
        var ladder = AdaptiveBitrateController.BuildLadder(TypicalCamera(), new AbrMode(1280, 720, 30));
        Assert.Equal(new[] { new AbrMode(960, 540, 30), new AbrMode(854, 480, 24) }, ladder);
    }

    [Fact]
    public void BuildLadder_OtherAspect_NoTinySizes()
    {
        var cam = new CameraCaps
        {
            Sizes =
            {
                new SizeCaps { W = 1920, H = 1080, Fps = { 30 } },
                new SizeCaps { W = 1280, H = 960, Fps = { 30 } },
                new SizeCaps { W = 640, H = 480, Fps = { 15, 30 } },
                new SizeCaps { W = 320, H = 240, Fps = { 15, 30 } },
            },
        };
        var ladder = AdaptiveBitrateController.BuildLadder(cam, Target1080p30);
        Assert.Equal(new[] { new AbrMode(1280, 960, 30), new AbrMode(640, 480, 30), new AbrMode(640, 480, 15) }, ladder);
        Assert.All(ladder, m => Assert.True(m.Height >= AdaptiveBitrateController.MinLadderHeight));
    }

    [Fact]
    public void BuildLadder_4k_IsLimitedToFiveRungs()
    {
        var cam = new CameraCaps
        {
            Sizes =
            {
                new SizeCaps { W = 3840, H = 2160, Fps = { 30, 60 } },
                new SizeCaps { W = 2560, H = 1440, Fps = { 30, 60 } },
                new SizeCaps { W = 1920, H = 1080, Fps = { 30, 60 } },
                new SizeCaps { W = 1280, H = 720, Fps = { 30, 60 } },
                new SizeCaps { W = 960, H = 540, Fps = { 30 } },
                new SizeCaps { W = 854, H = 480, Fps = { 24, 30 } },
            },
        };
        var ladder = AdaptiveBitrateController.BuildLadder(cam, new AbrMode(3840, 2160, 60));
        Assert.Equal(AdaptiveBitrateController.MaxLadderRungs, ladder.Count);
        Assert.Equal(new AbrMode(3840, 2160, 30), ladder[0]);
        Assert.Equal(new AbrMode(854, 480, 24), ladder[^1]);
        Assert.True(ladder.Zip(ladder.Skip(1)).All(p => p.Second.PixelRate < p.First.PixelRate));
    }

    [Fact]
    public void BuildLadder_LowTarget()
    {
        // 360p dopuszczalne tylko, gdy poniżej celu nie ma nic ≥ 480 linii.
        Assert.Equal(new[] { new AbrMode(640, 360, 30) },
            AdaptiveBitrateController.BuildLadder(TypicalCamera(), new AbrMode(854, 480, 24)));

        var cam = TypicalCamera();
        cam.Sizes.RemoveAll(s => s.H < 480);
        Assert.Empty(AdaptiveBitrateController.BuildLadder(cam, new AbrMode(854, 480, 24)));
        Assert.Equal(new[] { new AbrMode(854, 480, 24) },
            AdaptiveBitrateController.BuildLadder(cam, new AbrMode(854, 480, 30)));
    }

    [Fact]
    public void AbrMode_Basics()
    {
        var m = new AbrMode(1280, 720, 30);
        Assert.Equal(1280L * 720 * 30, m.PixelRate);
        Assert.Equal("1280x720@30", m.ToString());
    }
}
