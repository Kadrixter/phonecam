using System.Buffers.Binary;

namespace PhoneCam.Protocol;

/// <summary>
/// Zapis ramek kanału wideo (strona telefonu). Na PC używany przez testy i symulator telefonu.
/// </summary>
public static class VideoFrameWriter
{
    /// <summary>Koduje ramkę: nagłówek 13 B + payload.</summary>
    public static byte[] Encode(byte type, long timestampUs, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ProtocolConstants.MaxVideoPayload)
            throw new ArgumentException("Payload ramki wideo przekracza 16 MiB.", nameof(payload));
        var frame = new byte[ProtocolConstants.VideoHeaderSize + payload.Length];
        frame[0] = type;
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(1), timestampUs);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(ProtocolConstants.VideoHeaderSize));
        return frame;
    }

    public static byte[] Encode(VideoFrameType type, long timestampUs, ReadOnlySpan<byte> payload) =>
        Encode((byte)type, timestampUs, payload);

    public static async Task WriteAsync(Stream stream, VideoFrameType type, long timestampUs, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        await stream.WriteAsync(Encode(type, timestampUs, payload.Span), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Payload VIDEO_CONFIG z konfiguracji (JSON wg 3.2 + CSD).</summary>
    public static byte[] BuildVideoConfigPayload(VideoStreamConfig c) => BuildConfigPayload(
        ProtocolJson.SerializeToUtf8(new VideoFrameReader.VideoConfigJson
        {
            ConfigId = c.ConfigId,
            Codec = Codecs.ToWire(c.Codec),
            Width = c.Width,
            Height = c.Height,
            Fps = c.Fps,
            Bitrate = c.Bitrate,
            Hdr = c.Hdr,
            Transfer = c.Transfer,
            Primaries = c.Primaries,
            Range = c.Range,
            Rotation = c.Rotation,
            Mirror = c.Mirror,
        }), c.CodecConfig);

    /// <summary>Payload AUDIO_CONFIG (JSON wg 3.4 + AudioSpecificConfig).</summary>
    public static byte[] BuildAudioConfigPayload(AudioStreamConfig c) => BuildConfigPayload(
        ProtocolJson.SerializeToUtf8(new VideoFrameReader.AudioConfigJson
        {
            Codec = c.Codec,
            SampleRate = c.SampleRate,
            Channels = c.Channels,
            Bitrate = c.Bitrate,
        }), c.AudioSpecificConfig);

    /// <summary>[json_len u16][JSON][dane].</summary>
    public static byte[] BuildConfigPayload(ReadOnlySpan<byte> json, ReadOnlySpan<byte> tail)
    {
        if (json.Length is 0 or > ushort.MaxValue) throw new ArgumentException("Zła długość JSON konfiguracji.", nameof(json));
        var p = new byte[2 + json.Length + tail.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, (ushort)json.Length);
        json.CopyTo(p.AsSpan(2));
        tail.CopyTo(p.AsSpan(2 + json.Length));
        return p;
    }
}
