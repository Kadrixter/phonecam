using PhoneCam.Media.Cpu;
using PhoneCam.Media.Rendering;
using Xunit;

namespace PhoneCam.Media.Tests;

public unsafe class CpuOpsTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public CpuOpsTests(Xunit.Abstractions.ITestOutputHelper output) => _out = output;

    // ------------------------------------------------------------------ tone mapping

    [Fact]
    public void Hlg_lut_is_monotonic_and_maps_key_levels_sensibly()
    {
        var lut = ToneMapLut.Get(new SourceColor(10, Hlg: true, Bt2020: true, FullRange: false));
        Assert.False(lut.IsIdentity);
        for (int i = 1; i < lut.Luma.Length; i++) Assert.True(lut.Luma[i] >= lut.Luma[i - 1], $"LUT nie jest monotoniczny przy {i}");

        static int Code(double signal) => (int)Math.Round(64 + signal * 876);
        Assert.Equal(16, lut.Luma[64]);    // czerń
        Assert.Equal(16, lut.Luma[0]);     // poniżej czerni
        Assert.InRange(lut.Luma[Code(1.0)], 232, 235);  // szczyt HLG -> biel SDR
        Assert.InRange(lut.Luma[Code(0.75)], 195, 225); // biel odniesienia HDR (75% HLG) – jasna, ale nie przepalona
        Assert.InRange(lut.Luma[Code(0.38)], 85, 125);  // szarość 18% – nie wyblakła i nie za ciemna
        // Światła są kompresowane łagodnie: 90% HLG nadal jaśniejsze od bieli odniesienia.
        Assert.True(lut.Luma[Code(0.9)] > lut.Luma[Code(0.75)]);
    }

    [Fact]
    public void Hlg_curve_building_blocks_are_consistent()
    {
        for (double l = 0.001; l <= 1.0; l += 0.05)
            Assert.Equal(l, ToneMapLut.HlgInverseOetf(ToneMapLut.HlgOetf(l)), 6);
        Assert.Equal(1000, ToneMapLut.PqDecode(ToneMapLut.PqEncode(1000)), 3);
        // EETF: poniżej kolana bez zmian, szczyt źródła -> szczyt celu.
        Assert.Equal(20, ToneMapLut.Bt2390Eetf(20, 1000, 203), 1);
        Assert.Equal(203, ToneMapLut.Bt2390Eetf(1000, 1000, 203), 0);
    }

    [Fact]
    public void Gamut_matrix_increases_saturation_and_keeps_neutral()
    {
        var m = ToneMapLut.ChromaMatrix2020To709();
        Assert.True(m[0, 0] > 1.0 && m[1, 1] > 1.0, "Konwersja BT.2020 -> BT.709 powinna zwiększać nasycenie");
        var lut = ToneMapLut.Get(new SourceColor(10, true, true, false));
        // Neutralna szarość P010 (chroma = 512) -> 128 po konwersji.
        var y = new ushort[4 * 2]; var uv = new ushort[4];
        Array.Fill(y, (ushort)(500 << 6));
        Array.Fill(uv, (ushort)(512 << 6));
        var dst = new byte[4 * 2 * 3 / 2];
        fixed (ushort* py = y) fixed (ushort* puv = uv) fixed (byte* pd = dst)
        {
            var img = new PlanarImage((byte*)py, 8, (byte*)puv, 8, 4, 2, true);
            Nv12Ops.ConvertColor(img, lut, pd, 4, pd + 8, 4);
        }
        Assert.All(dst.Skip(8), v => Assert.Equal(128, v));
        Assert.All(dst.Take(8), v => Assert.Equal(lut.Luma[500], v));
    }

    [Fact]
    public void Sdr_bt709_limited_is_identity_and_full_range_is_compressed()
    {
        Assert.True(ToneMapLut.Get(SourceColor.Sdr8).IsIdentity);
        var full = ToneMapLut.Get(new SourceColor(8, false, false, true));
        Assert.Equal(16, full.Luma[0]);
        Assert.Equal(235, full.Luma[255]);
        Assert.Equal(126, full.Luma[128]);
        var ten = ToneMapLut.Get(new SourceColor(10, false, false, false));
        Assert.Equal(16, ten.Luma[64]);
        Assert.Equal(235, ten.Luma[940]);
    }

    // ------------------------------------------------------------------ rotation / mirror

    public static IEnumerable<object[]> Transforms()
    {
        foreach (var r in new[] { 0, 90, 180, 270 })
            foreach (var m in new[] { false, true })
                yield return new object[] { r, m };
    }

    [Theory]
    [MemberData(nameof(Transforms))]
    public void Nv12_transform_matches_display_mapping(int rotation, bool mirror)
    {
        const int w = 8, h = 4;
        var src = new byte[w * h * 3 / 2];
        for (int i = 0; i < w * h; i++) src[i] = (byte)i;                 // Y: unikalne wartości
        for (int i = 0; i < w * h / 2; i++) src[w * h + i] = (byte)(100 + i); // UV: unikalne pary
        var (ow, oh) = Nv12Ops.TransformedSize(w, h, rotation);
        var dst = new byte[src.Length];
        fixed (byte* s = src) fixed (byte* d = dst)
            Nv12Ops.Transform(s, w, s + w * h, w, w, h, rotation, mirror, d, ow, d + ow * oh, ow);

        for (int Y = 0; Y < oh; Y++)
            for (int X = 0; X < ow; X++)
            {
                var (x, y) = ViewGeometry.DisplayToSource((X + 0.5) / ow, (Y + 0.5) / oh, rotation, mirror);
                int sx = (int)(x * w), sy = (int)(y * h);
                Assert.Equal(src[sy * w + sx], dst[Y * ow + X]);
            }
        for (int Y = 0; Y < oh / 2; Y++)
            for (int X = 0; X < ow / 2; X++)
            {
                var (x, y) = ViewGeometry.DisplayToSource((X + 0.5) / (ow / 2), (Y + 0.5) / (oh / 2), rotation, mirror);
                int sx = (int)(x * (w / 2)), sy = (int)(y * (h / 2));
                Assert.Equal(src[w * h + sy * w + 2 * sx], dst[ow * oh + Y * ow + 2 * X]);
                Assert.Equal(src[w * h + sy * w + 2 * sx + 1], dst[ow * oh + Y * ow + 2 * X + 1]);
            }
    }

    [Fact]
    public void Rotate_90_known_example()
    {
        // 4x2: wiersz 0 = 0 1 2 3, wiersz 1 = 4 5 6 7. Obrót o 90 w prawo -> 2x4: (4 0), (5 1), (6 2), (7 3).
        var src = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 };
        var dst = new byte[8];
        fixed (byte* s = src) fixed (byte* d = dst)
            Nv12Ops.TransformPlane(s, 4, 4, 2, 90, false, d, 2);
        Assert.Equal(new byte[] { 4, 0, 5, 1, 6, 2, 7, 3 }, dst);
    }

    [Fact]
    public void Converter_produces_rotated_frame_with_pooled_buffer()
    {
        const int w = 64, h = 32;
        var y = new byte[w * h]; var uv = new byte[w * h / 2];
        new Random(1).NextBytes(y); Array.Fill(uv, (byte)128);
        using var conv = new CpuFrameConverter();
        byte[] first;
        fixed (byte* py = y) fixed (byte* puv = uv)
        {
            var img = new PlanarImage(py, w, puv, w, w, h, false);
            var f1 = conv.ConvertImage(img, ToneMapLut.Get(SourceColor.Sdr8), 90, false, 123);
            first = f1.Buffer;
            Assert.Equal((h, w), (f1.Width, f1.Height));
            Assert.Equal(f1.Width * f1.Height, f1.OffsetUV);
            Assert.Equal(123, f1.TimestampUs);
            var f2 = conv.ConvertImage(img, ToneMapLut.Get(SourceColor.Sdr8), 90, false, 124);
            Assert.Same(first, f2.Buffer); // bez alokacji na klatkę
        }
    }

    [Fact]
    public void Cpu_path_fits_1080p30_budget()
    {
        const int w = 1920, h = 1080;
        var y = new ushort[w * h]; var uv = new ushort[w * h / 2];
        var rnd = new Random(2);
        for (int i = 0; i < y.Length; i++) y[i] = (ushort)(rnd.Next(64, 940) << 6);
        for (int i = 0; i < uv.Length; i++) uv[i] = (ushort)(rnd.Next(64, 960) << 6);
        using var conv = new CpuFrameConverter();
        var lut = ToneMapLut.Get(new SourceColor(10, true, true, false));
        fixed (ushort* py = y) fixed (ushort* puv = uv)
        {
            var img = new PlanarImage((byte*)py, w * 2, (byte*)puv, w * 2, w, h, true);
            conv.ConvertImage(img, lut, 90, true, 0); // rozgrzewka JIT
            var sw = System.Diagnostics.Stopwatch.StartNew();
            const int n = 10;
            for (int i = 0; i < n; i++) conv.ConvertImage(img, lut, 90, true, i);
            double ms = sw.Elapsed.TotalMilliseconds / n;
            _out.WriteLine($"HLG P010 1080p -> NV12 709 + obrót 90 + lustro: {ms:0.0} ms/klatkę");
            // Budżet 1080p30 na jednym rdzeniu = 33 ms (Release ~7 ms; Debug bez optymalizacji JIT jest ~3x wolniejszy).
#if DEBUG
            const double budget = 66;
#else
            const double budget = 33;
#endif
            Assert.True(ms < budget, $"Tone mapping + obrót 1080p trwa {ms:0.0} ms");
        }
    }
}
