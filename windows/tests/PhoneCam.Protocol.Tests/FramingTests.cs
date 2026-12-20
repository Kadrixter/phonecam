using System.Buffers.Binary;
using System.Text;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Protocol.Tests;

public class ControlFramingTests
{
    private const string PingVectorHex =
        "00000028" + "7b2276223a312c2274797065223a2270696e67222c226964223a352c22745f7063223a313030307d";

    [Fact]
    public void Encode_PingMatchesSpecVector()
    {
        var frame = ControlFrameCodec.Encode(new PingMessage { Id = 5, TPc = 1000 });
        Assert.Equal(PingVectorHex, Convert.ToHexString(frame).ToLowerInvariant());
    }

    [Fact]
    public async Task Read_SpecVector()
    {
        using var ms = new MemoryStream(Convert.FromHexString(PingVectorHex));
        var env = await ControlFrameCodec.ReadEnvelopeAsync(ms);
        Assert.NotNull(env);
        Assert.Equal("ping", env!.Type);
        Assert.Equal(5, env.Id);
        Assert.Null(env.Re);
        Assert.Equal(1, env.V);
        Assert.Equal(1000, env.As<PingMessage>().TPc);
        Assert.Null(await ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_TwoFramesBackToBack()
    {
        var a = ControlFrameCodec.Encode(new OkMessage { Re = 1 });
        var b = ControlFrameCodec.Encode(new ByeMessage { Reason = "user_stop" });
        using var ms = new MemoryStream(a.Concat(b).ToArray());
        Assert.Equal("ok", (await ControlFrameCodec.ReadEnvelopeAsync(ms))!.Type);
        var bye = await ControlFrameCodec.ReadEnvelopeAsync(ms);
        Assert.Equal("user_stop", bye!.As<ByeMessage>().Reason);
    }

    [Fact]
    public async Task Read_EmptyStream_ReturnsNull()
    {
        using var ms = new MemoryStream();
        Assert.Null(await ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_TruncatedHeader_Throws()
    {
        using var ms = new MemoryStream(new byte[] { 0, 0 });
        await Assert.ThrowsAsync<ProtocolFormatException>(() => ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_TruncatedBody_Throws()
    {
        var frame = Convert.FromHexString(PingVectorHex);
        using var ms = new MemoryStream(frame[..^5]);
        await Assert.ThrowsAsync<ProtocolFormatException>(() => ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_ZeroLength_Throws()
    {
        using var ms = new MemoryStream(new byte[] { 0, 0, 0, 0 });
        await Assert.ThrowsAsync<ProtocolFormatException>(() => ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_TooLong_Throws()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, ProtocolConstants.MaxControlFrameLength + 1);
        using var ms = new MemoryStream(header);
        await Assert.ThrowsAsync<ProtocolFormatException>(() => ControlFrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Read_MaxLength_Accepted()
    {
        var json = new byte[ProtocolConstants.MaxControlFrameLength];
        var prefix = Encoding.UTF8.GetBytes("{\"v\":1,\"type\":\"x\",\"pad\":\"");
        json.AsSpan().Fill((byte)'a');
        prefix.CopyTo(json, 0);
        json[^2] = (byte)'"';
        json[^1] = (byte)'}';
        using var ms = new MemoryStream(ControlFrameCodec.Encode(json));
        var env = await ControlFrameCodec.ReadEnvelopeAsync(ms);
        Assert.Equal("x", env!.Type);
    }

    [Fact]
    public void Encode_TooLong_Throws()
    {
        Assert.Throws<ProtocolFormatException>(() => ControlFrameCodec.Encode(new byte[ProtocolConstants.MaxControlFrameLength + 1]));
    }

    [Fact]
    public void Parse_InvalidJson_Throws()
    {
        Assert.Throws<ProtocolFormatException>(() => ControlEnvelope.Parse("{nie json"u8.ToArray()));
        Assert.Throws<ProtocolFormatException>(() => ControlEnvelope.Parse("[1,2]"u8.ToArray()));
        Assert.Throws<ProtocolFormatException>(() => ControlEnvelope.Parse("{\"v\":1}"u8.ToArray()));
    }
}

public class VideoFramingTests
{
    private const string FrameVectorHex = "03" + "0000011f71fb04cb" + "00000004" + "00000001";

    [Fact]
    public void Encode_MatchesSpecVector()
    {
        var frame = VideoFrameWriter.Encode(VideoFrameType.VideoFrame, 1234567890123, new byte[] { 0, 0, 0, 1 });
        Assert.Equal(FrameVectorHex, Convert.ToHexString(frame).ToLowerInvariant());
    }

    [Fact]
    public void Read_SpecVector_Sync()
    {
        using var ms = new MemoryStream(Convert.FromHexString(FrameVectorHex));
        var r = new VideoFrameReader(ms);
        var f = r.Read();
        Assert.NotNull(f);
        Assert.Equal(VideoFrameType.VideoFrame, f!.Value.Type);
        Assert.Equal(1234567890123, f.Value.TimestampUs);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, f.Value.Payload);
        Assert.Null(r.Read());
        Assert.Equal(17, r.BytesRead);
    }

    [Fact]
    public async Task Read_SpecVector_Async()
    {
        using var ms = new MemoryStream(Convert.FromHexString(FrameVectorHex));
        var r = new VideoFrameReader(ms);
        var f = await r.ReadAsync();
        Assert.Equal(1234567890123, f!.Value.TimestampUs);
        Assert.Null(await r.ReadAsync());
    }

    [Fact]
    public void Read_UnknownTypeIsSkipped()
    {
        var unknown = VideoFrameWriter.Encode(0x55, 1, new byte[100_000]);
        var hb = VideoFrameWriter.Encode(VideoFrameType.Heartbeat, 2, ReadOnlySpan<byte>.Empty);
        using var ms = new MemoryStream(unknown.Concat(hb).ToArray());
        var r = new VideoFrameReader(ms);
        var f = r.Read();
        Assert.Equal(VideoFrameType.Heartbeat, f!.Value.Type);
        Assert.Equal(2, f.Value.TimestampUs);
        Assert.Empty(f.Value.Payload);
        Assert.Equal(1, r.SkippedFrames);
    }

    [Fact]
    public async Task ReadAsync_UnknownTypeIsSkipped()
    {
        var unknown = VideoFrameWriter.Encode(0x42, 1, new byte[10]);
        var eos = VideoFrameWriter.Encode(VideoFrameType.EndOfStream, 3, ReadOnlySpan<byte>.Empty);
        using var ms = new MemoryStream(unknown.Concat(eos).ToArray());
        var r = new VideoFrameReader(ms);
        Assert.Equal(VideoFrameType.EndOfStream, (await r.ReadAsync())!.Value.Type);
        Assert.Equal(1, r.SkippedFrames);
    }

    [Fact]
    public void Read_TruncatedHeader_Throws()
    {
        using var ms = new MemoryStream(Convert.FromHexString(FrameVectorHex)[..7]);
        Assert.Throws<ProtocolFormatException>(() => new VideoFrameReader(ms).Read());
    }

    [Fact]
    public void Read_TruncatedPayload_Throws()
    {
        using var ms = new MemoryStream(Convert.FromHexString(FrameVectorHex)[..15]);
        Assert.Throws<ProtocolFormatException>(() => new VideoFrameReader(ms).Read());
    }

    [Fact]
    public async Task ReadAsync_TruncatedPayload_Throws()
    {
        using var ms = new MemoryStream(Convert.FromHexString(FrameVectorHex)[..15]);
        await Assert.ThrowsAsync<ProtocolFormatException>(async () => await new VideoFrameReader(ms).ReadAsync());
    }

    [Fact]
    public void Read_TooLarge_Throws()
    {
        var header = new byte[13];
        header[0] = 0x03;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(9), ProtocolConstants.MaxVideoPayload + 1);
        using var ms = new MemoryStream(header);
        Assert.Throws<ProtocolFormatException>(() => new VideoFrameReader(ms).Read());
    }

    [Fact]
    public void Read_ExactlyMaxSize_Accepted()
    {
        var frame = VideoFrameWriter.Encode(VideoFrameType.VideoKey, 7, new byte[ProtocolConstants.MaxVideoPayload]);
        using var ms = new MemoryStream(frame);
        var f = new VideoFrameReader(ms).Read();
        Assert.Equal(ProtocolConstants.MaxVideoPayload, f!.Value.Payload.Length);
    }

    [Fact]
    public void Read_PayloadIsFreshArray()
    {
        var a = VideoFrameWriter.Encode(VideoFrameType.VideoFrame, 1, new byte[] { 1, 2, 3 });
        var b = VideoFrameWriter.Encode(VideoFrameType.VideoFrame, 2, new byte[] { 4, 5, 6 });
        using var ms = new MemoryStream(a.Concat(b).ToArray());
        var r = new VideoFrameReader(ms);
        var f1 = r.Read()!.Value;
        var f2 = r.Read()!.Value;
        Assert.NotSame(f1.Payload, f2.Payload);
        Assert.Equal(new byte[] { 1, 2, 3 }, f1.Payload);
    }

    [Fact]
    public void VideoConfig_ParsesSpecExample()
    {
        var json = """{"config_id":3,"codec":"h264","width":1920,"height":1080,"fps":30,"bitrate":8000000,"hdr":false,"transfer":"sdr","primaries":"bt709","range":"limited","rotation":0,"mirror":false}"""u8;
        var csd = new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        var payload = VideoFrameWriter.BuildConfigPayload(json, csd);
        var cfg = VideoFrameReader.ParseVideoConfig(payload);
        Assert.Equal(3, cfg.ConfigId);
        Assert.Equal(VideoCodec.H264, cfg.Codec);
        Assert.Equal(1920, cfg.Width);
        Assert.Equal(1080, cfg.Height);
        Assert.Equal(30, cfg.Fps);
        Assert.Equal(8_000_000, cfg.Bitrate);
        Assert.False(cfg.Hdr);
        Assert.Equal("sdr", cfg.Transfer);
        Assert.Equal("bt709", cfg.Primaries);
        Assert.Equal("limited", cfg.Range);
        Assert.Equal(csd, cfg.CodecConfig);
    }

    [Fact]
    public void VideoConfig_RoundTripHevcHdr()
    {
        var c = new VideoStreamConfig(7, VideoCodec.H265, 3840, 2160, 60, 40_000_000, true, "hlg", "bt2020", "limited", 90, true,
            new byte[] { 0, 0, 0, 1, 0x40, 1 });
        var parsed = VideoFrameReader.ParseVideoConfig(VideoFrameWriter.BuildVideoConfigPayload(c));
        Assert.Equal(c.ConfigId, parsed.ConfigId);
        Assert.Equal(c.Codec, parsed.Codec);
        Assert.Equal(c.Transfer, parsed.Transfer);
        Assert.Equal(90, parsed.Rotation);
        Assert.True(parsed.Mirror);
        Assert.Equal(c.CodecConfig, parsed.CodecConfig);
    }

    [Fact]
    public void VideoConfig_MissingOptionalFieldsUseDefaults()
    {
        var payload = VideoFrameWriter.BuildConfigPayload("""{"config_id":1,"codec":"h265","width":1280,"height":720,"fps":30,"bitrate":1}"""u8, ReadOnlySpan<byte>.Empty);
        var cfg = VideoFrameReader.ParseVideoConfig(payload);
        Assert.Equal("sdr", cfg.Transfer);
        Assert.Equal("bt709", cfg.Primaries);
        Assert.Equal("limited", cfg.Range);
        Assert.Empty(cfg.CodecConfig);
    }

    [Fact]
    public void VideoConfig_Invalid_Throws()
    {
        Assert.Throws<ProtocolFormatException>(() => VideoFrameReader.ParseVideoConfig(new byte[] { 0 }));
        Assert.Throws<ProtocolFormatException>(() => VideoFrameReader.ParseVideoConfig(new byte[] { 0, 50, (byte)'{' }));
        Assert.Throws<ProtocolFormatException>(() => VideoFrameReader.ParseVideoConfig(
            VideoFrameWriter.BuildConfigPayload("""{"codec":"vp9","width":1,"height":1}"""u8, ReadOnlySpan<byte>.Empty)));
        Assert.Throws<ProtocolFormatException>(() => VideoFrameReader.ParseVideoConfig(
            VideoFrameWriter.BuildConfigPayload("nie json"u8, ReadOnlySpan<byte>.Empty)));
    }

    [Fact]
    public void AudioConfig_Parses()
    {
        var payload = VideoFrameWriter.BuildConfigPayload("""{"codec":"aac","sample_rate":48000,"channels":1,"bitrate":128000}"""u8,
            new byte[] { 0x11, 0x88 });
        var a = VideoFrameReader.ParseAudioConfig(payload);
        Assert.Equal("aac", a.Codec);
        Assert.Equal(48000, a.SampleRate);
        Assert.Equal(1, a.Channels);
        Assert.Equal(128000, a.Bitrate);
        Assert.Equal(new byte[] { 0x11, 0x88 }, a.AudioSpecificConfig);
    }
}
