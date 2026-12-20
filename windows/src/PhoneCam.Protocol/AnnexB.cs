using System.Buffers.Binary;

namespace PhoneCam.Protocol;

/// <summary>Położenie jednej jednostki NAL w buforze Annex-B (bez start code).</summary>
public readonly record struct NalUnit(int Offset, int Length, int StartCodeLength)
{
    public ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> buffer) => buffer.Slice(Offset, Length);
    public ReadOnlyMemory<byte> Slice(ReadOnlyMemory<byte> buffer) => buffer.Slice(Offset, Length);
}

/// <summary>Typy NAL H.264 (ITU-T H.264, tabela 7-1) – najczęściej potrzebne.</summary>
public static class H264NalType
{
    public const int NonIdrSlice = 1;
    public const int Idr = 5;
    public const int Sei = 6;
    public const int Sps = 7;
    public const int Pps = 8;
    public const int Aud = 9;
}

/// <summary>Typy NAL H.265 (ITU-T H.265, tabela 7-1) – najczęściej potrzebne.</summary>
public static class H265NalType
{
    public const int TrailR = 1;
    public const int BlaWLp = 16;
    public const int IdrWRadl = 19;
    public const int IdrNLp = 20;
    public const int CraNut = 21;
    public const int Vps = 32;
    public const int Sps = 33;
    public const int Pps = 34;
    public const int Aud = 35;
    public const int PrefixSei = 39;
}

/// <summary>Pomocniki do strumieni Annex-B (start codes 00 00 01 / 00 00 00 01).</summary>
public static class AnnexB
{
    /// <summary>Dzieli bufor na jednostki NAL. Dane przed pierwszym start code są pomijane.</summary>
    public static List<NalUnit> Split(ReadOnlySpan<byte> data)
    {
        var result = new List<NalUnit>();
        int pos = FindStartCode(data, 0, out int scLen);
        while (pos >= 0)
        {
            int nalStart = pos + scLen;
            int next = FindStartCode(data, nalStart, out int nextScLen);
            int nalEnd = next >= 0 ? next : data.Length;
            // Zera końcowe (trailing_zero_8bits) nie należą do NAL.
            while (nalEnd > nalStart && data[nalEnd - 1] == 0 && next < 0) nalEnd--;
            if (nalEnd > nalStart) result.Add(new NalUnit(nalStart, nalEnd - nalStart, scLen));
            pos = next;
            scLen = nextScLen;
        }
        return result;
    }

    /// <summary>
    /// Szuka start code od pozycji <paramref name="from"/>. Zwraca jego początek albo -1.
    /// Czterobajtowy start code (00 00 00 01) jest raportowany jako długość 4.
    /// </summary>
    public static int FindStartCode(ReadOnlySpan<byte> data, int from, out int length)
    {
        for (int i = from; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1)
            {
                if (i > from && data[i - 1] == 0) { length = 4; return i - 1; }
                length = 3;
                return i;
            }
        }
        length = 0;
        return -1;
    }

    /// <summary>Typ NAL H.264 z pierwszego bajtu NAL.</summary>
    public static int H264Type(byte header) => header & 0x1F;

    /// <summary>Typ NAL H.265 z pierwszego bajtu NAL.</summary>
    public static int H265Type(byte header) => (header >> 1) & 0x3F;

    public static int NalType(VideoCodec codec, byte header) =>
        codec == VideoCodec.H265 ? H265Type(header) : H264Type(header);

    /// <summary>True, gdy NAL jest losowym punktem dostępu (IDR w H.264, IRAP 16..23 w H.265).</summary>
    public static bool IsKeyNal(VideoCodec codec, int nalType) =>
        codec == VideoCodec.H265 ? nalType is >= 16 and <= 23 : nalType == H264NalType.Idr;

    /// <summary>True, gdy NAL to zestaw parametrów (SPS/PPS, a w H.265 także VPS).</summary>
    public static bool IsParameterSet(VideoCodec codec, int nalType) =>
        codec == VideoCodec.H265
            ? nalType is H265NalType.Vps or H265NalType.Sps or H265NalType.Pps
            : nalType is H264NalType.Sps or H264NalType.Pps;

    /// <summary>True, gdy access unit zawiera klatkę kluczową.</summary>
    public static bool ContainsKeyframe(VideoCodec codec, ReadOnlySpan<byte> accessUnit)
    {
        foreach (var nal in Split(accessUnit))
            if (IsKeyNal(codec, NalType(codec, accessUnit[nal.Offset]))) return true;
        return false;
    }

    /// <summary>True, gdy access unit zawiera zestawy parametrów.</summary>
    public static bool ContainsParameterSets(VideoCodec codec, ReadOnlySpan<byte> accessUnit)
    {
        foreach (var nal in Split(accessUnit))
            if (IsParameterSet(codec, NalType(codec, accessUnit[nal.Offset]))) return true;
        return false;
    }

    /// <summary>Zwraca kopie NAL-i o podanym typie (np. SPS z CSD).</summary>
    public static List<byte[]> ExtractNals(VideoCodec codec, ReadOnlySpan<byte> data, int nalType)
    {
        var list = new List<byte[]>();
        foreach (var nal in Split(data))
            if (NalType(codec, data[nal.Offset]) == nalType) list.Add(nal.Slice(data).ToArray());
        return list;
    }

    /// <summary>Konwersja Annex-B na format z 4-bajtowymi prefiksami długości (AVCC/HVCC, MP4).</summary>
    public static byte[] ToLengthPrefixed(ReadOnlySpan<byte> data)
    {
        var nals = Split(data);
        int total = 0;
        foreach (var n in nals) total += 4 + n.Length;
        var result = new byte[total];
        int pos = 0;
        foreach (var n in nals)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(pos), (uint)n.Length);
            data.Slice(n.Offset, n.Length).CopyTo(result.AsSpan(pos + 4));
            pos += 4 + n.Length;
        }
        return result;
    }

    /// <summary>Skleja CSD i access unit (np. żeby klatka kluczowa była samowystarczalna dla dekodera/RTSP).</summary>
    public static byte[] Prepend(ReadOnlySpan<byte> codecConfig, ReadOnlySpan<byte> accessUnit)
    {
        var r = new byte[codecConfig.Length + accessUnit.Length];
        codecConfig.CopyTo(r);
        accessUnit.CopyTo(r.AsSpan(codecConfig.Length));
        return r;
    }
}
