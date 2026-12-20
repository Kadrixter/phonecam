using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Tests;

/// <summary>Zakodowany access unit Annex-B.</summary>
internal sealed record EncodedUnit(byte[] Data, bool IsKey, long PtsUs);

/// <summary>
/// Generator strumienia testowego: syntetyczne klatki NV12/P010 kodowane enkoderem dostępnym
/// w buildzie LGPL (NVENC/AMF/QSV/Media Foundation) do Annex-B, jak robi telefon.
/// </summary>
internal sealed unsafe class SyntheticEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private int _index;

    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public bool TenBit { get; }
    public byte[] CodecConfig { get; }

    private SyntheticEncoder(AVCodecContext* ctx, string name, bool tenBit)
    {
        _ctx = ctx;
        Name = name;
        Width = ctx->width;
        Height = ctx->height;
        TenBit = tenBit;
        CodecConfig = ctx->extradata_size > 0 ? new ReadOnlySpan<byte>(ctx->extradata, ctx->extradata_size).ToArray() : Array.Empty<byte>();
        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)ctx->pix_fmt;
        _frame->width = Width;
        _frame->height = Height;
        ffmpeg.av_frame_get_buffer(_frame, 0);
        _pkt = ffmpeg.av_packet_alloc();
    }

    public static string[] Candidates(VideoCodec codec) => codec == VideoCodec.H264
        ? new[] { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf" }
        : new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv", "hevc_mf" };

    /// <summary>Pierwszy enkoder, który da się otworzyć z podanymi parametrami (albo null).</summary>
    public static SyntheticEncoder? TryCreate(VideoCodec codec, int width, int height, bool tenBit, List<string> log)
    {
        FFmpegLoader.EnsureLoaded();
        foreach (var name in Candidates(codec))
        {
            var enc = ffmpeg.avcodec_find_encoder_by_name(name);
            if (enc == null) { log.Add($"{name}: brak w buildzie"); continue; }
            var ctx = ffmpeg.avcodec_alloc_context3(enc);
            ctx->width = width;
            ctx->height = height;
            ctx->time_base = new AVRational { num = 1, den = 1_000_000 };
            ctx->framerate = new AVRational { num = 30, den = 1 };
            ctx->pix_fmt = tenBit ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->gop_size = 15;
            ctx->max_b_frames = 0;
            ctx->bit_rate = 4_000_000;
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            if (tenBit)
            {
                ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;
                ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
                ctx->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
            }
            AVDictionary* opts = null;
            if (name.EndsWith("_nvenc"))
            {
                ffmpeg.av_dict_set(&opts, "preset", "p1", 0);
                ffmpeg.av_dict_set(&opts, "tune", "ull", 0);
                ffmpeg.av_dict_set(&opts, "zerolatency", "1", 0);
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
            }
            int ret = ffmpeg.avcodec_open2(ctx, enc, &opts);
            ffmpeg.av_dict_free(&opts);
            if (ret < 0)
            {
                log.Add($"{name}: avcodec_open2 {FFmpegUtil.ErrorText(ret)}");
                ffmpeg.avcodec_free_context(&ctx);
                continue;
            }
            log.Add($"{name}: OK");
            return new SyntheticEncoder(ctx, name, tenBit);
        }
        return null;
    }

    /// <summary>Koduje kolejną syntetyczną klatkę (gradient + przesuwający się prostokąt).</summary>
    public List<EncodedUnit> EncodeNext(bool forceKey = false)
    {
        Fill(_index);
        ffmpeg.av_frame_make_writable(_frame);
        _frame->pts = _index * 33_333L;
        _frame->pict_type = forceKey ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        _index++;
        int ret = ffmpeg.avcodec_send_frame(_ctx, _frame);
        if (ret < 0) throw new InvalidOperationException($"avcodec_send_frame: {FFmpegUtil.ErrorText(ret)}");
        return Drain();
    }

    public List<EncodedUnit> Flush()
    {
        ffmpeg.avcodec_send_frame(_ctx, null);
        return Drain();
    }

    private List<EncodedUnit> Drain()
    {
        var list = new List<EncodedUnit>();
        while (ffmpeg.avcodec_receive_packet(_ctx, _pkt) >= 0)
        {
            var data = new ReadOnlySpan<byte>(_pkt->data, _pkt->size).ToArray();
            list.Add(new EncodedUnit(data, (_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0, _pkt->pts));
            ffmpeg.av_packet_unref(_pkt);
        }
        return list;
    }

    private void Fill(int n)
    {
        ffmpeg.av_frame_make_writable(_frame);
        int w = Width, h = Height;
        int boxX = (n * 8) % Math.Max(1, w - w / 4), boxY = h / 3, boxW = w / 4, boxH = h / 4;
        for (int y = 0; y < h; y++)
        {
            byte* row = _frame->data[0] + (long)y * _frame->linesize[0];
            for (int x = 0; x < w; x++)
            {
                bool box = x >= boxX && x < boxX + boxW && y >= boxY && y < boxY + boxH;
                int v8 = box ? 220 : 32 + (x * 160 / w);
                if (TenBit) ((ushort*)row)[x] = (ushort)((v8 * 4) << 6);
                else row[x] = (byte)v8;
            }
        }
        for (int y = 0; y < h / 2; y++)
        {
            byte* row = _frame->data[1] + (long)y * _frame->linesize[1];
            for (int x = 0; x < w / 2; x++)
            {
                int u = 128 + (y * 64 / (h / 2)) - 32, v = 128 + (x * 64 / (w / 2)) - 32;
                if (TenBit) { ((ushort*)row)[2 * x] = (ushort)((u * 4) << 6); ((ushort*)row)[2 * x + 1] = (ushort)((v * 4) << 6); }
                else { row[2 * x] = (byte)u; row[2 * x + 1] = (byte)v; }
            }
        }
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
