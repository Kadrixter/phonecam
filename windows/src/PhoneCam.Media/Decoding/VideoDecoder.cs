using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media.Gpu;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Decoding;

/// <summary>
/// Dekoder H.264/HEVC na FFmpeg: D3D11VA (wspólne urządzenie z rendererem) albo programowo.
/// Ustawienia pod niskie opóźnienie: LOW_DELAY, FAST, bez wątków ramkowych.
/// Klatki programowe są od razu konwertowane do NV12/P010 (format wejścia renderera i ścieżki CPU).
/// Nie jest bezpieczny wątkowo – używa go tylko wątek dekodera.
/// </summary>
internal sealed unsafe class VideoDecoder : IDisposable
{
    private const string Tag = "Dekoder";

    private AVCodecContext* _ctx;
    private AVPacket* _pkt;
    private AVFrame* _frame;
    private SwsContext* _sws;

    public string CodecName { get; }
    public bool HardwareRequested { get; }
    /// <summary>null dopóki nie wyszła pierwsza klatka.</summary>
    public bool? IsHardware { get; private set; }
    public string? OutputFormat { get; private set; }

    private VideoDecoder(AVCodecContext* ctx, string codecName, bool hwRequested)
    {
        _ctx = ctx;
        CodecName = codecName;
        HardwareRequested = hwRequested;
        _pkt = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
    }

    /// <summary>Otwiera dekoder. Przy <paramref name="gpu"/> != null próbuje D3D11VA (z automatycznym zejściem do programowego).</summary>
    public static VideoDecoder Open(VideoStreamConfig cfg, GpuDevice? gpu)
    {
        var id = cfg.Codec == VideoCodec.H265 ? AVCodecID.AV_CODEC_ID_HEVC : AVCodecID.AV_CODEC_ID_H264;
        var codec = ffmpeg.avcodec_find_decoder(id);
        if (codec == null) throw new InvalidOperationException($"FFmpeg nie ma dekodera {id}");
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null) throw new OutOfMemoryException("avcodec_alloc_context3");

        bool hw = false;
        try
        {
            if (cfg.CodecConfig.Length > 0)
            {
                ctx->extradata = FFmpegUtil.CopyToAvBuffer(cfg.CodecConfig, out var size);
                ctx->extradata_size = size;
            }
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            ctx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
            ctx->pkt_timebase = new AVRational { num = 1, den = 1_000_000 };
            ctx->width = cfg.Width;
            ctx->height = cfg.Height;

            if (gpu != null)
            {
                var hwRef = gpu.CreateHwDeviceRef();
                if (hwRef != null)
                {
                    ctx->hw_device_ctx = hwRef;
                    ctx->get_format = new AVCodecContext_get_format_func
                    {
                        Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<AVCodecContext*, AVPixelFormat*, AVPixelFormat>)&GetFormat,
                    };
                    // Zapas powierzchni: renderery i wyjście CPU trzymają po klatce, dekoder nie może się zablokować.
                    ctx->extra_hw_frames = 6;
                    ctx->thread_count = 1;
                    hw = true;
                }
            }
            if (!hw)
            {
                // Wątki plasterkowe nie dodają opóźnienia (ramkowe dodałyby N klatek).
                ctx->thread_type = ffmpeg.FF_THREAD_SLICE;
                ctx->thread_count = Math.Clamp(Environment.ProcessorCount, 1, 8);
            }

            int ret = ffmpeg.avcodec_open2(ctx, codec, null);
            if (ret < 0) throw new InvalidOperationException($"avcodec_open2: {FFmpegUtil.ErrorText(ret)}");
        }
        catch
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw;
        }

        var name = Marshal.PtrToStringAnsi((IntPtr)codec->name) ?? id.ToString();
        return new VideoDecoder(ctx, name, hw);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static AVPixelFormat GetFormat(AVCodecContext* ctx, AVPixelFormat* fmts)
    {
        var firstSw = AVPixelFormat.AV_PIX_FMT_NONE;
        for (var p = fmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == AVPixelFormat.AV_PIX_FMT_D3D11 && ctx->hw_device_ctx != null) return *p;
            var desc = ffmpeg.av_pix_fmt_desc_get(*p);
            if (firstSw == AVPixelFormat.AV_PIX_FMT_NONE && desc != null && (desc->flags & ffmpeg.AV_PIX_FMT_FLAG_HWACCEL) == 0)
                firstSw = *p;
        }
        // Brak D3D11 na liście (albo inicjalizacja sprzętowa się nie udała) – FFmpeg dekoduje programowo.
        return firstSw != AVPixelFormat.AV_PIX_FMT_NONE ? firstSw : *fmts;
    }

    /// <summary>Wysyła access unit Annex-B. Zwraca kod FFmpeg (0 albo błąd).</summary>
    public int Send(ReadOnlySpan<byte> data, long ptsUs, bool key)
    {
        int ret = ffmpeg.av_new_packet(_pkt, data.Length);
        if (ret < 0) return ret;
        data.CopyTo(new Span<byte>(_pkt->data, data.Length));
        _pkt->pts = ptsUs;
        _pkt->dts = ptsUs;
        if (key) _pkt->flags |= ffmpeg.AV_PKT_FLAG_KEY;
        ret = ffmpeg.avcodec_send_packet(_ctx, _pkt);
        ffmpeg.av_packet_unref(_pkt);
        return ret;
    }

    /// <summary>
    /// Odbiera klatkę. Zwraca 0 i nową klatkę (własność wołającego; NV12/P010 albo D3D11),
    /// EAGAIN gdy brak klatek, albo błąd.
    /// </summary>
    public int Receive(out AVFrame* result)
    {
        result = null;
        int ret = ffmpeg.avcodec_receive_frame(_ctx, _frame);
        if (ret < 0) return ret;

        var fmt = (AVPixelFormat)_frame->format;
        bool hw = fmt == AVPixelFormat.AV_PIX_FMT_D3D11;
        if (IsHardware != hw || OutputFormat == null)
        {
            IsHardware = hw;
            OutputFormat = hw
                ? $"D3D11 ({FFmpegUtil.PixelFormatName((int)((AVHWFramesContext*)_frame->hw_frames_ctx->data)->sw_format)})"
                : FFmpegUtil.PixelFormatName((int)fmt);
            if (HardwareRequested && !hw)
                Log.Warn(Tag, $"Dekoder sprzętowy D3D11VA odrzucił strumień {CodecName} {_frame->width}x{_frame->height} – dekodowanie programowe ({OutputFormat}).");
            else
                Log.Info(Tag, $"Dekodowanie {(hw ? "sprzętowe D3D11VA" : "programowe")}: {CodecName} {_frame->width}x{_frame->height}, format {OutputFormat}");
        }

        if (hw || fmt is AVPixelFormat.AV_PIX_FMT_NV12 or AVPixelFormat.AV_PIX_FMT_P010LE)
        {
            result = ffmpeg.av_frame_alloc();
            ffmpeg.av_frame_move_ref(result, _frame);
            return 0;
        }

        // Programowe: yuv420p/yuvj420p -> NV12, yuv420p10 -> P010 (swscale, bez skalowania).
        result = ConvertSoftware(_frame, out ret);
        ffmpeg.av_frame_unref(_frame);
        return ret;
    }

    private AVFrame* ConvertSoftware(AVFrame* src, out int ret)
    {
        var desc = ffmpeg.av_pix_fmt_desc_get((AVPixelFormat)src->format);
        bool deep = desc != null && desc->comp[0].depth > 8;
        var dstFmt = deep ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
        // Wymiary parzyste (wymóg NV12/P010 i tekstur D3D11).
        int w = src->width & ~1, h = src->height & ~1;
        _sws = ffmpeg.sws_getCachedContext(_sws, w, h, (AVPixelFormat)src->format, w, h, dstFmt,
            (int)SwsFlags.SWS_POINT, null, null, null);
        if (_sws == null) { ret = ffmpeg.AVERROR(ffmpeg.EINVAL); return null; }

        var dst = ffmpeg.av_frame_alloc();
        dst->format = (int)dstFmt;
        dst->width = w;
        dst->height = h;
        ret = ffmpeg.av_frame_get_buffer(dst, 0);
        if (ret >= 0)
        {
            ret = ffmpeg.sws_scale(_sws, src->data.ToArray(), src->linesize.ToArray(), 0, h, dst->data.ToArray(), dst->linesize.ToArray());
            ret = ret < 0 ? ret : 0;
        }
        if (ret < 0) { ffmpeg.av_frame_free(&dst); return null; }
        ffmpeg.av_frame_copy_props(dst, src);
        return dst;
    }

    /// <summary>Czyści stan dekodera po błędzie (następna musi być klatka kluczowa).</summary>
    public void Flush()
    {
        if (_ctx != null) ffmpeg.avcodec_flush_buffers(_ctx);
    }

    /// <summary>Opis do statystyk, np. "hevc (D3D11VA)".</summary>
    public string Description => IsHardware switch
    {
        true => $"{CodecName} (D3D11VA)",
        false => $"{CodecName} (programowy)",
        null => HardwareRequested ? $"{CodecName} (D3D11VA?)" : $"{CodecName} (programowy)",
    };

    public void Dispose()
    {
        if (_ctx == null) return;
        var ctx = _ctx; var pkt = _pkt; var frame = _frame;
        ffmpeg.avcodec_free_context(&ctx);
        ffmpeg.av_packet_free(&pkt);
        ffmpeg.av_frame_free(&frame);
        if (_sws != null) ffmpeg.sws_freeContext(_sws);
        _ctx = null; _pkt = null; _frame = null; _sws = null;
    }
}
