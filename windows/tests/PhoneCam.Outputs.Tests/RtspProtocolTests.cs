using System.Text;
using PhoneCam.Outputs.Common;
using PhoneCam.Outputs.Rtsp;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Outputs.Tests;

public class RtspProtocolTests
{
    [Fact]
    public void Sdp_H264_HasSpropAndProfileLevelId()
    {
        var cfg = new VideoStreamConfig(1, VideoCodec.H264, 1280, 720, 30, 4_000_000, false, "sdr", "bt709", "limited", 0, false, TestMedia.KnownCsd);
        var sdp = SdpBuilder.Build(cfg, null, "192.168.1.10", 42);
        Assert.Contains("m=video 0 RTP/AVP 96\r\n", sdp);
        Assert.Contains("a=rtpmap:96 H264/90000\r\n", sdp);
        Assert.Contains("a=fmtp:96 packetization-mode=1;profile-level-id=42001E;sprop-parameter-sets=Z0IAHpWoKA9k,aM48gA==\r\n", sdp);
        Assert.Contains("a=control:trackID=0\r\n", sdp);
        Assert.Contains("o=- 42 1 IN IP4 192.168.1.10\r\n", sdp);
        Assert.DoesNotContain("m=audio", sdp);
        Assert.StartsWith("v=0\r\n", sdp);
    }

    [Fact]
    public void Sdp_WithAudio_HasMpeg4Generic()
    {
        var cfg = new VideoStreamConfig(1, VideoCodec.H264, 640, 480, 30, 0, false, "sdr", "bt709", "limited", 0, false, TestMedia.KnownCsd);
        var audio = new AudioStreamConfig("aac", 48000, 1, 128000, TestMedia.AscLc48kMono);
        var sdp = SdpBuilder.Build(cfg, audio, "127.0.0.1", 1);
        Assert.Contains("m=audio 0 RTP/AVP 97\r\n", sdp);
        Assert.Contains("a=rtpmap:97 MPEG4-GENERIC/48000/1\r\n", sdp);
        Assert.Contains("mode=AAC-hbr;sizelength=13;indexlength=3;indexdeltalength=3;config=1188", sdp);
        Assert.Contains("a=control:trackID=1\r\n", sdp);
    }

    [Fact]
    public void Sdp_H265_HasVpsSpsPpsAndProfile()
    {
        // VPS/SPS/PPS z enkodera HEVC Main 4.0 (prawdziwe nagłówki, skrócone ciała nie są potrzebne do fmtp).
        byte[] vps = { 0x40, 0x01, 0x0C, 0x01, 0xFF, 0xFF, 0x01, 0x60, 0x00, 0x00, 0x03, 0x00, 0x90, 0x00, 0x00, 0x03, 0x00, 0x00, 0x03, 0x00, 0x78, 0x95, 0x98, 0x09 };
        byte[] sps = { 0x42, 0x01, 0x01, 0x01, 0x60, 0x00, 0x00, 0x03, 0x00, 0x90, 0x00, 0x00, 0x03, 0x00, 0x00, 0x03, 0x00, 0x78, 0xA0, 0x03, 0xC0, 0x80, 0x10, 0xE5 };
        byte[] pps = { 0x44, 0x01, 0xC1, 0x72, 0xB4, 0x62, 0x40 };
        var csd = TestMedia.Concat(new byte[] { 0, 0, 0, 1 }, vps, new byte[] { 0, 0, 0, 1 }, sps, new byte[] { 0, 0, 0, 1 }, pps);
        var fmtp = SdpBuilder.H265Fmtp(csd);
        Assert.Contains("profile-id=1", fmtp);
        Assert.Contains("tier-flag=0", fmtp);
        Assert.Contains("level-id=120", fmtp);
        Assert.Contains("sprop-vps=" + Convert.ToBase64String(vps), fmtp);
        Assert.Contains("sprop-sps=" + Convert.ToBase64String(sps), fmtp);
        Assert.Contains("sprop-pps=" + Convert.ToBase64String(pps), fmtp);
    }

    [Fact]
    public void ProfileLevelId_FromSps()
    {
        Assert.Equal("42001E", NalTools.H264ProfileLevelId(TestMedia.KnownSps));
        Assert.Equal("640028", NalTools.H264ProfileLevelId(new byte[] { 0x67, 0x64, 0x00, 0x28, 0xAC }));
    }

    [Fact]
    public void Request_ParsesHeadersAndBody()
    {
        var raw = Encoding.ASCII.GetBytes("SET_PARAMETER rtsp://h/phonecam RTSP/1.0\r\nCSeq: 7\r\nSession: ABC;timeout=60\r\nContent-Length: 5\r\n\r\nhelloEXTRA");
        Assert.Equal(RtspParseResult.Ok, RtspRequest.TryParse(raw, out var req, out int consumed));
        Assert.Equal(raw.Length - 5, consumed);
        Assert.Equal("SET_PARAMETER", req!.Method);
        Assert.Equal("rtsp://h/phonecam", req.Uri);
        Assert.Equal(7, req.CSeq);
        Assert.Equal("ABC", req.SessionId);
        Assert.Equal("hello", Encoding.ASCII.GetString(req.Body));
    }

    [Fact]
    public void Request_IncompleteAndInvalid()
    {
        Assert.Equal(RtspParseResult.Incomplete, RtspRequest.TryParse(Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\n"), out _, out _));
        Assert.Equal(RtspParseResult.Incomplete, RtspRequest.TryParse(Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nContent-Length: 4\r\n\r\nab"), out _, out _));
        Assert.Equal(RtspParseResult.Invalid, RtspRequest.TryParse(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n\r\n"), out _, out _));
        Assert.Equal(RtspParseResult.Invalid, RtspRequest.TryParse(Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nbroken\r\n\r\n"), out _, out _));
    }

    [Fact]
    public void Response_HasStatusLineAndCSeq()
    {
        var bytes = new RtspResponse(200).With("Public", "OPTIONS").ToBytes(3);
        var text = Encoding.ASCII.GetString(bytes);
        Assert.StartsWith("RTSP/1.0 200 OK\r\nCSeq: 3\r\n", text);
        Assert.Contains("Public: OPTIONS\r\n", text);
        Assert.EndsWith("\r\n\r\n", text);
    }

    [Fact]
    public void Transport_ParsesTcpAndUdpOptions()
    {
        var list = RtspTransportSpec.ParseList("RTP/AVP/TCP;unicast;interleaved=2-3, RTP/AVP;unicast;client_port=5000-5001;mode=play");
        Assert.Equal(2, list.Count);
        Assert.True(list[0].IsTcp);
        Assert.Equal((2, 3), list[0].Interleaved);
        Assert.False(list[1].IsTcp);
        Assert.Equal((5000, 5001), list[1].ClientPort);
        Assert.True(RtspTransportSpec.ParseList("RTP/AVP;multicast")[0].Multicast);
    }

    [Fact]
    public void DigestAuth_VerifiesCorrectResponse()
    {
        var auth = new RtspAuthenticator(RtspAuthMode.Digest, "user", "secret");
        var challenge = auth.CreateChallenge();
        var p = RtspAuthenticator.ParseParams(challenge[7..]);
        string nonce = p["nonce"];
        string uri = "rtsp://127.0.0.1:8554/phonecam";
        string ha1 = RtspAuthenticator.Md5($"user:{RtspAuthenticator.Realm}:secret");
        string ha2 = RtspAuthenticator.Md5($"DESCRIBE:{uri}");
        string resp = RtspAuthenticator.Md5($"{ha1}:{nonce}:{ha2}");
        string header = $"Digest username=\"user\", realm=\"{RtspAuthenticator.Realm}\", nonce=\"{nonce}\", uri=\"{uri}\", response=\"{resp}\"";
        Assert.True(auth.Verify("DESCRIBE", header));
        Assert.False(auth.Verify("DESCRIBE", header.Replace(resp, new string('0', 32))));
        Assert.False(auth.Verify("DESCRIBE", header.Replace(nonce, "deadbeef")));

        string cnonce = "abc", nc = "00000001";
        string respQop = RtspAuthenticator.Md5($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}");
        Assert.True(auth.Verify("DESCRIBE", $"Digest username=\"user\", nonce=\"{nonce}\", uri=\"{uri}\", qop=auth, nc={nc}, cnonce=\"{cnonce}\", response=\"{respQop}\""));
    }

    [Fact]
    public void BasicAuth_Verifies()
    {
        var auth = new RtspAuthenticator(RtspAuthMode.Basic, "jan", "hasło");
        string ok = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("jan:hasło"));
        Assert.True(auth.Verify("DESCRIBE", ok));
        Assert.False(auth.Verify("DESCRIBE", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("jan:zle"))));
        Assert.False(auth.Verify("DESCRIBE", null));
    }

    [Fact]
    public void Options_Validation()
    {
        Assert.Null(new RtspServerOptions().Validate());
        Assert.NotNull(new RtspServerOptions { Path = "" }.Validate());
        Assert.NotNull(new RtspServerOptions { Path = "a b" }.Validate());
        Assert.NotNull(new RtspServerOptions { AuthMode = RtspAuthMode.Digest, Username = "x" }.Validate());
        Assert.NotNull(new RtspServerOptions { Port = 70000 }.Validate());
    }

    [Fact]
    public void DropToKeyQueue_DropsUntilKeyAndOnOverflow()
    {
        var q = new DropToKeyQueue<Unit>(1000, 3);
        Assert.False(q.Enqueue(new Unit(false, 10)));       // czeka na klatkę kluczową
        Assert.True(q.Enqueue(new Unit(true, 10)));
        Assert.True(q.Enqueue(new Unit(false, 10)));
        Assert.True(q.Enqueue(new Unit(false, 10)));
        Assert.False(q.Enqueue(new Unit(false, 10)));       // przepełnienie -> czyszczenie, czekanie na key
        Assert.Equal(0, q.Count);
        Assert.Equal(1, q.Overflows);
        Assert.True(q.Enqueue(new Unit(true, 10)));
        Assert.True(q.TryDequeue(out var u, 10));
        Assert.True(u!.IsKeyFrame);
        Assert.False(q.TryDequeue(out _, 10));
    }

    private sealed record Unit(bool IsKeyFrame, int Size) : IQueuedUnit
    {
        public bool IsVideo => true;
    }
}
