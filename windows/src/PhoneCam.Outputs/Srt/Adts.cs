namespace PhoneCam.Outputs.Srt;

/// <summary>
/// Nagłówek ADTS dla surowych ramek AAC. MPEG-TS przenosi AAC tylko jako ADTS (albo LATM),
/// a telefon wysyła ramki bez nagłówka + osobny AudioSpecificConfig.
/// </summary>
public static class Adts
{
    private static readonly int[] SampleRates =
        { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

    /// <summary>Parametry ADTS wyliczone z AudioSpecificConfig.</summary>
    public readonly record struct AdtsParams(int Profile, int SampleRateIndex, int ChannelConfig);

    /// <summary>
    /// Czyta AudioSpecificConfig (ISO 14496-3 1.6.2.1). HE-AAC (SBR/PS) jest sygnalizowane jako
    /// AAC-LC z częstotliwością rdzenia – tak jak robią to enkodery ADTS.
    /// </summary>
    public static AdtsParams ParseAudioSpecificConfig(ReadOnlySpan<byte> asc, int fallbackSampleRate, int fallbackChannels)
    {
        if (asc.Length < 2) return new AdtsParams(1, IndexFor(fallbackSampleRate), Math.Clamp(fallbackChannels, 1, 7));
        int bitPos = 0;
        int Read(int bits, ReadOnlySpan<byte> d)
        {
            int v = 0;
            for (int i = 0; i < bits; i++, bitPos++)
            {
                int byteIdx = bitPos >> 3;
                int bit = byteIdx < d.Length ? (d[byteIdx] >> (7 - (bitPos & 7))) & 1 : 0;
                v = (v << 1) | bit;
            }
            return v;
        }
        int aot = Read(5, asc);
        if (aot == 31) aot = 32 + Read(6, asc);
        int sfi = Read(4, asc);
        if (sfi == 15) sfi = IndexFor(Read(24, asc));
        int chan = Read(4, asc);
        if (chan == 0) chan = Math.Clamp(fallbackChannels, 1, 7);
        // Profil ADTS = AOT - 1, możliwe tylko AOT 1..4. SBR (5) i PS (29) -> LC.
        int profile = aot is >= 1 and <= 4 ? aot - 1 : 1;
        if (sfi > 12) sfi = IndexFor(fallbackSampleRate);
        return new AdtsParams(profile, sfi, chan);
    }

    public static int IndexFor(int sampleRate)
    {
        int best = 3;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < SampleRates.Length; i++)
        {
            int diff = Math.Abs(SampleRates[i] - sampleRate);
            if (diff < bestDiff) { bestDiff = diff; best = i; }
        }
        return best;
    }

    /// <summary>Zapisuje 7-bajtowy nagłówek ADTS (bez CRC) dla ramki o długości <paramref name="payloadLength"/>.</summary>
    public static void WriteHeader(Span<byte> dst, AdtsParams p, int payloadLength)
    {
        int frameLength = payloadLength + 7;
        if (frameLength > 0x1FFF) throw new ArgumentOutOfRangeException(nameof(payloadLength), "Ramka AAC za duża dla ADTS");
        dst[0] = 0xFF;
        dst[1] = 0xF1;                                    // MPEG-4, layer 0, bez CRC
        dst[2] = (byte)((p.Profile << 6) | (p.SampleRateIndex << 2) | ((p.ChannelConfig >> 2) & 1));
        dst[3] = (byte)(((p.ChannelConfig & 3) << 6) | (frameLength >> 11));
        dst[4] = (byte)((frameLength >> 3) & 0xFF);
        dst[5] = (byte)(((frameLength & 7) << 5) | 0x1F);  // bufor pełny (0x7FF)
        dst[6] = 0xFC;                                    // reszta fullness, 1 ramka w bloku
    }

    /// <summary>Ramka AAC z nagłówkiem ADTS.</summary>
    public static byte[] Wrap(AdtsParams p, ReadOnlySpan<byte> rawFrame)
    {
        var res = new byte[rawFrame.Length + 7];
        WriteHeader(res, p, rawFrame.Length);
        rawFrame.CopyTo(res.AsSpan(7));
        return res;
    }
}
