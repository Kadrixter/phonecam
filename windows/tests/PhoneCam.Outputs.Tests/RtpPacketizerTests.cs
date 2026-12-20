using System.Buffers.Binary;
using PhoneCam.Outputs.Common;
using PhoneCam.Outputs.Rtsp;
using PhoneCam.Outputs.Srt;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Outputs.Tests;

public class RtpPacketizerTests
{
    [Fact]
    public void SplitNals_HandlesThreeAndFourByteStartCodes()
    {
        var data = new byte[] { 0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 9, 9 };
        var nals = NalTools.SplitNals(data);
        Assert.Equal(3, nals.Count);
        Assert.Equal((4, 3), nals[0]);
        Assert.Equal((10, 2), nals[1]);
        Assert.Equal((16, 3), nals[2]);
    }

    [Fact]
    public void H264_SmallNal_IsSingleNalPacket_WithMarkerOnLast()
    {
        var au = TestMedia.Concat(TestMedia.FakeNal(0x06, 10, 1), TestMedia.FakeNal(0x41, 50, 2));
        var chunks = RtpPacketizer.PacketizeVideo(VideoCodec.H264, au);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(0x06, chunks[0].Payload[0]);
        Assert.False(chunks[0].Marker);
        Assert.Equal(0x41, chunks[1].Payload[0]);
        Assert.Equal(51, chunks[1].Payload.Length);
        Assert.True(chunks[1].Marker);
    }

    [Fact]
    public void H264_LargeNal_IsFuA_WithCorrectBits_AndReassembles()
    {
        var au = TestMedia.FakeNal(0x65, 5000, 3); // IDR, NRI = 3
        var nal = au.AsSpan(4).ToArray();
        var chunks = RtpPacketizer.PacketizeVideo(VideoCodec.H264, au, 1400);
        Assert.True(chunks.Count >= 4);
        var rebuilt = new List<byte> { (byte)((chunks[0].Payload[0] & 0xE0) | (chunks[0].Payload[1] & 0x1F)) };
        for (int i = 0; i < chunks.Count; i++)
        {
            var p = chunks[i].Payload;
            Assert.True(p.Length <= 1400);
            Assert.Equal(28, p[0] & 0x1F);           // typ FU-A
            Assert.Equal(0x60, p[0] & 0x60);         // NRI zachowane (0x65 -> 11)
            Assert.Equal(0, p[0] & 0x80);            // F = 0
            Assert.Equal(5, p[1] & 0x1F);            // oryginalny typ NAL
            Assert.Equal(i == 0, (p[1] & 0x80) != 0); // S
            Assert.Equal(i == chunks.Count - 1, (p[1] & 0x40) != 0); // E
            Assert.Equal(0, p[1] & 0x20);            // R
            Assert.Equal(i == chunks.Count - 1, chunks[i].Marker);
            rebuilt.AddRange(p.Skip(2));
        }
        Assert.Equal(nal, rebuilt.ToArray());
    }

    [Fact]
    public void H264_FuA_PreservesLowerNri()
    {
        var au = TestMedia.FakeNal(0x21, 3000, 4); // typ 1, NRI = 1
        var chunks = RtpPacketizer.PacketizeVideo(VideoCodec.H264, au, 1000);
        Assert.All(chunks, c => Assert.Equal(0x20 | 28, c.Payload[0]));
        Assert.All(chunks, c => Assert.Equal(1, c.Payload[1] & 0x1F));
    }

    [Fact]
    public void H265_LargeNal_IsFu_WithPayloadHdr()
    {
        // IDR_W_RADL (19): nagłówek 0x26 0x01 (LayerId 0, TID 1).
        var au = new byte[4 + 2 + 4000];
        au[3] = 1;
        au[4] = 0x26;
        au[5] = 0x01;
        new Random(5).NextBytes(au.AsSpan(6));
        for (int i = 6; i < au.Length; i++) if (au[i] == 0) au[i] = 7;
        var chunks = RtpPacketizer.PacketizeVideo(VideoCodec.H265, au, 1200);
        Assert.True(chunks.Count >= 4);
        var rebuilt = new List<byte> { 0x26, 0x01 };
        for (int i = 0; i < chunks.Count; i++)
        {
            var p = chunks[i].Payload;
            Assert.True(p.Length <= 1200);
            Assert.Equal(49, (p[0] >> 1) & 0x3F);     // typ FU w PayloadHdr
            Assert.Equal(0, p[0] & 0x80);             // F
            Assert.Equal(0, p[0] & 0x01);             // najstarszy bit LayerId
            Assert.Equal(0x01, p[1]);                 // LayerId (reszta) + TID bez zmian
            Assert.Equal(19, p[2] & 0x3F);            // FuType = oryginalny typ
            Assert.Equal(i == 0, (p[2] & 0x80) != 0);
            Assert.Equal(i == chunks.Count - 1, (p[2] & 0x40) != 0);
            Assert.Equal(i == chunks.Count - 1, chunks[i].Marker);
            rebuilt.AddRange(p.Skip(3));
        }
        Assert.Equal(au.AsSpan(4).ToArray(), rebuilt.ToArray());
    }

    [Fact]
    public void H265_SmallNal_IsSinglePacket()
    {
        var au = new byte[] { 0, 0, 0, 1, 0x40, 0x01, 0x0C, 0x01, 0xFF };
        var chunks = RtpPacketizer.PacketizeVideo(VideoCodec.H265, au);
        Assert.Single(chunks);
        Assert.Equal(new byte[] { 0x40, 0x01, 0x0C, 0x01, 0xFF }, chunks[0].Payload);
        Assert.True(chunks[0].Marker);
    }

    [Fact]
    public void Aac_SingleAu_HasAuHeader()
    {
        var frame = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var chunks = RtpPacketizer.PacketizeAac(frame);
        Assert.Single(chunks);
        var p = chunks[0].Payload;
        Assert.Equal(16, BinaryPrimitives.ReadUInt16BigEndian(p));            // AU-headers-length (bity)
        Assert.Equal(300, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) >> 3); // AU-size
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) & 7);    // AU-Index
        Assert.Equal(frame, p.Skip(4).ToArray());
        Assert.True(chunks[0].Marker);
    }

    [Fact]
    public void Aac_LargeAu_IsFragmented_WithFullSizeInEachHeader()
    {
        var frame = Enumerable.Range(0, 2500).Select(i => (byte)(i * 7)).ToArray();
        var chunks = RtpPacketizer.PacketizeAac(frame, 1000);
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(2500, BinaryPrimitives.ReadUInt16BigEndian(c.Payload.AsSpan(2)) >> 3));
        Assert.Equal(new[] { false, false, true }, chunks.Select(c => c.Marker).ToArray());
        Assert.Equal(frame, chunks.SelectMany(c => c.Payload.Skip(4)).ToArray());
    }

    [Fact]
    public void RtpHeader_IsCorrect()
    {
        var h = new byte[12];
        RtpPacketizer.WriteHeader(h, 96, true, 0xABCD, 0x01020304, 0xDEADBEEF);
        Assert.Equal(new byte[] { 0x80, 0xE0, 0xAB, 0xCD, 1, 2, 3, 4, 0xDE, 0xAD, 0xBE, 0xEF }, h);
    }

    [Fact]
    public void SenderReport_IsValidCompoundPacket()
    {
        var sr = RtpPacketizer.BuildSenderReport(0x11223344, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1234, 10, 5000, "pc");
        Assert.Equal(200, sr[1]);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(sr.AsSpan(2)));
        Assert.Equal(1234u, BinaryPrimitives.ReadUInt32BigEndian(sr.AsSpan(16)));
        Assert.Equal(202, sr[29]);
        int sdesWords = BinaryPrimitives.ReadUInt16BigEndian(sr.AsSpan(30)) + 1;
        Assert.Equal(sr.Length, 28 + sdesWords * 4);
        Assert.Equal(0, sr.Length % 4);
    }

    [Fact]
    public void WithParameterSets_PrependsOnlyForKeyFramesWithoutSps()
    {
        var ps = NalTools.ParameterSets(VideoCodec.H264, TestMedia.KnownCsd);
        Assert.Equal(2, ps.Count);
        var idr = TestMedia.FakeNal(0x65, 20, 6);
        var withPs = NalTools.WithParameterSets(VideoCodec.H264, idr, true, ps).ToArray();
        var nals = NalTools.ExtractNals(withPs);
        Assert.Equal(new[] { 7, 8, 5 }, nals.Select(n => NalTools.H264Type(n[0])).ToArray());
        Assert.Same(idr, GetArray(NalTools.WithParameterSets(VideoCodec.H264, idr, false, ps)));
        Assert.Equal(withPs.Length, NalTools.WithParameterSets(VideoCodec.H264, withPs, true, ps).Length);
    }

    private static byte[]? GetArray(ReadOnlyMemory<byte> m) =>
        System.Runtime.InteropServices.MemoryMarshal.TryGetArray(m, out var seg) ? seg.Array : null;

    [Fact]
    public void Adts_HeaderFromAsc()
    {
        var p = Adts.ParseAudioSpecificConfig(TestMedia.AscLc48kMono, 48000, 1);
        Assert.Equal(new Adts.AdtsParams(1, 3, 1), p);
        var framed = Adts.Wrap(p, new byte[100]);
        Assert.Equal(107, framed.Length);
        Assert.Equal(0xFF, framed[0]);
        Assert.Equal(0xF1, framed[1]);
        int len = ((framed[3] & 3) << 11) | (framed[4] << 3) | (framed[5] >> 5);
        Assert.Equal(107, len);
        Assert.Equal(1, framed[2] >> 6);                  // profil LC
        Assert.Equal(3, (framed[2] >> 2) & 0xF);          // 48 kHz
        Assert.Equal(1, ((framed[2] & 1) << 2) | (framed[3] >> 6)); // mono
    }

    [Fact]
    public void MediaTimeline_StartsAtZero_AndSurvivesClockJump()
    {
        var t = new MediaTimeline();
        Assert.Equal(0, t.ToMediaUs(1_000_000_000));
        Assert.Equal(33_000, t.ToMediaUs(1_000_033_000));
        long afterJump = t.ToMediaUs(5_000);           // telefon z innym zegarem
        Assert.True(afterJump > 33_000);
        Assert.Equal(afterJump + 20_000, t.ToMediaUs(25_000));
    }
}
