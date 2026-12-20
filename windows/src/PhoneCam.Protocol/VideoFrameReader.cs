using System.Buffers.Binary;
using System.Text.Json;

namespace PhoneCam.Protocol;

/// <summary>Typy ramek kanału wideo (PROTOCOL.md 3.1).</summary>
public enum VideoFrameType : byte
{
    VideoConfig = 0x01,
    VideoKey = 0x02,
    VideoFrame = 0x03,
    AudioConfig = 0x10,
    AudioFrame = 0x11,
    Heartbeat = 0x20,
    EndOfStream = 0x7F,
}

/// <summary>Jedna ramka kanału wideo. <see cref="Payload"/> to świeża tablica (można ją trzymać).</summary>
public readonly record struct VideoChannelFrame(VideoFrameType Type, long TimestampUs, byte[] Payload);

/// <summary>
/// Czytnik ramek kanału wideo: nagłówek 13 B (typ u8, timestamp i64 BE, rozmiar u32 BE) + payload.
/// Nieznane typy są pomijane (z licznikiem <see cref="SkippedFrames"/>). Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class VideoFrameReader
{
    private readonly Stream _stream;
    private readonly byte[] _header = new byte[ProtocolConstants.VideoHeaderSize];
    private readonly byte[] _skipBuffer = new byte[64 * 1024];

    public VideoFrameReader(Stream stream) => _stream = stream;

    /// <summary>Liczba pominiętych ramek nieznanego typu.</summary>
    public long SkippedFrames { get; private set; }

    /// <summary>Łącznie przeczytane bajty (nagłówki + payloady).</summary>
    public long BytesRead { get; private set; }

    /// <summary>
    /// Czyta następną ramkę znanego typu (blokująco). Null = czysty koniec strumienia na granicy ramki.
    /// Rzuca <see cref="ProtocolFormatException"/> przy złym rozmiarze lub uciętej ramce.
    /// </summary>
    public VideoChannelFrame? Read()
    {
        while (true)
        {
            int got = ReadFully(_header);
            if (got == 0) return null;
            if (got < _header.Length) throw new ProtocolFormatException("Ucięty nagłówek ramki wideo.");
            var (type, ts, size) = ParseHeader(_header);
            if (!Enum.IsDefined(typeof(VideoFrameType), type))
            {
                Skip(size);
                SkippedFrames++;
                continue;
            }
            var payload = size == 0 ? Array.Empty<byte>() : new byte[size];
            got = ReadFully(payload);
            if (got < size) throw new ProtocolFormatException($"Ucięta ramka wideo ({got} z {size} bajtów).");
            return new VideoChannelFrame((VideoFrameType)type, ts, payload);
        }
    }

    /// <summary>Wersja asynchroniczna <see cref="Read"/>.</summary>
    public async ValueTask<VideoChannelFrame?> ReadAsync(CancellationToken ct = default)
    {
        while (true)
        {
            int got = await ReadFullyAsync(_header, ct).ConfigureAwait(false);
            if (got == 0) return null;
            if (got < _header.Length) throw new ProtocolFormatException("Ucięty nagłówek ramki wideo.");
            var (type, ts, size) = ParseHeader(_header);
            if (!Enum.IsDefined(typeof(VideoFrameType), type))
            {
                int left = size;
                while (left > 0)
                {
                    int n = await _stream.ReadAsync(_skipBuffer.AsMemory(0, Math.Min(left, _skipBuffer.Length)), ct).ConfigureAwait(false);
                    if (n == 0) throw new ProtocolFormatException("Ucięta ramka wideo nieznanego typu.");
                    left -= n;
                    BytesRead += n;
                }
                SkippedFrames++;
                continue;
            }
            var payload = size == 0 ? Array.Empty<byte>() : new byte[size];
            got = await ReadFullyAsync(payload, ct).ConfigureAwait(false);
            if (got < size) throw new ProtocolFormatException($"Ucięta ramka wideo ({got} z {size} bajtów).");
            return new VideoChannelFrame((VideoFrameType)type, ts, payload);
        }
    }

    private static (byte type, long ts, int size) ParseHeader(ReadOnlySpan<byte> h)
    {
        byte type = h[0];
        long ts = BinaryPrimitives.ReadInt64BigEndian(h[1..]);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(h[9..]);
        if (size > ProtocolConstants.MaxVideoPayload)
            throw new ProtocolFormatException($"Ramka wideo za duża: {size} B (limit {ProtocolConstants.MaxVideoPayload} B).");
        return (type, ts, (int)size);
    }

    private void Skip(int size)
    {
        int left = size;
        while (left > 0)
        {
            int n = _stream.Read(_skipBuffer, 0, Math.Min(left, _skipBuffer.Length));
            if (n == 0) throw new ProtocolFormatException("Ucięta ramka wideo nieznanego typu.");
            left -= n;
            BytesRead += n;
        }
    }

    private int ReadFully(Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = _stream.Read(buffer[total..]);
            if (n == 0) break;
            total += n;
        }
        BytesRead += total;
        return total;
    }

    private async ValueTask<int> ReadFullyAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int total = await ControlFrameCodec.ReadFullyAsync(_stream, buffer, ct).ConfigureAwait(false);
        BytesRead += total;
        return total;
    }

    // ---------------- Payloady konfiguracyjne ----------------

    /// <summary>Parsuje payload VIDEO_CONFIG: [json_len u16][JSON][CSD Annex-B] (3.2).</summary>
    public static VideoStreamConfig ParseVideoConfig(ReadOnlySpan<byte> payload)
    {
        int jsonLen = ConfigJsonLength(payload, "VIDEO_CONFIG");
        var json = payload.Slice(2, jsonLen);
        var tail = payload[(2 + jsonLen)..];
        VideoConfigJson j;
        try
        {
            j = JsonSerializer.Deserialize<VideoConfigJson>(json, ProtocolJson.Options)
                ?? throw new ProtocolFormatException("Pusty JSON w VIDEO_CONFIG.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolFormatException($"Nieprawidłowy JSON w VIDEO_CONFIG: {ex.Message}", ex);
        }
        var codec = Codecs.Parse(j.Codec) ?? throw new ProtocolFormatException($"Nieznany kodek w VIDEO_CONFIG: '{j.Codec}'.");
        if (j.Width <= 0 || j.Height <= 0) throw new ProtocolFormatException("VIDEO_CONFIG bez poprawnych wymiarów.");
        return new VideoStreamConfig(j.ConfigId, codec, j.Width, j.Height, j.Fps, j.Bitrate, j.Hdr,
            j.Transfer ?? "sdr", j.Primaries ?? "bt709", j.Range ?? "limited", j.Rotation, j.Mirror, tail.ToArray());
    }

    /// <summary>Parsuje payload AUDIO_CONFIG: [json_len u16][JSON][AudioSpecificConfig] (3.4).</summary>
    public static AudioStreamConfig ParseAudioConfig(ReadOnlySpan<byte> payload)
    {
        int jsonLen = ConfigJsonLength(payload, "AUDIO_CONFIG");
        var json = payload.Slice(2, jsonLen);
        var tail = payload[(2 + jsonLen)..];
        AudioConfigJson j;
        try
        {
            j = JsonSerializer.Deserialize<AudioConfigJson>(json, ProtocolJson.Options)
                ?? throw new ProtocolFormatException("Pusty JSON w AUDIO_CONFIG.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolFormatException($"Nieprawidłowy JSON w AUDIO_CONFIG: {ex.Message}", ex);
        }
        return new AudioStreamConfig(j.Codec ?? "aac", j.SampleRate, j.Channels, j.Bitrate, tail.ToArray());
    }

    private static int ConfigJsonLength(ReadOnlySpan<byte> payload, string what)
    {
        if (payload.Length < 2) throw new ProtocolFormatException($"Za krótki {what}.");
        int len = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if (len == 0 || 2 + len > payload.Length) throw new ProtocolFormatException($"Zła długość JSON w {what}.");
        return len;
    }

    internal sealed class VideoConfigJson
    {
        public int ConfigId { get; set; }
        public string? Codec { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Fps { get; set; }
        public int Bitrate { get; set; }
        public bool Hdr { get; set; }
        public string? Transfer { get; set; }
        public string? Primaries { get; set; }
        public string? Range { get; set; }
        public int Rotation { get; set; }
        public bool Mirror { get; set; }
    }

    internal sealed class AudioConfigJson
    {
        public string? Codec { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public int Bitrate { get; set; }
    }
}
