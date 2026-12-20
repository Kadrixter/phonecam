using PhoneCam.Outputs.VirtualCamera;
using PhoneCam.Protocol;

namespace PhoneCam.VCam.Tests;

public sealed class Nv12ScalerTests
{
    [Theory]
    [InlineData(1920, 1080, 1920, 1080, 0, 0, 1920, 1080)]   // ten sam rozmiar
    [InlineData(1280, 720, 1920, 1080, 0, 0, 1920, 1080)]    // te same proporcje
    [InlineData(1440, 1080, 1920, 1080, 240, 0, 1440, 1080)] // 4:3 w 16:9 – pasy po bokach
    [InlineData(1080, 1920, 1920, 1080, 656, 0, 606, 1080)]  // pion w poziomie
    [InlineData(2560, 1080, 1280, 720, 0, 90, 1280, 540)]    // 21:9 w 16:9 – pasy u góry i u dołu
    public void Letterbox_keeps_aspect_ratio_with_even_coordinates(int sw, int sh, int dw, int dh, int x, int y, int w, int h)
    {
        var rect = Nv12Scaler.ComputeLetterbox(sw, sh, dw, dh);
        Assert.Equal(new Nv12Scaler.LetterboxRect(x, y, w, h), rect);
        Assert.True(rect.X % 2 == 0 && rect.Y % 2 == 0 && rect.Width % 2 == 0 && rect.Height % 2 == 0);
    }

    [Fact]
    public unsafe void Identity_copy_respects_source_stride()
    {
        var frame = FramePatterns.Checker(640, 360, stridePadding: 32, seed: 5);
        var output = new byte[640 * 360 * 3 / 2];
        fixed (byte* p = output) new Nv12Scaler().Scale(frame, p, 640, 360);
        Assert.Equal(FramePatterns.Tight(frame), output);
    }

    [Fact]
    public unsafe void Constant_image_stays_constant_after_scaling_both_ways()
    {
        foreach (var (sw, sh, dw, dh) in new[] { (1920, 1080, 1280, 720), (1280, 720, 1920, 1080), (854, 480, 1920, 1080) })
        {
            var frame = Solid(sw, sh, 120, 90, 170);
            var output = new byte[dw * dh * 3 / 2];
            fixed (byte* p = output) new Nv12Scaler().Scale(frame, p, dw, dh);
            var rect = Nv12Scaler.ComputeLetterbox(sw, sh, dw, dh);
            for (int y = rect.Y; y < rect.Y + rect.Height; y += 7)
                for (int x = rect.X; x < rect.X + rect.Width; x += 11)
                    Assert.Equal(120, output[y * dw + x]);
            int uv = dw * dh;
            Assert.Equal(90, output[uv + (rect.Y / 2 + 1) * dw + rect.X + 2]);
            Assert.Equal(170, output[uv + (rect.Y / 2 + 1) * dw + rect.X + 3]);
        }
    }

    [Fact]
    public unsafe void Bars_are_black_in_luma_and_neutral_in_chroma()
    {
        var frame = Solid(1080, 1920, 200, 60, 60); // pionowe wideo z telefonu
        var output = new byte[1920 * 1080 * 3 / 2];
        fixed (byte* p = output) new Nv12Scaler().Scale(frame, p, 1920, 1080);
        var rect = Nv12Scaler.ComputeLetterbox(1080, 1920, 1920, 1080);
        Assert.Equal(16, output[500 * 1920 + rect.X - 1]);
        Assert.Equal(16, output[500 * 1920 + rect.X + rect.Width]);
        Assert.Equal(200, output[500 * 1920 + rect.X + rect.Width / 2]);
        int uv = 1920 * 1080;
        Assert.Equal(128, output[uv + 200 * 1920 + 0]);
        Assert.Equal(128, output[uv + 200 * 1920 + 1919]);
    }

    [Fact]
    public unsafe void Too_small_buffer_is_rejected()
    {
        var frame = new DecodedFrame { Width = 640, Height = 360, StrideY = 640, StrideUV = 640, OffsetUV = 640 * 360, Buffer = new byte[1000] };
        var output = new byte[640 * 360 * 3 / 2];
        Assert.Throws<ArgumentException>(() =>
        {
            fixed (byte* p = output) new Nv12Scaler().Scale(frame, p, 640, 360);
        });
    }

    private static DecodedFrame Solid(int width, int height, byte yValue, byte u, byte v)
    {
        int offsetUV = width * height;
        var buffer = new byte[offsetUV + width * height / 2];
        Array.Fill(buffer, yValue, 0, offsetUV);
        for (int i = offsetUV; i < buffer.Length; i += 2)
        {
            buffer[i] = u;
            buffer[i + 1] = v;
        }
        return new DecodedFrame { Width = width, Height = height, StrideY = width, StrideUV = width, OffsetUV = offsetUV, Buffer = buffer };
    }
}
