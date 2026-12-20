using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>Zakodowany access unit Annex-B z timestampem klatki (µs, zegar telefonu).</summary>
internal sealed record EncodedUnit(byte[] Data, bool IsKey, long TimestampUs);

/// <summary>
/// Enkoder strumienia testowego (na bazie SyntheticEncoder z PhoneCam.Media.Tests): klatki NV12/P010
/// kodowane enkoderem dostępnym w buildzie LGPL (NVENC/AMF/QSV/Media Foundation) do Annex-B,
/// jak robi MediaCodec na telefonie. Timestamp klatki przechodzi przez enkoder jako pts (µs).
/// </summary>
internal sealed unsafe class TestPatternEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private readonly int _eagain = ffmpeg.AVERROR(ffmpeg.EAGAIN);

    public string Name { get; }
    public VideoCodec Codec { get; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public int Bitrate { get; private set; }
    public bool TenBit { get; }
    /// <summary>CSD z extradata (Annex-B); pusta, gdy enkoder jej nie podał – wtedy zestawy parametrów są w klatce kluczowej.</summary>
    public byte[] CodecConfig { get; }

    private TestPatternEncoder(AVCodecContext* ctx, string name, VideoCodec codec, int fps, int bitrate, bool tenBit)
    {
        _ctx = ctx;
        Name = name;
        Codec = codec;
        Width = ctx->width;
        Height = ctx->height;
        Fps = fps;
        Bitrate = bitrate;
        TenBit = tenBit;
        CodecConfig = ctx->extradata_size > 0 ? new ReadOnlySpan<byte>(ctx->extradata, ctx->extradata_size).ToArray() : Array.Empty<byte>();
        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)ctx->pix_fmt;
        _frame->width = Width;
        _frame->height = Height;
        if (ffmpeg.av_frame_get_buffer(_frame, 0) < 0) throw new InvalidOperationException("av_frame_get_buffer nie przydzielił bufora klatki.");
        _pkt = ffmpeg.av_packet_alloc();
    }

    public static string[] Candidates(VideoCodec codec) => codec == VideoCodec.H264
        ? new[] { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf" }
        : new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv", "hevc_mf" };

    /// <summary>Pierwszy enkoder, który da się otworzyć z podanymi parametrami (albo null; powody w <paramref name="log"/>).</summary>
    public static TestPatternEncoder? TryCreate(VideoCodec codec, int width, int height, int fps, int bitrate, int gop, bool tenBit,
        List<string> log, string? preferred = null)
    {
        FFmpegLoader.EnsureLoaded();
        var names = Candidates(codec).ToList();
        if (preferred != null && names.Remove(preferred)) names.Insert(0, preferred);
        foreach (var name in names)
        {
            var enc = ffmpeg.avcodec_find_encoder_by_name(name);
            if (enc == null) { log.Add($"{name}: brak w buildzie FFmpeg"); continue; }
            var ctx = ffmpeg.avcodec_alloc_context3(enc);
            ctx->width = width;
            ctx->height = height;
            ctx->time_base = new AVRational { num = 1, den = 1_000_000 };
            ctx->framerate = new AVRational { num = fps, den = 1 };
            ctx->pix_fmt = tenBit ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->gop_size = Math.Max(1, gop);
            ctx->max_b_frames = 0;
            ctx->bit_rate = bitrate;
            ctx->rc_max_rate = bitrate;
            ctx->rc_buffer_size = bitrate; // ok. 1 s bufora, jak CBR w MediaCodec
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            if (tenBit)
            {
                ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;
                ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
                ctx->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
            }
            else
            {
                ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
                ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
                ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            }
            AVDictionary* opts = null;
            if (name.EndsWith("_nvenc"))
            {
                ffmpeg.av_dict_set(&opts, "preset", "p1", 0);
                ffmpeg.av_dict_set(&opts, "tune", "ull", 0);
                ffmpeg.av_dict_set(&opts, "zerolatency", "1", 0);
                ffmpeg.av_dict_set(&opts, "delay", "0", 0); // pakiet od razu, bez kolejki 2+ klatek (opóźnienie jak w telefonie)
                ffmpeg.av_dict_set(&opts, "rc", "cbr", 0);
                ffmpeg.av_dict_set(&opts, "forced-idr", "1", 0); // jak MediaCodec: klatka kluczowa na żądanie = IDR
                if (tenBit) ffmpeg.av_dict_set(&opts, "profile", "main10", 0);
            }
            else if (name.EndsWith("_qsv") || name.EndsWith("_amf"))
            {
                ffmpeg.av_dict_set(&opts, "forced_idr", "1", 0);
            }
            else if (name.EndsWith("_mf"))
            {
                ffmpeg.av_dict_set(&opts, "scenario", "camera_record", 0);
                ffmpeg.av_dict_set(&opts, "rate_control", "cbr", 0);
            }
            int ret = ffmpeg.avcodec_open2(ctx, enc, &opts);
            ffmpeg.av_dict_free(&opts);
            if (ret < 0)
            {
                log.Add($"{name}: nie da się otworzyć ({ErrorText(ret)})");
                ffmpeg.avcodec_free_context(&ctx);
                continue;
            }
            try
            {
                return new TestPatternEncoder(ctx, name, codec, fps, bitrate, tenBit);
            }
            catch (Exception ex)
            {
                log.Add($"{name}: {ex.Message}");
                ffmpeg.avcodec_free_context(&ctx);
            }
        }
        return null;
    }

    /// <summary>
    /// Zmiana bitrate bez przebudowy enkodera. NVENC przekonfigurowuje się sam przy następnej klatce
    /// (dynamiczna zmiana bitrate); pozostałe enkodery tego nie umieją – wtedy false.
    /// </summary>
    public bool TrySetBitrateLive(int bitrate)
    {
        if (!Name.EndsWith("_nvenc")) return false;
        _ctx->bit_rate = bitrate;
        _ctx->rc_max_rate = bitrate;
        _ctx->rc_buffer_size = bitrate;
        Bitrate = bitrate;
        return true;
    }

    /// <summary>Kopiuje obraz 8-bit NV12 z renderera do klatki enkodera (przy 10 bitach rozszerza do P010).</summary>
    public void Upload(PatternRenderer src)
    {
        if (ffmpeg.av_frame_make_writable(_frame) < 0) throw new InvalidOperationException("av_frame_make_writable nie powiodło się.");
        int w = Width, h = Height;
        if (src.Width != w || src.Height != h) throw new InvalidOperationException("Niezgodny rozmiar klatki testowej.");
        for (int y = 0; y < h; y++)
            CopyRow(src.Y.AsSpan(y * w, w), _frame->data[0] + (long)y * _frame->linesize[0]);
        for (int y = 0; y < h / 2; y++)
            CopyRow(src.UV.AsSpan(y * w, w), _frame->data[1] + (long)y * _frame->linesize[1]);
    }

    private void CopyRow(ReadOnlySpan<byte> src, byte* dst)
    {
        if (!TenBit)
        {
            src.CopyTo(new Span<byte>(dst, src.Length));
            return;
        }
        var d = (ushort*)dst;
        for (int x = 0; x < src.Length; x++) d[x] = (ushort)(src[x] << 8); // 10 bitów w starszych bitach (P010)
    }

    /// <summary>Koduje klatkę wgraną przez <see cref="Upload"/>. Zwraca gotowe pakiety (0..n).</summary>
    public List<EncodedUnit> Encode(long timestampUs, bool forceKey)
    {
        _frame->pts = timestampUs;
        _frame->pict_type = forceKey ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        var list = new List<EncodedUnit>();
        for (int attempt = 0; ; attempt++)
        {
            int ret = ffmpeg.avcodec_send_frame(_ctx, _frame);
            if (ret == _eagain && attempt < 200)
            {
                // Enkoder asynchroniczny ma pełne wyjście – najpierw odbieramy pakiety.
                int before = list.Count;
                Drain(list);
                if (list.Count == before) Thread.Sleep(1);
                continue;
            }
            if (ret < 0) throw new InvalidOperationException($"avcodec_send_frame: {ErrorText(ret)}");
            break;
        }
        Drain(list);
        return list;
    }

    private void Drain(List<EncodedUnit> list)
    {
        while (ffmpeg.avcodec_receive_packet(_ctx, _pkt) >= 0)
        {
            var data = new ReadOnlySpan<byte>(_pkt->data, _pkt->size).ToArray();
            bool key = (_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 || AnnexB.ContainsKeyframe(Codec, data);
            list.Add(new EncodedUnit(data, key, _pkt->pts));
            ffmpeg.av_packet_unref(_pkt);
        }
    }

    /// <summary>CSD do VIDEO_CONFIG: extradata albo zestawy parametrów wyjęte z klatki kluczowej.</summary>
    public byte[] CodecConfigFrom(byte[] keyUnit)
    {
        if (CodecConfig.Length > 0) return CodecConfig;
        using var ms = new MemoryStream();
        ReadOnlySpan<byte> startCode = stackalloc byte[] { 0, 0, 0, 1 };
        foreach (var nal in AnnexB.Split(keyUnit))
        {
            if (!AnnexB.IsParameterSet(Codec, AnnexB.NalType(Codec, keyUnit[nal.Offset]))) continue;
            ms.Write(startCode);
            ms.Write(keyUnit, nal.Offset, nal.Length);
        }
        return ms.ToArray();
    }

    public static string ErrorText(int err)
    {
        const int size = 256;
        var buf = stackalloc byte[size];
        if (ffmpeg.av_strerror(err, buf, size) < 0) return $"błąd FFmpeg {err}";
        return $"{new string((sbyte*)buf).Trim()} ({err})";
    }

    public void Dispose()
    {
        if (_ctx == null) return;
        var c = _ctx; var f = _frame; var p = _pkt;
        ffmpeg.avcodec_free_context(&c);
        ffmpeg.av_frame_free(&f);
        ffmpeg.av_packet_free(&p);
        _ctx = null;
    }
}
