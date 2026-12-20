using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media.Decoding;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Cpu;

/// <summary>
/// Klatka dekodera (D3D11 albo CPU NV12/P010) -> <see cref="DecodedFrame"/> NV12 BT.709 limited
/// po tone mappingu i transformacji rotation/mirror. Bufory są używane ponownie (bez alokacji
/// dużych tablic na klatkę). Używany z jednego wątku.
/// </summary>
internal sealed unsafe class CpuFrameConverter : IDisposable
{
    private const string Tag = "WyjścieCPU";

    private AVFrame* _download;
    private byte[] _out = Array.Empty<byte>();
    private byte[] _tmp = Array.Empty<byte>();
    private int _lastError;

    public DecodedFrame? Convert(VideoFrame vf)
    {
        AVFrame* src = vf.Frame;
        if (vf.IsHardware)
        {
            src = Download(src);
            if (src == null) return null;
        }

        var fmt = (AVPixelFormat)src->format;
        bool is16 = fmt == AVPixelFormat.AV_PIX_FMT_P010LE;
        if (!is16 && fmt != AVPixelFormat.AV_PIX_FMT_NV12)
        {
            LogOnce(-1, $"Nieobsługiwany format klatki dla wyjścia CPU: {FFmpegUtil.PixelFormatName((int)fmt)}");
            return null;
        }

        int w = src->width & ~1, h = src->height & ~1;
        if (w <= 0 || h <= 0) return null;
        var cfg = vf.Config;
        var color = new SourceColor(is16 ? 10 : 8,
            cfg.Hdr && string.Equals(cfg.Transfer, "hlg", StringComparison.OrdinalIgnoreCase),
            string.Equals(cfg.Primaries, "bt2020", StringComparison.OrdinalIgnoreCase),
            string.Equals(cfg.Range, "full", StringComparison.OrdinalIgnoreCase));
        var lut = ToneMapLut.Get(color);
        var img = new PlanarImage(src->data[0], src->linesize[0], src->data[1], src->linesize[1], w, h, is16);

        return ConvertImage(img, lut, vf.Rotation, vf.Mirror, vf.TimestampUs);
    }

    /// <summary>Konwersja kolorów + transformacja do bufora wyjściowego (część niezależna od FFmpeg, testowana jednostkowo).</summary>
    public DecodedFrame ConvertImage(in PlanarImage img, ToneMapLut lut, int rotation, bool mirror, long timestampUs)
    {
        int w = img.Width, h = img.Height;
        var (ow, oh) = Nv12Ops.TransformedSize(w, h, rotation);
        int size = w * h * 3 / 2;
        if (_out.Length != size) _out = new byte[size];
        bool transform = rotation != 0 || mirror;

        fixed (byte* outPtr = _out)
        {
            byte* outY = outPtr, outUV = outPtr + ow * oh;
            if (lut.IsIdentity && !img.Is16Bit)
            {
                // NV12 SDR BT.709 limited: tylko transformacja (albo kopia).
                Nv12Ops.Transform(img.Y, img.StrideY, img.UV, img.StrideUV, w, h, rotation, mirror, outY, ow, outUV, ow);
            }
            else if (!transform)
            {
                Nv12Ops.ConvertColor(img, lut, outY, ow, outUV, ow);
            }
            else
            {
                if (_tmp.Length != size) _tmp = new byte[size];
                fixed (byte* tmp = _tmp)
                {
                    Nv12Ops.ConvertColor(img, lut, tmp, w, tmp + w * h, w);
                    Nv12Ops.Transform(tmp, w, tmp + w * h, w, w, h, rotation, mirror, outY, ow, outUV, ow);
                }
            }
        }

        return new DecodedFrame
        {
            Width = ow,
            Height = oh,
            StrideY = ow,
            StrideUV = ow,
            Buffer = _out,
            OffsetUV = ow * oh,
            TimestampUs = timestampUs,
            PcTimeUs = PcClock.NowUs,
        };
    }

    /// <summary>Kopiuje klatkę D3D11 do pamięci CPU (wielokrotnie używana ramka docelowa).</summary>
    private AVFrame* Download(AVFrame* hw)
    {
        var fc = (AVHWFramesContext*)hw->hw_frames_ctx->data;
        var swFmt = fc->sw_format;
        if (_download == null) _download = ffmpeg.av_frame_alloc();
        if (_download->buf[0] == null || _download->format != (int)swFmt ||
            _download->width != hw->width || _download->height != hw->height)
        {
            ffmpeg.av_frame_unref(_download);
            _download->format = (int)swFmt;
            _download->width = hw->width;
            _download->height = hw->height;
            int r = ffmpeg.av_frame_get_buffer(_download, 0);
            if (r < 0) { LogOnce(r, $"av_frame_get_buffer: {FFmpegUtil.ErrorText(r)}"); return null; }
        }
        int ret = ffmpeg.av_hwframe_transfer_data(_download, hw, 0);
        if (ret < 0)
        {
            LogOnce(ret, $"Nie udało się pobrać klatki z GPU: {FFmpegUtil.ErrorText(ret)}");
            ffmpeg.av_frame_unref(_download);
            return null;
        }
        return _download;
    }

    private void LogOnce(int code, string msg)
    {
        if (code == _lastError) return;
        _lastError = code;
        Log.Warn(Tag, msg);
    }

    public void Dispose()
    {
        if (_download != null)
        {
            var f = _download;
            ffmpeg.av_frame_free(&f);
            _download = null;
        }
    }
}
