using FFmpeg.AutoGen;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Srt;

/// <summary>
/// Muxer MPEG-TS (libavformat) piszący do istniejącego AVIOContext (połączenie SRT albo plik).
/// Bez rekompresji: wideo H.264/HEVC Annex-B z CSD w extradata, audio AAC w ADTS.
/// Nie zamyka AVIOContext – pozwala to podmienić muxer (nowy VIDEO_CONFIG) bez zrywania połączenia.
/// </summary>
internal sealed unsafe class TsMuxer : IDisposable
{
    private AVFormatContext* _ctx;
    private AVPacket* _pkt;
    private AVStream* _video;
    private AVStream* _audio;
    private bool _headerWritten;
    private long _lastVideoPts = long.MinValue;
    private long _lastAudioPts = long.MinValue;

    private TsMuxer(VideoStreamConfig video, AudioStreamConfig? audio)
    {
        Video = video;
        Audio = audio;
    }

    public VideoStreamConfig Video { get; }
    public AudioStreamConfig? Audio { get; }
    public bool HasAudio => _audio != null;

    /// <summary>Opóźnienie PCR względem DTS (µs). Zero powoduje ostrzeżenia "dts &lt; pcr".</summary>
    public const long MuxDelayUs = 200_000;

    /// <summary>Tworzy muxer i zapisuje nagłówek (PAT/PMT). Przy błędzie zwraca null i opis.</summary>
    public static TsMuxer? Open(AVIOContext* pb, VideoStreamConfig video, AudioStreamConfig? audio, int tablesVersion, out string? error)
    {
        var m = new TsMuxer(video, audio);
        try
        {
            error = m.Init(pb, tablesVersion);
            if (error == null) return m;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        m.Dispose();
        return null;
    }

    private string? Init(AVIOContext* pb, int tablesVersion)
    {
        AVFormatContext* ctx = null;
        int ret = ffmpeg.avformat_alloc_output_context2(&ctx, null, "mpegts", null);
        if (ret < 0 || ctx == null) return "nie można utworzyć muxera MPEG-TS: " + FfError.Describe(ret);
        _ctx = ctx;
        ctx->pb = pb;
        ctx->flags |= ffmpeg.AVFMT_FLAG_FLUSH_PACKETS;
        ctx->flush_packets = 1;
        ctx->max_delay = (int)MuxDelayUs;

        _video = ffmpeg.avformat_new_stream(ctx, null);
        if (_video == null) return "nie można dodać strumienia wideo";
        var vp = _video->codecpar;
        vp->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
        vp->codec_id = Video.Codec == VideoCodec.H264 ? AVCodecID.AV_CODEC_ID_H264 : AVCodecID.AV_CODEC_ID_HEVC;
        vp->width = Video.Width;
        vp->height = Video.Height;
        vp->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        SetExtradata(vp, Video.CodecConfig);
        _video->time_base = new AVRational { num = 1, den = 90000 };
        if (Video.Fps > 0)
        {
            _video->avg_frame_rate = new AVRational { num = Video.Fps, den = 1 };
            _video->r_frame_rate = _video->avg_frame_rate;
        }

        if (Audio != null && Audio.SampleRate > 0 && Audio.Channels > 0)
        {
            _audio = ffmpeg.avformat_new_stream(ctx, null);
            if (_audio == null) return "nie można dodać strumienia audio";
            var ap = _audio->codecpar;
            ap->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
            ap->codec_id = AVCodecID.AV_CODEC_ID_AAC;
            ap->sample_rate = Audio.SampleRate;
            ap->frame_size = 1024;
            ap->bit_rate = Audio.Bitrate;
            ffmpeg.av_channel_layout_default(&ap->ch_layout, Audio.Channels);
            SetExtradata(ap, Audio.AudioSpecificConfig);
            _audio->time_base = new AVRational { num = 1, den = Audio.SampleRate };
        }

        AVDictionary* opts = null;
        ffmpeg.av_dict_set(&opts, "tables_version", (tablesVersion & 31).ToString(System.Globalization.CultureInfo.InvariantCulture), 0);
        ffmpeg.av_dict_set(&opts, "mpegts_service_provider", "PhoneCam", 0);
        ffmpeg.av_dict_set(&opts, "mpegts_service_name", "PhoneCam", 0);
        ret = ffmpeg.avformat_write_header(ctx, &opts);
        ffmpeg.av_dict_free(&opts);
        if (ret < 0) return "nie można zapisać nagłówka MPEG-TS: " + FfError.Describe(ret);
        _headerWritten = true;
        _pkt = ffmpeg.av_packet_alloc();
        return _pkt == null ? "brak pamięci na pakiet" : null;
    }

    private static void SetExtradata(AVCodecParameters* par, byte[] data)
    {
        if (data.Length == 0) return;
        var buf = (byte*)ffmpeg.av_mallocz((ulong)(data.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
        if (buf == null) throw new OutOfMemoryException();
        data.AsSpan().CopyTo(new Span<byte>(buf, data.Length));
        par->extradata = buf;
        par->extradata_size = data.Length;
    }

    /// <summary>Czy muxer pasuje do konfiguracji (inaczej trzeba otworzyć nowy).</summary>
    public bool Matches(VideoStreamConfig video, AudioStreamConfig? audio) =>
        SameVideo(Video, video) && SameAudio(Audio, audio);

    public static bool SameVideo(VideoStreamConfig a, VideoStreamConfig b) =>
        ReferenceEquals(a, b) || (a.Codec == b.Codec && a.Width == b.Width && a.Height == b.Height
                                  && a.CodecConfig.AsSpan().SequenceEqual(b.CodecConfig));

    public static bool SameAudio(AudioStreamConfig? a, AudioStreamConfig? b) =>
        ReferenceEquals(a, b) || (a != null && b != null && a.SampleRate == b.SampleRate && a.Channels == b.Channels
                                  && a.AudioSpecificConfig.AsSpan().SequenceEqual(b.AudioSpecificConfig));

    /// <summary>Zapisuje access unit wideo (Annex-B). Zwraca kod FFmpeg (&lt; 0 = błąd).</summary>
    public int WriteVideo(ReadOnlySpan<byte> data, long ptsUs, bool key) =>
        Write(_video, data, ptsUs, key, ref _lastVideoPts);

    /// <summary>Zapisuje ramkę AAC z nagłówkiem ADTS. Bez strumienia audio – pomija.</summary>
    public int WriteAudio(ReadOnlySpan<byte> adtsFrame, long ptsUs) =>
        _audio == null ? 0 : Write(_audio, adtsFrame, ptsUs, true, ref _lastAudioPts);

    private int Write(AVStream* st, ReadOnlySpan<byte> data, long ptsUs, bool key, ref long lastPts)
    {
        if (!_headerWritten || data.Length == 0) return 0;
        long pts = ffmpeg.av_rescale_q(ptsUs, new AVRational { num = 1, den = 1_000_000 }, st->time_base);
        // Muxer wymaga ściśle rosnących DTS w obrębie strumienia.
        if (lastPts != long.MinValue && pts <= lastPts) pts = lastPts + 1;
        lastPts = pts;
        int ret = ffmpeg.av_new_packet(_pkt, data.Length);
        if (ret < 0) return ret;
        data.CopyTo(new Span<byte>(_pkt->data, data.Length));
        _pkt->pts = pts;
        _pkt->dts = pts;
        _pkt->stream_index = st->index;
        if (key) _pkt->flags |= ffmpeg.AV_PKT_FLAG_KEY;
        ret = ffmpeg.av_write_frame(_ctx, _pkt);
        ffmpeg.av_packet_unref(_pkt);
        return ret;
    }

    /// <summary>Kończy muxer (trailer) bez zamykania AVIOContext.</summary>
    public void Dispose()
    {
        if (_ctx != null)
        {
            if (_headerWritten)
            {
                ffmpeg.av_write_trailer(_ctx);
                _headerWritten = false;
            }
            _ctx->pb = null;
            ffmpeg.avformat_free_context(_ctx);
            _ctx = null;
        }
        if (_pkt != null)
        {
            var p = _pkt;
            ffmpeg.av_packet_free(&p);
            _pkt = null;
        }
    }
}

/// <summary>Opis kodów błędów FFmpeg.</summary>
internal static unsafe class FfError
{
    public static string Describe(int code)
    {
        const int size = 256;
        var buf = stackalloc byte[size];
        if (ffmpeg.av_strerror(code, buf, size) < 0) return $"kod {code}";
        return $"{System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)buf)} ({code})";
    }
}
