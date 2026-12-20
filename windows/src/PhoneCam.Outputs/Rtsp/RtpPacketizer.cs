using System.Buffers.Binary;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Rtsp;

/// <summary>Ładunek jednego pakietu RTP (bez 12-bajtowego nagłówka) i bit M.</summary>
public readonly record struct RtpChunk(byte[] Payload, bool Marker);

/// <summary>
/// Pakietyzacja RTP: H.264 (RFC 6184: single NAL + FU-A), H.265 (RFC 7798: single NAL + FU)
/// i AAC (RFC 3640: mpeg4-generic, AAC-hbr).
/// </summary>
public static class RtpPacketizer
{
    /// <summary>Domyślny maksymalny rozmiar ładunku RTP (mieści się w MTU 1500 z nagłówkami IP/UDP/RTP).</summary>
    public const int DefaultMaxPayload = 1400;

    /// <summary>Pakietyzuje access unit wideo (Annex-B). Bit M ustawiony w ostatnim pakiecie AU.</summary>
    public static List<RtpChunk> PacketizeVideo(VideoCodec codec, ReadOnlySpan<byte> accessUnit, int maxPayload = DefaultMaxPayload)
    {
        var chunks = new List<RtpChunk>();
        var nals = NalTools.SplitNals(accessUnit);
        for (int i = 0; i < nals.Count; i++)
        {
            var nal = accessUnit.Slice(nals[i].Offset, nals[i].Length);
            bool last = i == nals.Count - 1;
            if (codec == VideoCodec.H264) PacketizeH264Nal(nal, last, maxPayload, chunks);
            else PacketizeH265Nal(nal, last, maxPayload, chunks);
        }
        return chunks;
    }

    /// <summary>H.264: NAL w jednym pakiecie albo FU-A (typ 28) z bitami S/E i zachowanym NRI.</summary>
    public static void PacketizeH264Nal(ReadOnlySpan<byte> nal, bool lastNalOfAu, int maxPayload, List<RtpChunk> output)
    {
        if (nal.Length == 0) return;
        if (nal.Length <= maxPayload)
        {
            output.Add(new RtpChunk(nal.ToArray(), lastNalOfAu));
            return;
        }
        byte header = nal[0];
        byte fuIndicator = (byte)((header & 0xE0) | 28);
        byte type = (byte)(header & 0x1F);
        var data = nal[1..];
        int maxFragment = maxPayload - 2;
        int pos = 0;
        while (pos < data.Length)
        {
            int len = Math.Min(maxFragment, data.Length - pos);
            bool start = pos == 0;
            bool end = pos + len == data.Length;
            var p = new byte[2 + len];
            p[0] = fuIndicator;
            p[1] = (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | type);
            data.Slice(pos, len).CopyTo(p.AsSpan(2));
            output.Add(new RtpChunk(p, end && lastNalOfAu));
            pos += len;
        }
    }

    /// <summary>H.265: NAL w jednym pakiecie albo FU (typ 49): PayloadHdr (2 B) + FU header (S/E/typ).</summary>
    public static void PacketizeH265Nal(ReadOnlySpan<byte> nal, bool lastNalOfAu, int maxPayload, List<RtpChunk> output)
    {
        if (nal.Length < 2) return;
        if (nal.Length <= maxPayload)
        {
            output.Add(new RtpChunk(nal.ToArray(), lastNalOfAu));
            return;
        }
        // PayloadHdr: F i LayerId z oryginału, typ = 49; drugi bajt (reszta LayerId + TID) bez zmian.
        byte ph0 = (byte)((nal[0] & 0x81) | (49 << 1));
        byte ph1 = nal[1];
        byte type = (byte)((nal[0] >> 1) & 0x3F);
        var data = nal[2..];
        int maxFragment = maxPayload - 3;
        int pos = 0;
        while (pos < data.Length)
        {
            int len = Math.Min(maxFragment, data.Length - pos);
            bool start = pos == 0;
            bool end = pos + len == data.Length;
            var p = new byte[3 + len];
            p[0] = ph0;
            p[1] = ph1;
            p[2] = (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | type);
            data.Slice(pos, len).CopyTo(p.AsSpan(3));
            output.Add(new RtpChunk(p, end && lastNalOfAu));
            pos += len;
        }
    }

    /// <summary>
    /// AAC wg RFC 3640 (AAC-hbr: sizelength=13, indexlength=3): AU-headers-length (16 bitów) + AU-header
    /// + dane. Za duży AU dzielony na fragmenty (każdy z AU-size całego AU), M tylko w ostatnim.
    /// </summary>
    public static List<RtpChunk> PacketizeAac(ReadOnlySpan<byte> frame, int maxPayload = DefaultMaxPayload)
    {
        var chunks = new List<RtpChunk>();
        if (frame.Length == 0) return chunks;
        if (frame.Length > 0x1FFF) throw new ArgumentException("Ramka AAC za duża dla sizelength=13", nameof(frame));
        int maxFragment = maxPayload - 4;
        int pos = 0;
        while (pos < frame.Length)
        {
            int len = Math.Min(maxFragment, frame.Length - pos);
            var p = new byte[4 + len];
            BinaryPrimitives.WriteUInt16BigEndian(p, 16);                         // AU-headers-length w bitach
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)(frame.Length << 3)); // AU-size, AU-Index = 0
            frame.Slice(pos, len).CopyTo(p.AsSpan(4));
            pos += len;
            chunks.Add(new RtpChunk(p, pos == frame.Length));
        }
        return chunks;
    }

    /// <summary>Zapisuje 12-bajtowy nagłówek RTP (V=2, bez CSRC i rozszerzeń).</summary>
    public static void WriteHeader(Span<byte> dst, byte payloadType, bool marker, ushort sequence, uint timestamp, uint ssrc)
    {
        dst[0] = 0x80;
        dst[1] = (byte)((marker ? 0x80 : 0) | (payloadType & 0x7F));
        BinaryPrimitives.WriteUInt16BigEndian(dst[2..], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(dst[4..], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(dst[8..], ssrc);
    }

    /// <summary>
    /// Złożony pakiet RTCP: Sender Report (bez bloków odbiorców) + SDES z CNAME.
    /// Pozwala klientom zsynchronizować audio z wideo.
    /// </summary>
    public static byte[] BuildSenderReport(uint ssrc, DateTime ntpTimeUtc, uint rtpTimestamp, uint packetCount, uint octetCount, string cname)
    {
        var cn = System.Text.Encoding.ASCII.GetBytes(cname.Length > 255 ? cname[..255] : cname);
        int sdesItems = 2 + cn.Length + 1;                  // CNAME + bajt END
        int sdesChunk = 4 + ((sdesItems + 3) & ~3);         // SSRC + elementy wyrównane do 32 bitów
        var p = new byte[28 + 4 + sdesChunk];
        p[0] = 0x80;
        p[1] = 200;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), ssrc);
        var (sec, frac) = ToNtp(ntpTimeUtc);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(8), sec);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(12), frac);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(16), rtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(20), packetCount);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(24), octetCount);
        int s = 28;
        p[s] = 0x81;
        p[s + 1] = 202;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(s + 2), (ushort)(sdesChunk / 4));
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(s + 4), ssrc);
        p[s + 8] = 1;
        p[s + 9] = (byte)cn.Length;
        cn.CopyTo(p, s + 10);
        return p;
    }

    private static (uint Seconds, uint Fraction) ToNtp(DateTime utc)
    {
        var epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long ticks = (utc - epoch).Ticks;
        long seconds = ticks / TimeSpan.TicksPerSecond;
        long rem = ticks % TimeSpan.TicksPerSecond;
        uint fraction = (uint)((rem << 32) / TimeSpan.TicksPerSecond);
        return ((uint)seconds, fraction);
    }
}
