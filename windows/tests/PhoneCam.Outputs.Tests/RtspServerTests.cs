using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FFmpeg.AutoGen;
using PhoneCam.Outputs.Common;
using PhoneCam.Outputs.Rtsp;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Outputs.Tests;

/// <summary>Testy serwera RTSP na loopbacku: ręczny klient RTSP oraz klient RTSP z FFmpeg (jak ffplay/OBS).</summary>
public class RtspServerTests
{
    private static VideoStreamConfig FakeConfig() => new(1, VideoCodec.H264, 640, 480, 30, 2_000_000, false, "sdr", "bt709",
        "limited", 0, false, TestMedia.KnownCsd);

    /// <summary>Podaje sztuczny strumień (IDR co 10 klatek, duże klatki -> FU-A) aż do anulowania.</summary>
    private static Task Feed(RtspServerOutput server, CancellationToken ct, bool withAudio = false) => Task.Run(async () =>
    {
        var cfg = FakeConfig();
        server.OnVideoConfig(cfg);
        if (withAudio) server.OnAudioConfig(new AudioStreamConfig("aac", 48000, 1, 64000, TestMedia.AscLc48kMono));
        long ts = 1_000_000;
        for (int i = 0; !ct.IsCancellationRequested; i++)
        {
            bool key = i % 10 == 0;
            var au = TestMedia.FakeNal(key ? (byte)0x65 : (byte)0x41, key ? 4000 : 800, i);
            server.OnVideoPacket(new VideoPacket(ts, key, au, 0, cfg.ConfigId));
            if (withAudio) server.OnAudioPacket(new AudioPacket(ts, new byte[200], 0));
            ts += 33_333;
            try { await Task.Delay(10, ct); } catch (OperationCanceledException) { }
        }
    });

    [Fact]
    public async Task TcpInterleaved_FullHandshake_ReceivesRtp()
    {
        using var server = new RtspServerOutput();
        Assert.True(server.Start(new RtspServerOptions { Port = 0, LocalhostOnly = true }), server.Status);
        using var cts = new CancellationTokenSource();
        var feed = Feed(server, cts.Token, withAudio: true);
        try
        {
            using var client = new MiniRtspClient(server.BoundPort);
            string url = $"rtsp://127.0.0.1:{server.BoundPort}/phonecam";

            var opt = client.Request($"OPTIONS {url} RTSP/1.0");
            Assert.StartsWith("RTSP/1.0 200", opt.Head);
            Assert.Contains("DESCRIBE", opt.Head);

            var desc = client.Request($"DESCRIBE {url} RTSP/1.0\r\nAccept: application/sdp");
            Assert.StartsWith("RTSP/1.0 200", desc.Head);
            Assert.Contains("Content-Base: " + url + "/", desc.Head);
            Assert.Contains("a=rtpmap:96 H264/90000", desc.Body);
            Assert.Contains("sprop-parameter-sets=Z0IAHpWoKA9k,aM48gA==", desc.Body);
            Assert.Contains("a=rtpmap:97 MPEG4-GENERIC/48000/1", desc.Body);

            var setup = client.Request($"SETUP {url}/trackID=0 RTSP/1.0\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1");
            Assert.StartsWith("RTSP/1.0 200", setup.Head);
            Assert.Contains("interleaved=0-1", setup.Head);
            string session = client.Header(setup.Head, "Session")!.Split(';')[0];

            var setupA = client.Request($"SETUP {url}/trackID=1 RTSP/1.0\r\nTransport: RTP/AVP/TCP;unicast;interleaved=2-3\r\nSession: {session}");
            Assert.StartsWith("RTSP/1.0 200", setupA.Head);

            var play = client.Request($"PLAY {url}/ RTSP/1.0\r\nSession: {session}\r\nRange: npt=0.000-");
            Assert.StartsWith("RTSP/1.0 200", play.Head);
            Assert.Contains("RTP-Info: url=" + url + "/trackID=0;seq=", play.Head);

            // Pierwszy pakiet wideo musi zaczynać od SPS (wstrzyknięty przed IDR), potem PPS, potem FU-A IDR.
            var videoPackets = new List<byte[]>();
            bool gotAudio = false, gotSr = false;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((videoPackets.Count < 30 || !gotAudio) && DateTime.UtcNow < deadline)
            {
                var (channel, data) = client.ReadInterleaved();
                if (channel == 0) videoPackets.Add(data);
                else if (channel == 2) { gotAudio = true; Assert.Equal(97, data[1] & 0x7F); }
                else if (channel is 1 or 3) gotSr |= data[1] == 200;
            }
            Assert.True(videoPackets.Count >= 30);
            Assert.True(gotAudio, "brak pakietów audio");
            Assert.All(videoPackets, p => Assert.Equal(0x80, p[0] & 0xC0));
            Assert.All(videoPackets, p => Assert.Equal(96, p[1] & 0x7F));
            Assert.Equal(7, videoPackets[0][12] & 0x1F);
            Assert.Equal(8, videoPackets[1][12] & 0x1F);
            Assert.Equal(28, videoPackets[2][12] & 0x1F);
            Assert.Equal(0x80, videoPackets[2][13] & 0x80);  // S w pierwszym fragmencie
            // Numery sekwencyjne kolejne.
            for (int i = 1; i < videoPackets.Count; i++)
            {
                ushort a = BinaryPrimitives.ReadUInt16BigEndian(videoPackets[i - 1].AsSpan(2));
                ushort b = BinaryPrimitives.ReadUInt16BigEndian(videoPackets[i].AsSpan(2));
                Assert.Equal((ushort)(a + 1), b);
            }
            Assert.True(gotSr, "brak RTCP Sender Report"); // pierwszy SR idzie zaraz po pierwszej klatce
            Assert.Equal(1, server.ClientCount);
            Assert.True(server.TotalBytesSent > 0);

            var keep = client.Request($"GET_PARAMETER {url} RTSP/1.0\r\nSession: {session}");
            Assert.StartsWith("RTSP/1.0 200", keep.Head);
            var tear = client.Request($"TEARDOWN {url} RTSP/1.0\r\nSession: {session}");
            Assert.StartsWith("RTSP/1.0 200", tear.Head);
        }
        finally
        {
            cts.Cancel();
            await feed;
        }
    }

    [Fact]
    public async Task Udp_Setup_ReceivesRtpOnClientPort()
    {
        using var server = new RtspServerOutput();
        Assert.True(server.Start(new RtspServerOptions { Port = 0, LocalhostOnly = true }), server.Status);
        using var cts = new CancellationTokenSource();
        var feed = Feed(server, cts.Token);
        try
        {
            using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)rtp.Client.LocalEndPoint!).Port;
            using var client = new MiniRtspClient(server.BoundPort);
            string url = $"rtsp://127.0.0.1:{server.BoundPort}/phonecam";
            Assert.StartsWith("RTSP/1.0 200", client.Request($"DESCRIBE {url} RTSP/1.0").Head);
            var setup = client.Request($"SETUP {url}/trackID=0 RTSP/1.0\r\nTransport: RTP/AVP;unicast;client_port={port}-{port + 1}");
            Assert.StartsWith("RTSP/1.0 200", setup.Head);
            Assert.Contains("server_port=", setup.Head);
            string session = client.Header(setup.Head, "Session")!.Split(';')[0];
            Assert.StartsWith("RTSP/1.0 200", client.Request($"PLAY {url} RTSP/1.0\r\nSession: {session}").Head);
            using var timeout = new CancellationTokenSource(5000);
            var pkt = (await rtp.ReceiveAsync(timeout.Token)).Buffer;
            Assert.Equal(96, pkt[1] & 0x7F);
            Assert.Equal(7, pkt[12] & 0x1F);
        }
        finally
        {
            cts.Cancel();
            await feed;
        }
    }

    [Fact]
    public void Auth_RequiredWhenConfigured()
    {
        using var server = new RtspServerOutput();
        Assert.True(server.Start(new RtspServerOptions
        {
            Port = 0, LocalhostOnly = true, AuthMode = RtspAuthMode.Basic, Username = "u", Password = "p4ss",
        }), server.Status);
        server.OnVideoConfig(FakeConfig());
        using var client = new MiniRtspClient(server.BoundPort);
        string url = $"rtsp://127.0.0.1:{server.BoundPort}/phonecam";
        var r1 = client.Request($"DESCRIBE {url} RTSP/1.0");
        Assert.StartsWith("RTSP/1.0 401", r1.Head);
        Assert.Contains("WWW-Authenticate: Basic realm=\"PhoneCam\"", r1.Head);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p4ss"));
        Assert.StartsWith("RTSP/1.0 200", client.Request($"DESCRIBE {url} RTSP/1.0\r\nAuthorization: Basic {auth}").Head);
        Assert.StartsWith("RTSP/1.0 404", client.Request($"DESCRIBE rtsp://127.0.0.1:{server.BoundPort}/inna RTSP/1.0").Head);
    }

    [Fact]
    public void PortInUse_GivesPolishErrorStatus()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            using var server = new RtspServerOutput();
            Assert.False(server.Start(new RtspServerOptions { Port = port, LocalhostOnly = true }));
            Assert.Equal(OutputState.Error, server.State);
            Assert.Contains("zajęty", server.Status);
            Assert.False(server.IsRunning);
        }
        finally { blocker.Stop(); }
    }

    [Fact]
    public void CodecChange_DisconnectsClients()
    {
        using var server = new RtspServerOutput();
        Assert.True(server.Start(new RtspServerOptions { Port = 0, LocalhostOnly = true }));
        server.OnVideoConfig(FakeConfig());
        using var client = new MiniRtspClient(server.BoundPort);
        string url = $"rtsp://127.0.0.1:{server.BoundPort}/phonecam";
        Assert.StartsWith("RTSP/1.0 200", client.Request($"DESCRIBE {url} RTSP/1.0").Head);
        server.OnVideoConfig(FakeConfig() with { ConfigId = 2, Codec = VideoCodec.H265 });
        Assert.True(client.WaitForClose(3000), "klient nie został rozłączony po zmianie kodeka");
    }

    /// <summary>Prawdziwy klient RTSP z libavformat (ten sam co w ffplay i OBS) odczytuje kodek i rozdzielczość.</summary>
    [Theory]
    [InlineData("tcp")]
    [InlineData("udp")]
    public async Task FFmpegRtspClient_SeesH264Stream(string transport)
    {
        var stream = TestMedia.H264Stream();
        Assert.True(stream != null, "Brak działającego enkodera H.264 w FFmpeg (h264_mf) – nie można zbudować strumienia testowego");
        using var server = new RtspServerOutput();
        Assert.True(server.Start(new RtspServerOptions { Port = 0, LocalhostOnly = true }), server.Status);
        var cfg = stream!.Config();
        server.OnVideoConfig(cfg);
        using var cts = new CancellationTokenSource();
        var feed = Task.Run(async () =>
        {
            for (int loop = 0; !cts.IsCancellationRequested; loop++)
            {
                foreach (var (data, key, ts) in stream.Frames)
                {
                    if (cts.IsCancellationRequested) break;
                    long t = ts + loop * stream.Frames.Count * 33_333L;
                    server.OnVideoPacket(new VideoPacket(t, key, data, 0, cfg.ConfigId));
                    try { await Task.Delay(1000 / stream.Fps, cts.Token); } catch (OperationCanceledException) { }
                }
            }
        });
        try
        {
            var info = await Task.Run(() => TestMedia.Probe($"rtsp://127.0.0.1:{server.BoundPort}/phonecam",
                new Dictionary<string, string> { ["rtsp_transport"] = transport }, 15_000));
            var v = info.Single(s => s.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
            Assert.Equal(AVCodecID.AV_CODEC_ID_H264, v.Codec);
            Assert.Equal(stream.Width, v.Width);
            Assert.Equal(stream.Height, v.Height);
        }
        finally
        {
            cts.Cancel();
            await feed;
        }
    }
}
