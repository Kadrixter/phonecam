using System.Collections.Concurrent;
using PhoneCam.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace PhoneCam.Media.Tests;

/// <summary>Odbiorca zapamiętujący migawki klatek (kopie, bo DecodedFrame jest pożyczony).</summary>
internal sealed class CollectingSink : IDecodedVideoSink
{
    public readonly ConcurrentQueue<(int W, int H, double MeanY, double StdY, long Ts, byte[] Copy)> Frames = new();

    public void OnDecodedFrame(DecodedFrame f)
    {
        double sum = 0, sum2 = 0;
        int n = 0;
        for (int y = 0; y < f.Height; y += 4)
            for (int x = 0; x < f.Width; x += 4)
            {
                double v = f.Buffer[y * f.StrideY + x];
                sum += v; sum2 += v * v; n++;
            }
        double mean = sum / n;
        var copy = f.Buffer.AsSpan(0, f.OffsetUV + f.StrideUV * f.Height / 2).ToArray();
        Frames.Enqueue((f.Width, f.Height, mean, Math.Sqrt(Math.Max(0, sum2 / n - mean * mean)), f.TimestampUs, copy));
    }
}

internal sealed class FakeClock : IClockMapper
{
    public bool IsSynced => true;
    public long PhoneToPcUs(long phoneUs) => phoneUs + Offset;
    public long Offset { get; set; }
}

public class VideoPipelineTests
{
    private readonly ITestOutputHelper _out;
    public VideoPipelineTests(ITestOutputHelper output) => _out = output;

    private SyntheticEncoder? CreateEncoder(VideoCodec codec, int w, int h, bool tenBit)
    {
        var log = new List<string>();
        var enc = SyntheticEncoder.TryCreate(codec, w, h, tenBit, log);
        foreach (var l in log) _out.WriteLine($"Enkoder {l}");
        return enc;
    }

    private static VideoStreamConfig Config(int id, SyntheticEncoder enc, VideoCodec codec, int rotation = 0, bool mirror = false) =>
        new(id, codec, enc.Width, enc.Height, 30, 4_000_000, enc.TenBit, enc.TenBit ? "hlg" : "sdr",
            enc.TenBit ? "bt2020" : "bt709", "limited", rotation, mirror, enc.CodecConfig);

    /// <summary>Koduje i wysyła <paramref name="count"/> klatek w tempie ~ <paramref name="intervalMs"/> ms.</summary>
    private static int Feed(VideoPipeline p, SyntheticEncoder enc, int configId, int count, FakeClock clock, int intervalMs = 5)
    {
        int sent = 0;
        long decodedBefore = p.FramesDecodedTotal;
        for (int i = 0; i < count; i++)
        {
            foreach (var au in enc.EncodeNext(i == 0))
            {
                long now = PcClock.NowUs;
                clock.Offset = now - au.PtsUs; // "naświetlenie" teraz
                p.OnVideoPacket(new VideoPacket(au.PtsUs, au.IsKey, au.Data, now, configId));
                sent++;
            }
            if (i == 0) WaitFor(() => p.FramesDecodedTotal > decodedBefore, 3000);
            Thread.Sleep(intervalMs);
        }
        return sent;
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            if (cond()) return true;
            Thread.Sleep(10);
        }
        return cond();
    }

    [Theory]
    [InlineData(VideoCodec.H264, true)]
    [InlineData(VideoCodec.H265, true)]
    [InlineData(VideoCodec.H264, false)]
    [InlineData(VideoCodec.H265, false)]
    public void Decodes_stream_and_delivers_cpu_frames(VideoCodec codec, bool hardware)
    {
        using var enc = CreateEncoder(codec, 640, 360, false);
        if (enc == null) { _out.WriteLine("Brak enkodera – test pominięty"); return; }
        var clock = new FakeClock();
        using var p = new VideoPipeline(clock) { PreferHardwareDecoding = hardware };
        var sink = new CollectingSink();
        p.AddDecodedSink(sink);
        int keyRequests = 0;
        p.KeyframeRequester = () => { Interlocked.Increment(ref keyRequests); return Task.CompletedTask; };

        p.OnVideoConfig(Config(1, enc, codec));
        int sent = Feed(p, enc, 1, 30, clock);
        Assert.True(WaitFor(() => p.FramesDecodedTotal >= sent - 2, 5000), $"Zdekodowano {p.FramesDecodedTotal} z {sent}");
        Assert.True(WaitFor(() => sink.Frames.Count > 5, 3000));

        _out.WriteLine($"Dekoder: {p.DecoderName}, sprzętowy: {p.IsHardwareDecoding}, GPU: {p.GpuName}, ramek CPU: {sink.Frames.Count}");
        Assert.Equal(hardware, p.IsHardwareDecoding);
        foreach (var f in sink.Frames)
        {
            Assert.Equal(640, f.W);
            Assert.Equal(360, f.H);
            Assert.True(f.StdY > 10, $"Obraz wygląda na pusty (odchylenie {f.StdY:0.0})");
            Assert.InRange(f.MeanY, 40, 200);
        }
        Thread.Sleep(1100);
        var stats = p.LastStats;
        Assert.NotNull(stats);
        _out.WriteLine(stats!.ToString());
        Assert.NotNull(stats.LatencyAvgMs);
        Assert.Equal(0, keyRequests);
    }

    [Fact]
    public void Hevc_main10_hlg_is_tone_mapped_for_cpu_sinks()
    {
        using var enc = CreateEncoder(VideoCodec.H265, 640, 360, true);
        if (enc == null) { _out.WriteLine("Brak enkodera HEVC Main10 – test pominięty"); return; }
        var clock = new FakeClock();
        using var p = new VideoPipeline(clock);
        var sink = new CollectingSink();
        p.AddDecodedSink(sink);
        p.OnVideoConfig(Config(7, enc, VideoCodec.H265));
        int sent = Feed(p, enc, 7, 20, clock);
        Assert.True(WaitFor(() => sink.Frames.Count > 3, 5000), $"Brak klatek (zdekodowano {p.FramesDecodedTotal}/{sent})");
        _out.WriteLine($"Dekoder: {p.DecoderName}, sprzętowy: {p.IsHardwareDecoding}");
        foreach (var f in sink.Frames)
        {
            Assert.Equal(640, f.W);
            Assert.True(f.StdY > 10);
            Assert.InRange(f.MeanY, 30, 235);
        }
    }

    [Theory]
    [InlineData(90, false)]
    [InlineData(270, true)]
    [InlineData(180, true)]
    public void Rotation_and_mirror_are_applied_to_cpu_frames(int rotation, bool mirror)
    {
        using var enc = CreateEncoder(VideoCodec.H264, 320, 240, false);
        if (enc == null) return;
        var clock = new FakeClock();
        using var p = new VideoPipeline(clock);
        var sink = new CollectingSink();
        p.AddDecodedSink(sink);
        p.OnVideoConfig(Config(3, enc, VideoCodec.H264, rotation, mirror));
        Feed(p, enc, 3, 10, clock);
        Assert.True(WaitFor(() => sink.Frames.Count > 2, 5000));
        var f = sink.Frames.Last();
        if (rotation is 90 or 270) { Assert.Equal(240, f.W); Assert.Equal(320, f.H); }
        else { Assert.Equal(320, f.W); Assert.Equal(240, f.H); }
    }

    [Fact]
    public void Repeated_reconfiguration_does_not_leak_or_crash()
    {
        using var h264 = CreateEncoder(VideoCodec.H264, 640, 360, false);
        using var hevc = CreateEncoder(VideoCodec.H265, 1280, 720, false);
        if (h264 == null || hevc == null) return;
        var clock = new FakeClock();
        using var p = new VideoPipeline(clock);
        var sink = new CollectingSink();
        p.AddDecodedSink(sink);

        long memBefore = 0;
        for (int round = 0; round < 12; round++)
        {
            var enc = round % 2 == 0 ? h264 : hevc;
            var codec = round % 2 == 0 ? VideoCodec.H264 : VideoCodec.H265;
            while (sink.Frames.TryDequeue(out _)) { }
            p.OnVideoConfig(Config(100 + round, enc, codec));
            Feed(p, enc, 100 + round, 8, clock, 2);
            Assert.True(WaitFor(() => sink.Frames.Any(f => f.W == enc.Width), 5000), $"Runda {round}: brak klatek {enc.Width}x{enc.Height}");
            if (round == 3) p.OnStreamReset();
            if (round == 4)
            {
                GC.Collect(); GC.WaitForPendingFinalizers();
                memBefore = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
            }
        }
        GC.Collect(); GC.WaitForPendingFinalizers();
        long memAfter = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
        _out.WriteLine($"Pamięć prywatna: {memBefore / 1048576} MB -> {memAfter / 1048576} MB, dekoder {p.DecoderName}");
        Assert.True(memAfter - memBefore < 150L * 1024 * 1024, "Pamięć rośnie przy rekonfiguracji");
    }

    [Fact]
    public void Missing_keyframe_requests_keyframe_and_drops_frames()
    {
        using var enc = CreateEncoder(VideoCodec.H264, 320, 240, false);
        if (enc == null) return;
        var clock = new FakeClock();
        using var p = new VideoPipeline(clock);
        int keyRequests = 0;
        p.KeyframeRequester = () => { Interlocked.Increment(ref keyRequests); return Task.CompletedTask; };
        p.OnVideoConfig(Config(5, enc, VideoCodec.H264));
        var units = enc.EncodeNext(true);
        for (int i = 0; i < 6; i++) units.AddRange(enc.EncodeNext());
        // Klatka kluczowa "zgubiona" w sieci: wysyłamy tylko to, co po niej.
        var rest = units.SkipWhile(u => !u.IsKey).Skip(1).ToList();
        Assert.True(rest.Count >= 4 && rest.All(u => !u.IsKey));
        foreach (var au in rest)
            p.OnVideoPacket(new VideoPacket(au.PtsUs, au.IsKey, au.Data, PcClock.NowUs, 5));
        Assert.True(WaitFor(() => Volatile.Read(ref keyRequests) > 0, 3000));
        Thread.Sleep(1100);
        Assert.Equal(rest.Count, p.LastStats!.FramesDroppedTotal);
        Assert.Equal(0, p.FramesDecodedTotal);
    }
}
