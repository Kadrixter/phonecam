using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>Enkodery dostępne na tej maszynie (sprawdzone przy starcie przez próbne otwarcie).</summary>
internal sealed record EncoderSupport(string? H264, string? H265, string? H265Main10);

/// <summary>Capabilities udawanego telefonu: trzy kamery o różnych możliwościach, kodeki wg sprzętu PC.</summary>
internal static class FakeCapabilities
{
    /// <summary>Próbne otwarcie enkoderów (640x480) – co da się kodować na tym PC.</summary>
    public static EncoderSupport ProbeEncoders(List<string> log)
    {
        string? Probe(VideoCodec codec, bool tenBit)
        {
            using var enc = TestPatternEncoder.TryCreate(codec, 640, 480, 30, 2_000_000, 30, tenBit, log);
            return enc?.Name;
        }
        return new EncoderSupport(Probe(VideoCodec.H264, false), Probe(VideoCodec.H265, false), Probe(VideoCodec.H265, true));
    }

    public static Capabilities Build(EncoderSupport enc)
    {
        bool hdr = enc.H265Main10 != null;
        var caps = new Capabilities
        {
            Cameras =
            {
                new CameraCaps
                {
                    Id = "0", LogicalId = "0", PhysicalId = null, Facing = "back", Lens = "wide", Label = "Tył – szeroki",
                    FocalLengthMm = 6.9, SensorOrientation = 90,
                    Sizes =
                    {
                        new SizeCaps { W = 1920, H = 1080, Fps = { 15, 24, 30, 60 } },
                        new SizeCaps { W = 1280, H = 720, Fps = { 15, 24, 30, 60, 120 } },
                        new SizeCaps { W = 854, H = 480, Fps = { 15, 24, 30 } },
                        new SizeCaps { W = 640, H = 480, Fps = { 15, 24, 30 } },
                    },
                    FpsRanges = { new[] { 15, 30 }, new[] { 30, 30 }, new[] { 60, 60 }, new[] { 120, 120 } },
                    Zoom = new ZoomRange { Min = 1.0, Max = 10.0 },
                    AfModes = { AfModes.Auto, AfModes.Continuous, AfModes.Manual },
                    MinFocusDistance = 10.0,
                    ManualSensor = true, IsoRange = new[] { 50, 3200 }, ExposureNsRange = new long[] { 10_000, 500_000_000 },
                    EvRange = new[] { -2.0, 2.0 }, EvStep = 0.1667,
                    AwbModes = { "auto", "daylight", "cloudy", "incandescent", "fluorescent", "shade" },
                    Ois = true, Eis = true, Flash = true,
                    Hdr = hdr, NightExtension = false, NightScene = true,
                },
                new CameraCaps
                {
                    Id = "0:2", LogicalId = "0", PhysicalId = "2", Facing = "back", Lens = "ultrawide", Label = "Tył – ultrawide",
                    FocalLengthMm = 2.2, SensorOrientation = 90,
                    Sizes =
                    {
                        new SizeCaps { W = 1920, H = 1080, Fps = { 15, 24, 30 } },
                        new SizeCaps { W = 1280, H = 720, Fps = { 15, 24, 30, 60 } },
                        new SizeCaps { W = 640, H = 480, Fps = { 15, 24, 30 } },
                    },
                    FpsRanges = { new[] { 15, 30 }, new[] { 30, 30 }, new[] { 60, 60 } },
                    Zoom = new ZoomRange { Min = 1.0, Max = 2.0 },
                    AfModes = { AfModes.Auto },
                    MinFocusDistance = 0,
                    ManualSensor = false,
                    EvRange = new[] { -2.0, 2.0 }, EvStep = 0.3333,
                    AwbModes = { "auto", "daylight", "cloudy", "shade" },
                    Ois = false, Eis = true, Flash = true,
                    Hdr = false, NightExtension = true, NightScene = true,
                },
                new CameraCaps
                {
                    Id = "1", LogicalId = "1", PhysicalId = null, Facing = "front", Lens = "wide", Label = "Przód",
                    FocalLengthMm = 3.1, SensorOrientation = 270,
                    Sizes =
                    {
                        new SizeCaps { W = 1920, H = 1080, Fps = { 15, 24, 30 } },
                        new SizeCaps { W = 1280, H = 720, Fps = { 15, 24, 30 } },
                        new SizeCaps { W = 854, H = 480, Fps = { 15, 24, 30 } },
                        new SizeCaps { W = 640, H = 480, Fps = { 15, 24, 30 } },
                    },
                    FpsRanges = { new[] { 15, 30 }, new[] { 30, 30 } },
                    Zoom = new ZoomRange { Min = 1.0, Max = 4.0 },
                    AfModes = { AfModes.Auto, AfModes.Continuous },
                    MinFocusDistance = 0,
                    ManualSensor = false,
                    EvRange = new[] { -2.0, 2.0 }, EvStep = 0.5,
                    AwbModes = { "auto", "daylight" },
                    Ois = false, Eis = true, Flash = false,
                    Hdr = false, NightExtension = false, NightScene = false,
                },
            },
            Audio = new AudioCaps { Available = false, Codecs = { } },
            Features = new FeatureCaps { ScreenOff = true, Thermal = true, BatterySaver = true, TapFocus = true },
        };
        if (enc.H264 != null)
            caps.Codecs.Add(new CodecCaps { Name = Codecs.H264, MaxW = 3840, MaxH = 2160, Hw = true });
        if (enc.H265 != null)
            caps.Codecs.Add(new CodecCaps { Name = Codecs.H265, MaxW = 3840, MaxH = 2160, Hw = true, Main10 = enc.H265Main10 != null });
        return caps;
    }

    /// <summary>Krótki opis do konsoli.</summary>
    public static IEnumerable<string> Describe(Capabilities caps)
    {
        foreach (var c in caps.Cameras)
        {
            var sizes = string.Join(", ", c.Sizes.Select(s => $"{s.W}x{s.H}[{string.Join(",", s.Fps)}]"));
            var extra = new List<string>();
            if (c.Flash) extra.Add("latarka");
            if (c.Ois) extra.Add("OIS");
            if (c.ManualSensor) extra.Add("ręczna ekspozycja");
            if (c.Hdr) extra.Add("HDR");
            if (c.NightScene || c.NightExtension) extra.Add("tryb nocny");
            yield return $"  kamera \"{c.Id}\" {c.Label}: {sizes}" + (extra.Count > 0 ? $" ({string.Join(", ", extra)})" : "");
        }
        yield return "  kodeki: " + string.Join(", ", caps.Codecs.Select(c => c.Name + (c.Main10 ? " (Main10)" : "")));
    }
}
