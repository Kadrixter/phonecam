using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Common;

/// <summary>Narzędzia do strumieni Annex-B (H.264/H.265): dzielenie na NAL-e, zestawy parametrów.</summary>
public static class NalTools
{
    private static readonly byte[] StartCode3 = { 0, 0, 1 };
    private static readonly byte[] StartCode4 = { 0, 0, 0, 1 };

    /// <summary>
    /// Dzieli bufor Annex-B na NAL-e (offset/długość bez start code'ów). Bufor bez żadnego
    /// start code'u jest traktowany jako jeden NAL.
    /// </summary>
    public static List<(int Offset, int Length)> SplitNals(ReadOnlySpan<byte> data)
    {
        var result = new List<(int, int)>();
        int nalStart = -1;
        int pos = 0;
        while (pos < data.Length)
        {
            int idx = data[pos..].IndexOf(StartCode3);
            if (idx < 0) break;
            int sc = pos + idx;
            if (nalStart >= 0) AddNal(data, result, nalStart, sc);
            nalStart = sc + 3;
            pos = nalStart;
        }
        if (nalStart >= 0) AddNal(data, result, nalStart, data.Length);
        else if (data.Length > 0) result.Add((0, data.Length));
        return result;
    }

    private static void AddNal(ReadOnlySpan<byte> data, List<(int, int)> list, int start, int end)
    {
        // Zera przed następnym start code (4-bajtowy start code, trailing_zero_8bits) nie należą do NAL-a.
        while (end > start && data[end - 1] == 0) end--;
        if (end > start) list.Add((start, end - start));
    }

    /// <summary>Wydziela NAL-e jako osobne tablice.</summary>
    public static List<byte[]> ExtractNals(ReadOnlySpan<byte> data)
    {
        var list = new List<byte[]>();
        foreach (var (off, len) in SplitNals(data)) list.Add(data.Slice(off, len).ToArray());
        return list;
    }

    public static int H264Type(byte header) => header & 0x1F;

    public static int H265Type(byte header) => (header >> 1) & 0x3F;

    public static int NalType(VideoCodec codec, byte header) =>
        codec == VideoCodec.H264 ? H264Type(header) : H265Type(header);

    /// <summary>Czy NAL to zestaw parametrów (SPS/PPS, a dla H.265 także VPS).</summary>
    public static bool IsParameterSet(VideoCodec codec, byte header)
    {
        int t = NalType(codec, header);
        return codec == VideoCodec.H264 ? t is 7 or 8 : t is 32 or 33 or 34;
    }

    /// <summary>Zestawy parametrów z CSD (Annex-B), w kolejności VPS, SPS, PPS.</summary>
    public static List<byte[]> ParameterSets(VideoCodec codec, byte[] csd)
    {
        var list = ExtractNals(csd).Where(n => n.Length > 0 && IsParameterSet(codec, n[0])).ToList();
        list.Sort((a, b) => NalType(codec, a[0]).CompareTo(NalType(codec, b[0])));
        return list;
    }

    /// <summary>Czy access unit zawiera już SPS (H.264) / SPS (H.265).</summary>
    public static bool ContainsSps(VideoCodec codec, ReadOnlySpan<byte> au)
    {
        foreach (var (off, len) in SplitNals(au))
        {
            int t = NalType(codec, au[off]);
            if (codec == VideoCodec.H264 ? t == 7 : t == 33) return true;
        }
        return false;
    }

    /// <summary>
    /// Zwraca access unit z wstrzykniętymi zestawami parametrów (przed pierwszym NAL-em),
    /// jeśli to klatka kluczowa bez SPS. Gdy nic nie trzeba dodawać – zwraca dane bez kopiowania.
    /// </summary>
    public static ReadOnlyMemory<byte> WithParameterSets(VideoCodec codec, ReadOnlyMemory<byte> au, bool isKey, IReadOnlyList<byte[]> parameterSets)
    {
        if (!isKey || parameterSets.Count == 0 || ContainsSps(codec, au.Span)) return au;
        int size = au.Length;
        foreach (var ps in parameterSets) size += 4 + ps.Length;
        var buf = new byte[size + (StartsWithStartCode(au.Span) ? 0 : 4)];
        int pos = 0;
        foreach (var ps in parameterSets)
        {
            StartCode4.CopyTo(buf, pos); pos += 4;
            ps.CopyTo(buf, pos); pos += ps.Length;
        }
        if (!StartsWithStartCode(au.Span)) { StartCode4.CopyTo(buf, pos); pos += 4; }
        au.Span.CopyTo(buf.AsSpan(pos));
        return buf;
    }

    public static bool StartsWithStartCode(ReadOnlySpan<byte> d) =>
        d.StartsWith(StartCode3) || d.StartsWith(StartCode4);

    /// <summary>Usuwa bajty emulation prevention (00 00 03 -> 00 00).</summary>
    public static byte[] ToRbsp(ReadOnlySpan<byte> nal)
    {
        var res = new byte[nal.Length];
        int n = 0, zeros = 0;
        foreach (byte b in nal)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            res[n++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        Array.Resize(ref res, n);
        return res;
    }

    /// <summary>profile-level-id dla SDP H.264 (RFC 6184): 3 bajty po nagłówku SPS, hex.</summary>
    public static string H264ProfileLevelId(byte[] sps)
    {
        if (sps.Length < 4) return "42E01F";
        return $"{sps[1]:X2}{sps[2]:X2}{sps[3]:X2}";
    }

    /// <summary>profile-id, tier-flag i level-id z SPS H.265 (general_profile_tier_level).</summary>
    public static (int ProfileId, int TierFlag, int LevelId)? H265ProfileTierLevel(byte[] sps)
    {
        var rbsp = ToRbsp(sps);
        // [0..1] nagłówek NAL, [2] vps_id/max_sub_layers/temporal_id_nesting, [3] profile_space/tier/profile_idc,
        // [4..7] flagi zgodności, [8..13] flagi ograniczeń, [14] general_level_idc.
        if (rbsp.Length < 15) return null;
        return (rbsp[3] & 0x1F, (rbsp[3] >> 5) & 1, rbsp[14]);
    }
}
