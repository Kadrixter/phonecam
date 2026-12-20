using PhoneCam.Media.Cpu;
using PhoneCam.Media.Gpu;
using PhoneCam.Media.Rendering;
using PhoneCam.Protocol;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace PhoneCam.Media.Tests;

/// <summary>
/// Renderer bez okna: video processor rysuje do tekstury poza ekranem, a test porównuje orientację
/// (obrót/lustro) i letterbox z referencyjną transformacją CPU – obie ścieżki muszą dawać ten sam obraz.
/// </summary>
public unsafe class BlitterTests
{
    private readonly ITestOutputHelper _out;
    public BlitterTests(ITestOutputHelper output) => _out = output;

    // Ćwiartki: lewa górna czerwona, prawa górna zielona, lewa dolna niebieska, prawa dolna biała.
    private static readonly (byte Y, byte U, byte V)[] QuadYuv = { (81, 90, 240), (145, 54, 34), (41, 240, 110), (235, 128, 128) };
    private static readonly (int R, int G, int B)[] QuadRgb = { (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 255) };

    private static byte[] QuadImage(int w, int h)
    {
        var img = new byte[w * h * 3 / 2];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                img[y * w + x] = QuadYuv[Quad(x, y, w, h)].Y;
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w / 2; x++)
            {
                var q = QuadYuv[Quad(x, y, w / 2, h / 2)];
                img[w * h + y * w + 2 * x] = q.U;
                img[w * h + y * w + 2 * x + 1] = q.V;
            }
        return img;
    }

    private static int Quad(int x, int y, int w, int h) => (y < h / 2 ? 0 : 2) + (x < w / 2 ? 0 : 1);

    private static int NearestYuv(byte y) => Array.FindIndex(QuadYuv, q => q.Y == y);

    private static int NearestRgb(int r, int g, int b)
    {
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < QuadRgb.Length; i++)
        {
            double d = Math.Pow(r - QuadRgb[i].R, 2) + Math.Pow(g - QuadRgb[i].G, 2) + Math.Pow(b - QuadRgb[i].B, 2);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    public static IEnumerable<object[]> Transforms() => CpuOpsTests.Transforms();

    /// <summary>Renderer testowy: każdą klatkę z pipeline rysuje video processorem do tekstury poza ekranem.</summary>
    private sealed class OffscreenTarget : Decoding.IVideoFrameTarget, IDisposable
    {
        private VideoBlitter? _blitter;
        private ID3D11Texture2D? _target, _readback;
        public int Rendered, Failed, Resets;
        public double LastMeanLuma;
        public bool LastWasHardware;
        public string? Error;
        public ColorSpaceType ColorSpace;

        public void OnFrame(Decoding.VideoFrame frame)
        {
            var gpu = frame.Gpu!;
            try
            {
                if (_blitter == null)
                {
                    _blitter = new VideoBlitter(gpu);
                    var desc = new Texture2DDescription
                    {
                        Width = 320, Height = 180, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
                    };
                    _target = gpu.Device.CreateTexture2D(desc);
                    desc.Usage = ResourceUsage.Staging; desc.BindFlags = BindFlags.None; desc.CPUAccessFlags = CpuAccessFlags.Read;
                    _readback = gpu.Device.CreateTexture2D(desc);
                }
                lock (gpu.Lock)
                {
                    if (!_blitter.Blit(frame, _target!, 320, 180)) { Failed++; return; }
                    gpu.Context.CopyResource(_readback!, _target!);
                }
                var map = gpu.Context.Map(_readback!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                double sum = 0; int n = 0;
                byte* px = (byte*)map.DataPointer;
                for (int y = 10; y < 170; y += 8)
                    for (int x = 10; x < 310; x += 8) { sum += px[y * map.RowPitch + x * 4 + 1]; n++; }
                gpu.Context.Unmap(_readback!, 0);
                LastMeanLuma = sum / n;
                LastWasHardware = frame.IsHardware;
                ColorSpace = _blitter.LastInputColorSpace;
                Rendered++;
            }
            catch (Exception ex) { Failed++; Error = ex.Message; }
        }

        public void OnStreamReset() => Resets++;

        public void Dispose()
        {
            _blitter?.Dispose(); _target?.Dispose(); _readback?.Dispose();
        }
    }

    [Theory]
    [InlineData(VideoCodec.H264, false, true)]
    [InlineData(VideoCodec.H265, false, true)]
    [InlineData(VideoCodec.H265, true, true)]
    [InlineData(VideoCodec.H265, true, false)]
    [InlineData(VideoCodec.H264, false, false)]
    public void Decoded_frames_render_on_gpu(VideoCodec codec, bool hdr, bool hardware)
    {
        var log = new List<string>();
        using var enc = SyntheticEncoder.TryCreate(codec, 640, 360, hdr, log);
        if (enc == null) { _out.WriteLine(string.Join("; ", log)); return; }
        using var p = new VideoPipeline(new FakeClock()) { PreferHardwareDecoding = hardware };
        using var target = new OffscreenTarget();
        p.AttachTarget(target);
        p.OnVideoConfig(new VideoStreamConfig(1, codec, 640, 360, 30, 4_000_000, hdr, hdr ? "hlg" : "sdr",
            hdr ? "bt2020" : "bt709", "limited", 90, true, enc.CodecConfig));
        for (int i = 0; i < 15; i++)
        {
            foreach (var au in enc.EncodeNext(i == 0))
                p.OnVideoPacket(new VideoPacket(au.PtsUs, au.IsKey, au.Data, PcClock.NowUs, 1));
            Thread.Sleep(i == 0 ? 300 : 10);
        }
        var until = Environment.TickCount64 + 10000; // programowy x265 10-bit bywa wolny przy obciążonym CPU
        while (target.Rendered < 10 && Environment.TickCount64 < until) Thread.Sleep(20);
        p.OnStreamReset();
        Thread.Sleep(200);
        p.DetachTarget(target);
        _out.WriteLine($"{p.DecoderName}: narysowano {target.Rendered}, błędy {target.Failed} {target.Error}, średnia G {target.LastMeanLuma:0.0}, sprzętowa {target.LastWasHardware}, wejście {target.ColorSpace}");
        Assert.Equal(0, target.Failed);
        Assert.True(target.Rendered >= 10);
        Assert.Equal(hardware, target.LastWasHardware);
        Assert.InRange(target.LastMeanLuma, 30, 230);
        Assert.Equal(1, target.Resets);
    }

    [Theory]
    [MemberData(nameof(Transforms))]
    public void Gpu_orientation_matches_cpu_transform(int rotation, bool mirror)
    {
        var gpu = GpuDevice.TryCreate(out var err);
        Assert.True(gpu != null, err);
        try
        {
            const int w = 128, h = 64, tw = 300, th = 200;
            var src = QuadImage(w, h);
            var (ow, oh) = Nv12Ops.TransformedSize(w, h, rotation);
            var cpu = new byte[src.Length];
            fixed (byte* s = src) fixed (byte* d = cpu)
                Nv12Ops.Transform(s, w, s + w * h, w, w, h, rotation, mirror, d, ow, d + ow * oh, ow);

            var desc = new Texture2DDescription
            {
                Width = tw, Height = th, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
            };
            using var target = gpu.Device.CreateTexture2D(desc);
            desc.Usage = ResourceUsage.Staging; desc.BindFlags = BindFlags.None; desc.CPUAccessFlags = CpuAccessFlags.Read;
            using var readback = gpu.Device.CreateTexture2D(desc);
            using var blitter = new VideoBlitter(gpu);

            bool ok;
            lock (gpu.Lock)
            {
                fixed (byte* s = src)
                {
                    var img = new PlanarImage(s, w, s + w * h, w, w, h, false);
                    ok = blitter.BlitCpu(img, new BlitParams(rotation, mirror, false, false, false), target, tw, th);
                }
                gpu.Context.CopyResource(readback, target);
            }
            Assert.True(ok, "Blt nie powiódł się");

            var map = gpu.Context.Map(readback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte* px = (byte*)map.DataPointer;
                var dest = ViewGeometry.FitRect(tw, th, ow, oh);
                _out.WriteLine($"obrót {rotation}, lustro {mirror}: prostokąt {dest}");
                // Środki ćwiartek obrazu wyświetlanego.
                foreach (var (fx, fy) in new[] { (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) })
                {
                    int gx = dest.Left + (int)(fx * dest.Width), gy = dest.Top + (int)(fy * dest.Height);
                    byte* p = px + gy * map.RowPitch + gx * 4;
                    int gpuQuad = NearestRgb(p[2], p[1], p[0]);
                    int cx = (int)(fx * ow), cy = (int)(fy * oh);
                    int cpuQuad = NearestYuv(cpu[cy * ow + cx]);
                    Assert.True(gpuQuad == cpuQuad, $"Punkt ({fx},{fy}): GPU {gpuQuad} (RGB {p[2]},{p[1]},{p[0]}), CPU {cpuQuad}");
                }
                // Letterbox: róg poza obrazem ma kolor tła.
                if (dest.Left > 2 || dest.Top > 2)
                {
                    byte* corner = px;
                    Assert.InRange(corner[1], (byte)5, (byte)40);
                }
            }
            finally
            {
                gpu.Context.Unmap(readback, 0);
            }
        }
        finally
        {
            gpu.Release();
        }
    }
}
