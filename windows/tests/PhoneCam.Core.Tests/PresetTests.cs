using PhoneCam.Core.Settings;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Core.Tests;

public class PresetTests
{
    private static CameraCaps Camera(params (int W, int H, int[] Fps)[] sizes)
    {
        var cam = new CameraCaps { Id = "0" };
        foreach (var (w, h, fps) in sizes) cam.Sizes.Add(new SizeCaps { W = w, H = h, Fps = fps.ToList() });
        return cam;
    }

    [Fact]
    public void BuiltIn_Presets()
    {
        Assert.Equal(3, StreamPresets.BuiltIn.Count);
        Assert.All(StreamPresets.BuiltIn, p => Assert.True(p.IsBuiltIn));
        Assert.Equal(new StreamPreset("Spotkanie 720p30", 1280, 720, 30, 3_000_000, null, true), StreamPresets.BuiltIn[0]);
        Assert.Equal(new StreamPreset("Stream 1080p60", 1920, 1080, 60, 12_000_000, null, true), StreamPresets.BuiltIn[1]);
        Assert.Equal(new StreamPreset("Słabe Wi-Fi", 854, 480, 24, 1_500_000, null, true), StreamPresets.BuiltIn[2]);
    }

    [Fact]
    public void Resolve_WithoutCamera_ReturnsPresetValues()
    {
        var p = StreamPresets.Resolve(StreamPresets.Stream1080p60, null, null);
        Assert.Equal(new StreamParams { Width = 1920, Height = 1080, Fps = 60, Bitrate = 12_000_000 }, p);
        Assert.Null(p.Codec);
    }

    [Fact]
    public void Resolve_ExactMatch_KeepsValues()
    {
        var cam = AdaptiveBitrateTests.TypicalCamera();
        var p = StreamPresets.Resolve(StreamPresets.Meeting720p30, cam, null);
        Assert.Equal(new StreamParams { Width = 1280, Height = 720, Fps = 30, Bitrate = 3_000_000 }, p);
    }

    [Fact]
    public void Resolve_FpsNotAvailable_UsesLowerFps()
    {
        var cam = Camera((1920, 1080, new[] { 15, 30 }), (1280, 720, new[] { 30, 60 }));
        var p = StreamPresets.Resolve(StreamPresets.Stream1080p60, cam, null);
        Assert.Equal(1920, p.Width);
        Assert.Equal(1080, p.Height);
        Assert.Equal(30, p.Fps);
        // Połowa pikseli na sekundę – bitrate obniżony proporcjonalnie.
        Assert.Equal(6_000_000, p.Bitrate);
    }

    [Fact]
    public void WeakWifi_WithoutExactSize_Picks640x480()
    {
        var cam = Camera((1920, 1080, new[] { 30 }), (1280, 720, new[] { 30 }), (640, 480, new[] { 15, 24, 30 }), (320, 240, new[] { 30 }));
        var p = StreamPresets.Resolve(StreamPresets.WeakWifi, cam, null);
        Assert.Equal(640, p.Width);
        Assert.Equal(480, p.Height);
        Assert.Equal(24, p.Fps);
        Assert.InRange(p.Bitrate!.Value, 500_000, 1_499_999);
    }

    [Fact]
    public void WeakWifi_OnlyLargeSizes_PicksSmallestAtLeast480()
    {
        var cam = Camera((1920, 1080, new[] { 30 }), (1280, 720, new[] { 30 }), (320, 240, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 854, 480);
        Assert.Equal((1280, 720), (size!.W, size.H));
        var p = StreamPresets.Resolve(StreamPresets.WeakWifi, cam, null);
        Assert.Equal(30, p.Fps);
        // Większy tryb nie podnosi bitrate presetu.
        Assert.Equal(1_500_000, p.Bitrate);
    }

    [Fact]
    public void WeakWifi_PrefersSameAspectAtSameHeight()
    {
        var cam = Camera((640, 480, new[] { 30 }), (864, 480, new[] { 30 }), (1280, 720, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 854, 480);
        Assert.Equal((864, 480), (size!.W, size.H));
    }

    [Fact]
    public void WeakWifi_NothingAtLeast480_PicksLargest()
    {
        var cam = Camera((320, 240, new[] { 30 }), (640, 360, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 854, 480);
        Assert.Equal((640, 360), (size!.W, size.H));
    }

    [Fact]
    public void NearestSize_PrefersSameAspect()
    {
        var cam = Camera((1440, 1080, new[] { 30 }), (1280, 720, new[] { 30 }), (640, 480, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 1920, 1080);
        Assert.Equal((1280, 720), (size!.W, size.H));
    }

    [Fact]
    public void NearestSize_OtherAspect_WhenNoSameAspect()
    {
        var cam = Camera((1440, 1080, new[] { 30 }), (640, 480, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 1920, 1080);
        Assert.Equal((1440, 1080), (size!.W, size.H));
    }

    [Fact]
    public void NearestSize_TieBreaksToLarger()
    {
        // 1240x620 i 680x340 różnią się od 1000x500 o tyle samo pikseli (268 800).
        var cam = Camera((680, 340, new[] { 30 }), (1240, 620, new[] { 30 }));
        var size = StreamPresets.NearestSize(cam, 1000, 500);
        Assert.Equal((1240, 620), (size!.W, size.H));
    }

    [Fact]
    public void NearestSize_EmptyCamera_IsNull_AndResolveKeepsPreset()
    {
        var cam = new CameraCaps();
        Assert.Null(StreamPresets.NearestSize(cam, 1280, 720));
        var p = StreamPresets.Resolve(StreamPresets.Meeting720p30, cam, null);
        Assert.Equal(1280, p.Width);
        Assert.Equal(3_000_000, p.Bitrate);
    }

    [Theory]
    [InlineData(new[] { 15, 24, 30 }, 30, 30)]
    [InlineData(new[] { 15, 24, 30 }, 25, 24)]
    [InlineData(new[] { 30, 60 }, 24, 30)]
    [InlineData(new[] { 60, 30, 15 }, 50, 30)]
    [InlineData(new int[0], 24, 24)]
    public void NearestFps(int[] available, int wanted, int expected)
    {
        Assert.Equal(expected, StreamPresets.NearestFps(available, wanted));
    }

    [Fact]
    public void Codec_OnlyWhenSupported()
    {
        var preset = new StreamPreset("HEVC", 1280, 720, 30, 2_000_000, Codecs.H265);
        var withHevc = new Capabilities { Codecs = { new CodecCaps { Name = "h264" }, new CodecCaps { Name = "h265" } } };
        var withoutHevc = new Capabilities { Codecs = { new CodecCaps { Name = "h264" } } };
        Assert.Equal("h265", StreamPresets.Resolve(preset, null, withHevc).Codec);
        Assert.Null(StreamPresets.Resolve(preset, null, withoutHevc).Codec);
        Assert.Equal("h265", StreamPresets.Resolve(preset, null, null).Codec);
    }

    [Fact]
    public void Custom_RoundTrip()
    {
        var custom = new CustomPreset { Name = "Własny", Width = 1600, Height = 900, Fps = 25, Bitrate = 5_000_000, Codec = "H265" };
        var preset = StreamPresets.FromCustom(custom);
        Assert.False(preset.IsBuiltIn);
        Assert.Equal("h265", preset.Codec);
        var back = StreamPresets.ToCustom(preset);
        Assert.Equal(("Własny", 1600, 900, 25, 5_000_000, "h265"), (back.Name, back.Width, back.Height, back.Fps, back.Bitrate, back.Codec));
    }
}
