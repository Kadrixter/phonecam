using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media.Cpu;
using PhoneCam.Media.Decoding;
using PhoneCam.Media.Gpu;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace PhoneCam.Media.Rendering;

/// <summary>Parametry obrazu dla video processora.</summary>
internal readonly record struct BlitParams(int Rotation, bool Mirror, bool Hlg, bool Bt2020, bool FullRange)
{
    public static BlitParams From(VideoFrame f) => new(f.Rotation, f.Mirror,
        f.Config.Hdr && string.Equals(f.Config.Transfer, "hlg", StringComparison.OrdinalIgnoreCase),
        string.Equals(f.Config.Primaries, "bt2020", StringComparison.OrdinalIgnoreCase),
        string.Equals(f.Config.Range, "full", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// ID3D11VideoProcessor: tekstura NV12/P010 (warstwa tablicy dekodera albo tekstura z uploadu)
/// -> tekstura BGRA (back buffer). Konwersja kolorów (BT.709 / BT.2020 / HLG -> sRGB BT.709),
/// skalowanie z letterboxem, obrót i lustro. Wszystkie metody wołać pod <see cref="GpuDevice.Lock"/>.
/// </summary>
internal sealed unsafe class VideoBlitter : IDisposable
{
    private const string Tag = "Render";
    public static readonly Color4 Background = new(0.067f, 0.067f, 0.075f, 1f);
    private const ColorSpaceType OutputColorSpace = ColorSpaceType.RgbFullG22NoneP709;

    private readonly GpuDevice _gpu;
    private ID3D11VideoProcessorEnumerator? _enum;
    private ID3D11VideoProcessorEnumerator1? _enum1;
    private ID3D11VideoProcessor? _vp;
    private (int W, int H, Format F) _vpKey;
    private readonly Dictionary<(IntPtr Tex, int Slice), ID3D11VideoProcessorInputView> _inputViews = new();
    private IntPtr _inputPoolId;
    private readonly Dictionary<IntPtr, ID3D11VideoProcessorOutputView> _outputViews = new();
    private readonly Dictionary<IntPtr, ID3D11RenderTargetView> _rtvs = new();
    private readonly Dictionary<(Format, BlitParams), ColorSpaceType> _colorSpaces = new();
    private ID3D11Texture2D? _staging, _upload;
    private (int W, int H, Format F) _uploadKey;
    private string? _lastError;

    public VideoBlitter(GpuDevice gpu) => _gpu = gpu;

    public GpuDevice Gpu => _gpu;

    /// <summary>Przestrzeń kolorów wejścia użyta w ostatnim Blt (diagnostyka).</summary>
    public ColorSpaceType LastInputColorSpace { get; private set; }

    /// <summary>Rysuje klatkę (sprzętową lub programową) w target z letterboxem.</summary>
    public bool Blit(VideoFrame frame, ID3D11Texture2D target, int targetW, int targetH)
    {
        var p = BlitParams.From(frame);
        var f = frame.Frame;
        if (frame.IsHardware)
        {
            var fc = (AVHWFramesContext*)f->hw_frames_ctx->data;
            var fmt = fc->sw_format == AVPixelFormat.AV_PIX_FMT_P010LE ? Format.P010 : Format.NV12;
            return BlitTexture((IntPtr)f->data[0], (int)(long)f->data[1], frame.FramesContextId, fmt,
                frame.Width, frame.Height, p, target, targetW, targetH);
        }
        bool is16 = frame.Format == AVPixelFormat.AV_PIX_FMT_P010LE;
        var img = new PlanarImage(f->data[0], f->linesize[0], f->data[1], f->linesize[1], f->width & ~1, f->height & ~1, is16);
        return BlitCpu(img, p, target, targetW, targetH);
    }

    /// <summary>Upload obrazu z pamięci CPU (staging -> tekstura) i rysowanie.</summary>
    public bool BlitCpu(in PlanarImage img, BlitParams p, ID3D11Texture2D target, int targetW, int targetH)
    {
        var fmt = img.Is16Bit ? Format.P010 : Format.NV12;
        int w = img.Width, h = img.Height;
        if (_upload == null || _uploadKey != (w, h, fmt))
        {
            ReleaseInputViews();
            _staging?.Dispose(); _upload?.Dispose();
            _staging = _upload = null;
            if (!EnsureProcessor(w, h, fmt, targetW, targetH)) return false;
            var desc = new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = fmt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Write, BindFlags = BindFlags.None,
            };
            _staging = _gpu.Device.CreateTexture2D(desc);
            desc.Usage = ResourceUsage.Default;
            desc.CPUAccessFlags = CpuAccessFlags.None;
            // Nie każdy sterownik pozwala na widok wejściowy video processora dla każdej kombinacji flag.
            foreach (var flags in new[] { BindFlags.Decoder, BindFlags.ShaderResource, BindFlags.RenderTarget, BindFlags.None })
            {
                desc.BindFlags = flags;
                ID3D11Texture2D? tex = null;
                try
                {
                    tex = _gpu.Device.CreateTexture2D(desc);
                    CreateInputView(tex, 0).Dispose();
                    _upload = tex;
                    Log.Info(Tag, $"Tekstura uploadu {w}x{h} {fmt}, flagi {flags}");
                    break;
                }
                catch (Exception ex)
                {
                    tex?.Dispose();
                    Log.Debug(Tag, $"Tekstura uploadu z flagami {flags} nie nadaje się na wejście video processora: {ex.Message}");
                }
            }
            if (_upload == null)
            {
                LogOnce($"Nie udało się utworzyć tekstury wejściowej {fmt} {w}x{h} dla video processora");
                _staging.Dispose(); _staging = null;
                return false;
            }
            _uploadKey = (w, h, fmt);
        }

        var map = _gpu.Context.Map(_staging!, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int bpp = img.Is16Bit ? 2 : 1;
            long rowBytes = (long)w * bpp;
            byte* dst = (byte*)map.DataPointer;
            long pitch = map.RowPitch;
            for (int y = 0; y < h; y++)
                Buffer.MemoryCopy(img.Y + (long)y * img.StrideY, dst + y * pitch, rowBytes, rowBytes);
            byte* dstUV = dst + pitch * h; // płaszczyzna UV zaraz za Y (ta sama długość wiersza)
            for (int y = 0; y < h / 2; y++)
                Buffer.MemoryCopy(img.UV + (long)y * img.StrideUV, dstUV + y * pitch, rowBytes, rowBytes);
        }
        finally
        {
            _gpu.Context.Unmap(_staging!, 0);
        }
        _gpu.Context.CopyResource(_upload!, _staging!);
        return BlitTexture(_upload!.NativePointer, 0, _upload.NativePointer, fmt, w, h, p, target, targetW, targetH);
    }

    /// <summary>Rysuje warstwę <paramref name="slice"/> tekstury NV12/P010.</summary>
    public bool BlitTexture(IntPtr texture, int slice, IntPtr poolId, Format format, int width, int height,
        BlitParams p, ID3D11Texture2D target, int targetW, int targetH)
    {
        if (!EnsureProcessor(width, height, format, targetW, targetH)) return false;
        if (poolId != _inputPoolId)
        {
            // Nowa pula tekstur dekodera (reset/rekonfiguracja) – stare widoki trzymałyby stare tekstury.
            ReleaseInputViews();
            _inputPoolId = poolId;
        }

        if (!_inputViews.TryGetValue((texture, slice), out var inView))
        {
            Marshal.AddRef(texture);
            using var tex = new ID3D11Texture2D(texture);
            inView = CreateInputView(tex, slice);
            _inputViews[(texture, slice)] = inView;
        }

        var outView = GetOutputView(target);
        var vc = _gpu.VideoContext;
        var vp = _vp!;
        int rot = ViewGeometry.NormalizeRotation(p.Rotation);
        var (dw, dh) = Nv12Ops.TransformedSize(width, height, rot);
        var dest = ViewGeometry.FitRect(targetW, targetH, dw, dh);

        vc.VideoProcessorSetStreamFrameFormat(vp, 0, VideoFrameFormat.Progressive);
        vc.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
        vc.VideoProcessorSetStreamSourceRect(vp, 0, true, new Vortice.RawRect(0, 0, width, height));
        vc.VideoProcessorSetStreamDestRect(vp, 0, true, new Vortice.RawRect(dest.Left, dest.Top, dest.Right, dest.Bottom));
        vc.VideoProcessorSetOutputTargetRect(vp, true, new Vortice.RawRect(0, 0, targetW, targetH));
        vc.VideoProcessorSetOutputBackgroundColor(vp, false, new VideoColor
        {
            Rgba = new VideoColorRgba { R = Background.R, G = Background.G, B = Background.B, A = 1f },
        });
        LastInputColorSpace = PickInputColorSpace(format, p);
        vc.VideoProcessorSetStreamColorSpace1(vp, 0, LastInputColorSpace);
        vc.VideoProcessorSetOutputColorSpace1(vp, OutputColorSpace);
        // D3D11 najpierw odbija, potem obraca – nasza konwencja to obrót, potem lustro poziome,
        // więc dla 90/270 lustro poziome po obrocie odpowiada pionowemu przed obrotem.
        bool flipH = p.Mirror && rot is 0 or 180;
        bool flipV = p.Mirror && rot is 90 or 270;
        vc.VideoProcessorSetStreamMirror(vp, 0, p.Mirror, flipH, flipV);
        vc.VideoProcessorSetStreamRotation(vp, 0, rot != 0, rot switch
        {
            90 => VideoProcessorRotation.Rotation90,
            180 => VideoProcessorRotation.Rotation180,
            270 => VideoProcessorRotation.Rotation270,
            _ => VideoProcessorRotation.Identity,
        });

        var streams = new[] { new VideoProcessorStream { Enable = true, InputSurface = inView } };
        var hr = vc.VideoProcessorBlt(vp, outView, 0, 1, streams);
        if (hr.Failure)
        {
            LogOnce($"VideoProcessorBlt nie powiódł się: 0x{hr.Code:X8}");
            return false;
        }
        return true;
    }

    private ID3D11VideoProcessorInputView CreateInputView(ID3D11Texture2D tex, int slice)
    {
        var ivd = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = (uint)slice },
        };
        return _gpu.VideoDevice.CreateVideoProcessorInputView(tex, _enum!, ivd);
    }

    /// <summary>Wypełnia target kolorem tła (brak sygnału).</summary>
    public void Clear(ID3D11Texture2D target)
    {
        if (!_rtvs.TryGetValue(target.NativePointer, out var rtv))
        {
            rtv = _gpu.Device.CreateRenderTargetView(target);
            _rtvs[target.NativePointer] = rtv;
        }
        _gpu.Context.ClearRenderTargetView(rtv, Background);
    }

    private bool EnsureProcessor(int w, int h, Format fmt, int outW, int outH)
    {
        if (_vp != null && _vpKey == (w, h, fmt)) return true;
        ReleaseProcessor();
        var desc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(30, 1),
            InputWidth = (uint)w,
            InputHeight = (uint)h,
            OutputFrameRate = new Rational(30, 1),
            OutputWidth = (uint)Math.Max(1, outW),
            OutputHeight = (uint)Math.Max(1, outH),
            Usage = VideoUsage.PlaybackNormal,
        };
        var hr = _gpu.VideoDevice.CreateVideoProcessorEnumerator(ref desc, out var en);
        if (hr.Failure || en == null)
        {
            LogOnce($"CreateVideoProcessorEnumerator {w}x{h} nie powiódł się: 0x{hr.Code:X8}");
            return false;
        }
        _enum = en;
        _enum1 = en.QueryInterfaceOrNull<ID3D11VideoProcessorEnumerator1>();
        var support = en.CheckVideoProcessorFormat(fmt);
        if ((support & VideoProcessorFormatSupport.Input) == 0)
        {
            LogOnce($"Video processor nie obsługuje formatu wejściowego {fmt}");
            ReleaseProcessor();
            return false;
        }
        hr = _gpu.VideoDevice.CreateVideoProcessor(en, 0, out var vp);
        if (hr.Failure || vp == null)
        {
            LogOnce($"CreateVideoProcessor nie powiódł się: 0x{hr.Code:X8}");
            ReleaseProcessor();
            return false;
        }
        _vp = vp;
        _vpKey = (w, h, fmt);
        _colorSpaces.Clear();
        Log.Info(Tag, $"Video processor: wejście {w}x{h} {fmt}");
        return true;
    }

    private ColorSpaceType PickInputColorSpace(Format fmt, BlitParams p)
    {
        var key = (fmt, p with { Rotation = 0, Mirror = false });
        if (_colorSpaces.TryGetValue(key, out var cs)) return cs;

        var candidates = new List<ColorSpaceType>();
        if (p.Hlg) candidates.Add(p.FullRange ? ColorSpaceType.YcbcrFullGhlgTopLeftP2020 : ColorSpaceType.YcbcrStudioGhlgTopLeftP2020);
        if (p.Hlg || p.Bt2020)
        {
            candidates.Add(p.FullRange ? ColorSpaceType.YcbcrFullG22LeftP2020 : ColorSpaceType.YcbcrStudioG22LeftP2020);
            candidates.Add(ColorSpaceType.YcbcrStudioG22TopLeftP2020);
        }
        candidates.Add(p.FullRange ? ColorSpaceType.YcbcrFullG22LeftP709 : ColorSpaceType.YcbcrStudioG22LeftP709);

        cs = candidates[^1];
        if (_enum1 != null)
        {
            foreach (var c in candidates)
            {
                bool ok;
                try { ok = _enum1.CheckVideoProcessorFormatConversion(fmt, c, Format.B8G8R8A8_UNorm, OutputColorSpace); }
                catch { ok = false; }
                if (ok) { cs = c; break; }
            }
        }
        else cs = candidates[0];
        if (cs != candidates[0])
            Log.Warn(Tag, $"Sterownik nie obsługuje przestrzeni {candidates[0]} dla {fmt} – używam {cs}");
        else
            Log.Info(Tag, $"Przestrzeń kolorów wejścia: {cs} ({fmt}) -> {OutputColorSpace}");
        _colorSpaces[key] = cs;
        return cs;
    }

    private ID3D11VideoProcessorOutputView GetOutputView(ID3D11Texture2D target)
    {
        if (_outputViews.TryGetValue(target.NativePointer, out var view)) return view;
        var ovd = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
        };
        view = _gpu.VideoDevice.CreateVideoProcessorOutputView(target, _enum!, ovd);
        _outputViews[target.NativePointer] = view;
        return view;
    }

    /// <summary>Zwalnia widoki na back buffery (wymagane przed ResizeBuffers).</summary>
    public void ReleaseOutputViews()
    {
        foreach (var v in _outputViews.Values) v.Dispose();
        _outputViews.Clear();
        foreach (var v in _rtvs.Values) v.Dispose();
        _rtvs.Clear();
    }

    private void ReleaseInputViews()
    {
        foreach (var v in _inputViews.Values) v.Dispose();
        _inputViews.Clear();
        _inputPoolId = IntPtr.Zero;
    }

    private void ReleaseProcessor()
    {
        ReleaseInputViews();
        // Widoki wyjściowe są związane z enumeratorem – też do odtworzenia.
        foreach (var v in _outputViews.Values) v.Dispose();
        _outputViews.Clear();
        _vp?.Dispose(); _vp = null;
        _enum1?.Dispose(); _enum1 = null;
        _enum?.Dispose(); _enum = null;
        _vpKey = default;
    }

    private void LogOnce(string msg)
    {
        if (msg == _lastError) return;
        _lastError = msg;
        Log.Warn(Tag, msg);
    }

    public void Dispose()
    {
        ReleaseOutputViews();
        ReleaseProcessor();
        _staging?.Dispose(); _staging = null;
        _upload?.Dispose(); _upload = null;
    }
}
