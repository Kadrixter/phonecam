using FFmpeg.AutoGen;
using PhoneCam.Media.Gpu;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Decoding;

/// <summary>
/// Zdekodowana klatka współdzielona między rendererami i wyjściem CPU (licznik referencji).
/// Sprzętowa: format AV_PIX_FMT_D3D11, data[0] = ID3D11Texture2D (tablica), data[1] = indeks warstwy.
/// Programowa: NV12 albo P010 w pamięci CPU.
/// </summary>
internal sealed unsafe class VideoFrame
{
    private int _refs = 1;
    private int _presented;
    private AVFrame* _frame;

    public VideoFrame(AVFrame* frame, GpuDevice? gpu, VideoStreamConfig config, long decodedAtUs)
    {
        _frame = frame;
        Gpu = gpu?.AddRef();
        Config = config;
        Rotation = Rendering.ViewGeometry.NormalizeRotation(config.Rotation);
        DecodedAtUs = decodedAtUs;
        TimestampUs = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
    }

    public AVFrame* Frame => _frame;
    public GpuDevice? Gpu { get; }
    public VideoStreamConfig Config { get; }
    public int Rotation { get; }
    public bool Mirror => Config.Mirror;
    public long TimestampUs { get; }
    public long DecodedAtUs { get; }
    public int Width => _frame->width;
    public int Height => _frame->height;
    public AVPixelFormat Format => (AVPixelFormat)_frame->format;
    public bool IsHardware => Format == AVPixelFormat.AV_PIX_FMT_D3D11;

    /// <summary>Format danych w pamięci (dla sprzętowej: sw_format puli dekodera).</summary>
    public AVPixelFormat DataFormat
    {
        get
        {
            if (!IsHardware) return Format;
            var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
            return fc->sw_format;
        }
    }

    public bool Is10Bit => DataFormat is AVPixelFormat.AV_PIX_FMT_P010LE;

    /// <summary>Identyfikator puli tekstur dekodera (zmienia się po resecie dekodera).</summary>
    public IntPtr FramesContextId => _frame->hw_frames_ctx != null ? (IntPtr)_frame->hw_frames_ctx->data : IntPtr.Zero;

    public VideoFrame AddRef()
    {
        if (Interlocked.Increment(ref _refs) <= 1) throw new ObjectDisposedException(nameof(VideoFrame));
        return this;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        var f = _frame;
        _frame = null;
        ffmpeg.av_frame_free(&f);
        Gpu?.Release();
    }

    /// <summary>Zwraca true tylko przy pierwszym wyświetleniu (statystyki przy kilku widokach).</summary>
    public bool MarkPresented() => Interlocked.Exchange(ref _presented, 1) == 0;
}
