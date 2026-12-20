using PhoneCam.Media.Decoding;
using PhoneCam.Media.Rendering;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Media.Tests;

public class GeometryAndQueueTests
{
    [Fact]
    public void Fit_rect_letterboxes_and_pillarboxes()
    {
        Assert.Equal(new PixelRect(0, 60, 800, 510), ViewGeometry.FitRect(800, 570, 1920, 1080));
        var r = ViewGeometry.FitRect(1000, 500, 1080, 1920); // pion w poziomym oknie
        Assert.Equal(500, r.Height);
        Assert.Equal(281, r.Width);
        Assert.Equal((1000 - 281) / 2, r.Left);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(90, false)]
    [InlineData(180, false)]
    [InlineData(270, false)]
    [InlineData(0, true)]
    [InlineData(90, true)]
    [InlineData(180, true)]
    [InlineData(270, true)]
    public void Display_and_source_mappings_are_inverse(int rotation, bool mirror)
    {
        for (double x = 0.05; x < 1; x += 0.15)
            for (double y = 0.05; y < 1; y += 0.2)
            {
                var (u, v) = ViewGeometry.SourceToDisplay(x, y, rotation, mirror);
                var (x2, y2) = ViewGeometry.DisplayToSource(u, v, rotation, mirror);
                Assert.Equal(x, x2, 9);
                Assert.Equal(y, y2, 9);
            }
    }

    [Fact]
    public void Click_mapping_handles_letterbox_rotation_and_mirror()
    {
        // 1920x1080 w oknie 800x570: obraz 800x450 od y=60.
        Assert.False(ViewGeometry.TryMapViewToSource(400, 30, 800, 570, 1920, 1080, 0, false, out _, out _));
        Assert.True(ViewGeometry.TryMapViewToSource(200, 60 + 225, 800, 570, 1920, 1080, 0, false, out var sx, out var sy));
        Assert.Equal(0.25, sx, 3);
        Assert.Equal(0.5, sy, 3);
        // Lustro: lewa strona ekranu = prawa strona obrazu telefonu.
        Assert.True(ViewGeometry.TryMapViewToSource(200, 60 + 225, 800, 570, 1920, 1080, 0, true, out sx, out _));
        Assert.Equal(0.75, sx, 3);
        // Obrót 90 (obraz 1920x1080 wyświetlany jako 1080x1920): lewy górny róg ekranu = lewy dolny róg źródła.
        Assert.True(ViewGeometry.TryMapViewToSource(0.5, 0.5, 1080, 1920, 1920, 1080, 90, false, out sx, out sy));
        Assert.Equal(0.0, sx, 2);
        Assert.Equal(1.0, sy, 2);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(89, 90)]
    [InlineData(-90, 270)]
    [InlineData(450, 90)]
    [InlineData(180, 180)]
    public void Rotation_is_normalized(int input, int expected) => Assert.Equal(expected, ViewGeometry.NormalizeRotation(input));

    // ------------------------------------------------------------------ kolejka dekodera

    private static VideoPacket P(bool key, long receivedAt) => new(0, key, new byte[] { 0, 0, 0, 1, 0x65 }, receivedAt, 1);

    [Fact]
    public void Burst_of_fresh_packets_is_not_dropped()
    {
        var q = new VideoPacketQueue();
        long now = 1_000_000;
        for (int i = 0; i < 8; i++)
            Assert.Equal(0, q.EnqueuePacket(P(i == 0, now), now + 10_000).Dropped);
        Assert.Equal(8, q.PacketCount);
    }

    [Fact]
    public void Stale_backlog_jumps_to_latest_keyframe()
    {
        var q = new VideoPacketQueue();
        q.EnqueueConfig(new VideoStreamConfig(1, VideoCodec.H264, 640, 480, 30, 1, false, "sdr", "bt709", "limited", 0, false, Array.Empty<byte>()));
        long t0 = 0;
        q.EnqueuePacket(P(false, t0), t0);
        q.EnqueuePacket(P(false, t0), t0);
        q.EnqueuePacket(P(true, t0), t0);
        var r = q.EnqueuePacket(P(false, t0), t0 + 200_000); // 4 > 3 i najstarszy czeka 200 ms
        Assert.Equal(2, r.Dropped);
        Assert.False(r.NeedKeyframe);
        Assert.True(q.TryDequeue(out var item, 0));
        Assert.Equal(QueueItemKind.Config, item.Kind); // konfiguracja zostaje
        Assert.True(q.TryDequeue(out item, 0));
        Assert.True(item.Packet.IsKey);
    }

    [Fact]
    public void Stale_backlog_without_keyframe_waits_for_next_keyframe()
    {
        var q = new VideoPacketQueue();
        q.EnqueuePacket(P(false, 0), 0);
        q.EnqueuePacket(P(false, 0), 0);
        q.EnqueuePacket(P(false, 0), 0);
        var r = q.EnqueuePacket(P(false, 0), 500_000);
        Assert.Equal(4, r.Dropped);
        Assert.True(r.NeedKeyframe);
        Assert.True(q.WaitingForKeyframe);
        Assert.Equal(1, q.EnqueuePacket(P(false, 600_000), 600_000).Dropped);
        Assert.Equal(0, q.EnqueuePacket(P(true, 700_000), 700_000).Dropped);
        Assert.False(q.WaitingForKeyframe);
        Assert.Equal(1, q.PacketCount);
    }

    [Fact]
    public void Reset_clears_queue_and_close_unblocks()
    {
        var q = new VideoPacketQueue();
        q.EnqueuePacket(P(true, 0), 0);
        q.EnqueuePacket(P(false, 0), 0);
        Assert.Equal(2, q.EnqueueReset());
        Assert.True(q.TryDequeue(out var item, 0));
        Assert.Equal(QueueItemKind.Reset, item.Kind);
        q.Close();
        Assert.False(q.TryDequeue(out _, 1000));
    }
}
